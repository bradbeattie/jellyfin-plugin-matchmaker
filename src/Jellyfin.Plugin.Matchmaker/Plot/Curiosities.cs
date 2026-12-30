using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Matchmaker.Scoring;

namespace Jellyfin.Plugin.Matchmaker.Plot;

/// <summary>Two films with similar descriptions.</summary>
/// <param name="First">One film.</param>
/// <param name="Second">The other film.</param>
/// <param name="Score">Meilisearch's similarity score, 0 to 1.</param>
public sealed record PlotPair(ItemFeatures First, ItemFeatures Second, double Score);

/// <summary>The closest pairs so far, while a search runs.</summary>
/// <param name="Checked">How many films have been looked up.</param>
/// <param name="Total">How many films there are.</param>
/// <param name="Pairs">The closest pairs so far, closest first.</param>
public sealed record PlotPairProgress(int Checked, int Total, IReadOnlyList<PlotPair> Pairs);

/// <summary>Finds oddities in the whole library with the plot index.</summary>
public static class Curiosities
{
    private const int Parallelism = 8;

    // How many neighbours to ask for per film. Some don't count, such as copies of the film and the
    // rest of its series. If those take every place, the other film's own search usually still finds
    // the pair.
    private const int Neighbours = 20;

    private static readonly TimeSpan _reportEvery = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Finds the pairs of films with the closest descriptions. It asks Meilisearch for each film's
    /// nearest neighbours, so the work grows with the number of films and not the number of pairs.
    /// Copies of one film count as that film, so they're never paired with each other. Films in the
    /// same TMDb collection aren't paired either. Nor are films with the same title or the same
    /// start of a title, with a lead character in common, or where one names the other's lead in its
    /// title or description: those are mostly remakes and sequels, so it's no surprise that they're alike.
    /// Films whose leads play themselves, such as stand-up specials, aren't looked at.
    /// </summary>
    /// <param name="client">The client for the plot index.</param>
    /// <param name="films">The index of every film.</param>
    /// <param name="only">The films to look at, or null for all of them.</param>
    /// <param name="describe">Gets a film's description.</param>
    /// <param name="count">How many pairs to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The best pairs so far, about twice a second. The last report is the final answer.</returns>
    public static async IAsyncEnumerable<PlotPairProgress> SimilarPlotsAsync(
        MeiliClient client,
        FeatureIndex films,
        IReadOnlySet<Guid>? only,
        Func<Guid, string?> describe,
        int count,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(films);
        ArgumentNullException.ThrowIfNull(describe);

        // Both films usually find each other, and copies find the same neighbours, so each pair of
        // titles is kept once, at its best score.
        var pairs = new Dictionary<(Guid, Guid), PlotPair>();
        var done = 0;
        var wanted = films.Items.Where(f => (only is null || only.Contains(f.Id)) && !LeadCharacters.AreThemselves(f.Leads)).ToList();
        var titles = wanted.ToDictionary(f => f.Id, f => new TitleWords(f.Name));
        var seriesNames = titles.Values.Select(t => t.SeriesName).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var details = wanted.ToDictionary(f => f.Id, f => new Details(
            titles[f.Id],
            LeadCharacters.Names(f.Leads),
            new Lazy<FilmText>(() => new FilmText(f.Name, describe(f.Id)))));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var options = new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = stop.Token };
        var search = Parallel.ForEachAsync(wanted, options, async (film, token) =>
        {
            var hits = await NeighboursAsync(client, film, Neighbours, token).ConfigureAwait(false);
            lock (pairs)
            {
                done++;
                foreach (var hit in hits.Where(h => Guid.TryParse(h.Id, out var id) && details.ContainsKey(id)))
                {
                    Add(pairs, films, details, seriesNames, film, hit);
                }
            }
        });

        try
        {
            while (await Task.WhenAny(search, Task.Delay(_reportEvery, stop.Token)).ConfigureAwait(false) != search)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return Report();
            }

            await search.ConfigureAwait(false);
            yield return Report();
        }
        finally
        {
            // Whoever is reading may leave early; don't keep asking Meilisearch for nobody.
            await stop.CancelAsync().ConfigureAwait(false);
            await search.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        PlotPairProgress Report()
        {
            lock (pairs)
            {
                var best = pairs
                    .OrderByDescending(p => p.Value.Score)
                    .ThenBy(p => p.Key) // the order requests finish in never shows
                    .Take(count)
                    .ToList();

                // Scores only rise, so a pair outside the best can be forgotten: it comes back if
                // a later film finds it with a better score.
                pairs.Clear();
                foreach (var (key, pair) in best)
                {
                    pairs[key] = pair;
                }

                return new PlotPairProgress(done, wanted.Count, [.. best.Select(p => p.Value)]);
            }
        }
    }

    private static async Task<IReadOnlyList<SimilarHit>> NeighboursAsync(MeiliClient client, ItemFeatures film, int limit, CancellationToken cancellationToken)
    {
        try
        {
            return await client.SimilarAsync(film.Id.ToString("N"), "Movie", limit, cancellationToken).ConfigureAwait(false);
        }
        catch (MeiliException e) when (e.IsDataProblem && e.Code != "index_not_found")
        {
            return []; // No description, or not embedded yet.
        }
    }

    private static void Add(Dictionary<(Guid, Guid), PlotPair> pairs, FeatureIndex films, Dictionary<Guid, Details> details, IReadOnlySet<string> seriesNames, ItemFeatures film, SimilarHit hit)
    {
        if (!Guid.TryParse(hit.Id, out var id) || films.Find(id) is not { } other)
        {
            return;
        }

        var (a, b) = (films.TitleId(film.Id, true), films.TitleId(id, true));
        if (a == b
            || film.Get(Dimension.Collection).Intersect(other.Get(Dimension.Collection), StringComparer.OrdinalIgnoreCase).Any()
            || details[film.Id].Title.Matches(details[other.Id].Title, seriesNames)
            || LeadCharacters.Shared(details[film.Id].Leads, details[other.Id].Leads)
            || details[film.Id].Text.Value.MentionsAny(details[other.Id].Leads)
            || details[other.Id].Text.Value.MentionsAny(details[film.Id].Leads))
        {
            return;
        }

        var swap = a.CompareTo(b) > 0;
        var key = swap ? (b, a) : (a, b);
        if (!pairs.TryGetValue(key, out var known) || known.Score < hit.Score)
        {
            pairs[key] = swap ? new PlotPair(other, film, hit.Score) : new PlotPair(film, other, hit.Score);
        }
    }

    // What decides whether two films belong together, worked out once per film. Descriptions are
    // only read when they're needed.
    private sealed record Details(TitleWords Title, IReadOnlyList<string[]> Leads, Lazy<FilmText> Text);
}
