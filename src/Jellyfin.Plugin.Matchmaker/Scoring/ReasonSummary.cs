using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>
/// Shortens a score breakdown for the web client's More Like This section: one line for each
/// factor, and a caption made of the strongest ones.
/// </summary>
/// <param name="Caption">The strongest factors, strongest first.</param>
/// <param name="Lines">Every factor that exceeds the threshold; empty when none does.</param>
/// <param name="Total">The title's score, which includes the factors that aren't listed.</param>
/// <param name="InSet">Whether a set relates the two titles, even when that line isn't listed.</param>
public sealed record ReasonSummary(IReadOnlyList<string> Caption, IReadOnlyList<ReasonLine> Lines, double Total, bool InSet)
{
    private const int CaptionLength = 2;
    private const int NamesShown = 3;

    /// <summary>Summarizes one title's breakdown.</summary>
    /// <param name="reasons">The breakdown.</param>
    /// <param name="showSetNames">Whether to name the sets.</param>
    /// <param name="showCollectionNames">
    /// Whether to name the hand-made collections. A user may lack access to a collection that
    /// holds two titles they can see.
    /// </param>
    /// <param name="threshold">The points, added or taken away, that a factor must exceed to be listed.</param>
    /// <returns>The summary; empty when nothing matched.</returns>
    public static ReasonSummary From(IReadOnlyList<ScoreReason> reasons, bool showSetNames, bool showCollectionNames, double threshold)
    {
        ArgumentNullException.ThrowIfNull(reasons);

        // Each shared person has a line of their own in the breakdown. Many small ones can add up
        // to the main reason for a match, so the threshold applies to the factor as a whole.
        var factors = reasons
            .GroupBy(r => r.Kind)
            .Select(g => (Kind: g.Key, Points: g.Sum(r => r.Points), Reasons: g.OrderByDescending(r => r.Points).ToList()))
            .OrderBy(f => f.Kind == ReasonKind.Set ? 0 : f.Kind == ReasonKind.Watched ? 2 : 1)
            .ThenByDescending(f => f.Points)
            .ToList();

        // The caption always has something to say: a set explains the match even at zero points, and
        // a weak match shows the largest factor that can be a reason.
        var matches = factors.Where(f => IsMatch(f.Kind)).ToList();
        var strong = matches.Where(f => f.Kind == ReasonKind.Set || !IsMinor(f.Points, threshold)).ToList();
        var caption = strong.Count > 0 ? strong.Take(CaptionLength) : matches.Take(1);

        return new ReasonSummary(
            [.. caption.Select(f => Label(f.Kind, f.Reasons.Count))],
            [.. factors.Where(f => !IsMinor(f.Points, threshold)).Select(f => new ReasonLine(
                Label(f.Kind, f.Reasons.Count),
                (f.Kind == ReasonKind.Set && !showSetNames) || (f.Kind == ReasonKind.MyCollection && !showCollectionNames) ? null : Detail(f.Kind, f.Reasons),
                Math.Round(f.Points, 1),
                f.Kind == ReasonKind.Set))],
            Math.Round(reasons.Sum(r => r.Points), 1),
            reasons.Any(r => r.Kind == ReasonKind.Set));
    }

    /// <summary>Whether points, added or taken away, are too few to stand out.</summary>
    /// <param name="points">The points, before rounding.</param>
    /// <param name="threshold">The points to exceed.</param>
    /// <returns>True up to and including the threshold.</returns>
    public static bool IsMinor(double points, double threshold) => Math.Abs(points) <= threshold;

    /// <summary>
    /// Whether a factor can be why a title matched. The others only adjust titles that already
    /// share something, so a caption never names them.
    /// </summary>
    private static bool IsMatch(ReasonKind kind)
        => kind is not (ReasonKind.Year or ReasonKind.Rating or ReasonKind.Language or ReasonKind.Country or ReasonKind.Watched or ReasonKind.CollectionOrder);

    private static string? Detail(ReasonKind kind, List<ScoreReason> reasons)
    {
        if (kind is ReasonKind.Set or ReasonKind.Year or ReasonKind.Rating)
        {
            // These read "Label: detail".
            var text = reasons[0].Reason;
            var colon = text.IndexOf(": ", StringComparison.Ordinal);
            return colon < 0 ? text : text[(colon + 2)..];
        }

        var names = reasons.Select(r => r.Shared).OfType<string>().ToList();
        return names.Count == 0
            ? null
            : string.Join(", ", names.Take(NamesShown))
                + (names.Count > NamesShown ? string.Create(CultureInfo.InvariantCulture, $" and {names.Count - NamesShown} more") : string.Empty);
    }

    private static string Label(ReasonKind kind, int count) => kind switch
    {
        ReasonKind.Set => "Manual match",
        ReasonKind.Director => count == 1 ? "Same director" : "Same directors",
        ReasonKind.Writer => count == 1 ? "Same writer" : "Same writers",
        ReasonKind.Creator => count == 1 ? "Same creator" : "Same creators",
        ReasonKind.Producer => count == 1 ? "Same producer" : "Same producers",
        ReasonKind.Composer => count == 1 ? "Same composer" : "Same composers",
        ReasonKind.OtherCrew => "Shared crew",
        ReasonKind.Actor => count == 1 ? "Shared actor" : string.Create(CultureInfo.InvariantCulture, $"{count} shared actors"),
        ReasonKind.SharedPeople => "Shared cast and crew",
        ReasonKind.Characters => "Shared characters",
        ReasonKind.Plot => "Similar plot",
        ReasonKind.SimilarTags => "Similar themes",
        ReasonKind.Genre => "Shared genres",
        ReasonKind.Tag => "Shared tags",
        ReasonKind.Studio => "Shared studio",
        ReasonKind.Collection => "Same film series",
        ReasonKind.MyCollection => "Same collection",
        ReasonKind.Language => "Same language",
        ReasonKind.Country => "Shared country",
        ReasonKind.Year => "Release year",
        ReasonKind.Rating => "Parental rating",
        ReasonKind.Watched => "Already watched",
        _ => "Other"
    };
}

/// <summary>One factor in a <see cref="ReasonSummary"/>.</summary>
/// <param name="Label">The factor, such as "Same director".</param>
/// <param name="Detail">What matched, such as the director's name; null when there's nothing to add.</param>
/// <param name="Points">The points it added, or took away when negative.</param>
/// <param name="IsSet">Whether this is the line for a manual match.</param>
public sealed record ReasonLine(string Label, string? Detail, double Points, bool IsSet = false);
