using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Matchmaker.Scoring;

namespace Jellyfin.Plugin.Matchmaker.Plot;

/// <summary>Two films with similar descriptions.</summary>
/// <param name="First">One film.</param>
/// <param name="Second">The other film.</param>
/// <param name="Score">Meilisearch's similarity score, 0 to 1.</param>
public sealed record PlotPair(ItemFeatures First, ItemFeatures Second, double Score);

/// <summary>Finds oddities in the whole library with the plot index.</summary>
public static class Curiosities
{
    /// <summary>
    /// How many neighbours to ask for per film. The closest pairs overall are near the top of both
    /// films' own lists, so a few are enough. The spare ones make up for sequels and copies.
    /// </summary>
    public const int NeighboursPerFilm = 30;

    private const int Parallelism = 8;

    /// <summary>
    /// Finds the pairs of films with the closest descriptions. It asks Meilisearch for each film's
    /// nearest neighbours, so the work grows with the number of films and not the number of pairs.
    /// Copies of one film and films in the same TMDb collection aren't paired.
    /// </summary>
    /// <param name="client">The client for the plot index.</param>
    /// <param name="films">The index of every film.</param>
    /// <param name="count">How many pairs to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The pairs, closest first.</returns>
    public static async Task<IReadOnlyList<PlotPair>> SimilarPlotsAsync(MeiliClient client, FeatureIndex films, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(films);

        // Both films usually find each other, and copies find the same neighbours, so each pair of
        // titles is kept once, at its best score.
        var pairs = new Dictionary<(Guid, Guid), PlotPair>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(films.Items, options, async (film, token) =>
        {
            IReadOnlyList<SimilarHit> hits;
            try
            {
                hits = await client.SimilarAsync(film.Id.ToString("N"), "Movie", NeighboursPerFilm, token).ConfigureAwait(false);
            }
            catch (MeiliException e) when (e.IsDataProblem && e.Code != "index_not_found")
            {
                return; // No description, or not embedded yet.
            }

            foreach (var hit in hits)
            {
                if (!Guid.TryParse(hit.Id, out var id) || films.Find(id) is not { } other || !Pairable(films, film, other))
                {
                    continue;
                }

                var (a, b) = (films.TitleId(film.Id, true), films.TitleId(id, true));
                var swap = a.CompareTo(b) > 0;
                var key = swap ? (b, a) : (a, b);
                lock (pairs)
                {
                    if (!pairs.TryGetValue(key, out var known) || known.Score < hit.Score)
                    {
                        pairs[key] = swap ? new PlotPair(other, film, hit.Score) : new PlotPair(film, other, hit.Score);
                    }
                }
            }
        }).ConfigureAwait(false);

        return [.. pairs
            .OrderByDescending(p => p.Value.Score)
            .ThenBy(p => p.Key) // the order requests finish in never shows
            .Take(count)
            .Select(p => p.Value)];
    }

    private static bool Pairable(FeatureIndex films, ItemFeatures a, ItemFeatures b)
        => films.TitleId(a.Id, true) != films.TitleId(b.Id, true)
            && !a.Get(Dimension.Collection).Intersect(b.Get(Dimension.Collection), StringComparer.OrdinalIgnoreCase).Any();
}
