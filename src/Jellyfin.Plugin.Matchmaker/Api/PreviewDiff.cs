using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;

namespace Jellyfin.Plugin.Matchmaker.Api;

/// <summary>
/// Compares the preview's results under the settings on the page with the results under the
/// saved settings, so the preview can show how each title moved.
/// </summary>
public static class PreviewDiff
{
    /// <summary>
    /// How many titles each side scores, so a title just outside the shown list can still report
    /// its rank ("was #23") instead of looking new.
    /// </summary>
    public const int Window = 200;

    /// <summary>Whether two sets of settings would score anything differently.</summary>
    /// <param name="a">One set of settings.</param>
    /// <param name="b">The other.</param>
    /// <returns>True when any setting differs.</returns>
    public static bool Differs(PluginConfiguration a, PluginConfiguration b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        foreach (var property in typeof(PluginConfiguration).GetProperties())
        {
            if (property.Name is nameof(PluginConfiguration.ShowReasons) or nameof(PluginConfiguration.ReasonThreshold) or nameof(PluginConfiguration.ShowSetNames))
            {
                continue; // these only change how reasons are displayed
            }

            if (property.Name == nameof(PluginConfiguration.IgnoredTags))
            {
                // The same tags at the same importance, however the list is written.
                var x = Plot.TagText.ParseImportance(a.IgnoredTags);
                var y = Plot.TagText.ParseImportance(b.IgnoredTags);
                if (x.Count != y.Count || x.Any(t => !y.TryGetValue(t.Key, out var v) || v != t.Value))
                {
                    return true;
                }
            }
            else if (property.CanRead && !Equals(property.GetValue(a), property.GetValue(b)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Works out where each title ranked under both sets of settings.</summary>
    /// <param name="current">The results under the settings on the page, best first, up to <see cref="Window"/>.</param>
    /// <param name="saved">The results under the saved settings, best first, up to <see cref="Window"/>.</param>
    /// <param name="limit">How many titles the preview shows.</param>
    /// <returns>
    /// The saved rank and score of each shown title, and the titles the saved settings showed
    /// that the current ones no longer do.
    /// </returns>
    public static Result Compare(IReadOnlyList<ScoredItem> current, IReadOnlyList<ScoredItem> saved, int limit)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(saved);

        var savedRanks = Ranks(saved);
        var currentRanks = Ranks(current);

        var shown = current.Take(limit)
            .Select(s => savedRanks.TryGetValue(s.Id, out var was) ? new Before(was.Rank, was.Score) : null)
            .ToList();

        var dropped = saved.Take(limit)
            .Where(s => !currentRanks.TryGetValue(s.Id, out var now) || now.Rank > limit)
            .Select(s =>
            {
                var was = savedRanks[s.Id];
                currentRanks.TryGetValue(s.Id, out var now);
                return new Dropped(s, was.Rank, was.Score, now?.Rank, now?.Score);
            })
            .ToList();

        return new Result(shown, dropped);
    }

    /// <summary>Finds the titles in Jellyfin's own list that the preview doesn't show.</summary>
    /// <param name="jellyfin">The ids in Jellyfin's list, in its order.</param>
    /// <param name="shown">The ids the preview shows.</param>
    /// <param name="titleOf">Gives the id that stands for an item's title, so copies compare equal.</param>
    /// <returns>Each missing title once, with its rank in Jellyfin's list (1 = first).</returns>
    public static IReadOnlyList<LeftOutTitle> LeftOut(IReadOnlyList<Guid> jellyfin, IEnumerable<Guid> shown, Func<Guid, Guid> titleOf)
    {
        ArgumentNullException.ThrowIfNull(jellyfin);
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(titleOf);

        var seen = shown.Select(titleOf).ToHashSet();
        var missing = new List<LeftOutTitle>();
        for (var i = 0; i < jellyfin.Count; i++)
        {
            if (seen.Add(titleOf(jellyfin[i])))
            {
                missing.Add(new LeftOutTitle(jellyfin[i], i + 1));
            }
        }

        return missing;
    }

    private static Dictionary<Guid, Before> Ranks(IReadOnlyList<ScoredItem> results)
    {
        var ranks = new Dictionary<Guid, Before>();
        for (var i = 0; i < results.Count; i++)
        {
            ranks.TryAdd(results[i].Id, new Before(i + 1, results[i].Score));
        }

        return ranks;
    }

    /// <summary>A title that Jellyfin's own list has and the preview doesn't.</summary>
    /// <param name="Id">The item's id.</param>
    /// <param name="JellyfinRank">Its rank in Jellyfin's list.</param>
    public sealed record LeftOutTitle(Guid Id, int JellyfinRank);

    /// <summary>A title's rank (1 = first) and score under one set of settings.</summary>
    /// <param name="Rank">The rank.</param>
    /// <param name="Score">The score.</param>
    public sealed record Before(int Rank, double Score);

    /// <summary>A title the saved settings showed but the current ones push out of the list.</summary>
    /// <param name="Item">The title, as the saved settings scored it.</param>
    /// <param name="SavedRank">Its rank under the saved settings.</param>
    /// <param name="SavedScore">Its score under the saved settings.</param>
    /// <param name="Rank">Its rank now, or null when it's outside the window or no longer scores.</param>
    /// <param name="Score">Its score now, or null likewise.</param>
    public sealed record Dropped(ScoredItem Item, int SavedRank, double SavedScore, int? Rank, double? Score);

    /// <summary>The comparison.</summary>
    /// <param name="Shown">For each shown title, in order, its saved rank and score; null when the saved settings didn't rank it.</param>
    /// <param name="DroppedOut">The titles that left the list, in their saved order.</param>
    public sealed record Result(IReadOnlyList<Before?> Shown, IReadOnlyList<Dropped> DroppedOut);
}
