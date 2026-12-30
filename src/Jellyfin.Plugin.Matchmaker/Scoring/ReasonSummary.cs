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
/// <param name="Lines">Every factor worth showing.</param>
public sealed record ReasonSummary(IReadOnlyList<string> Caption, IReadOnlyList<ReasonLine> Lines)
{
    /// <summary>The points, either way, that a factor needs before it's shown.</summary>
    public const double Threshold = 1;

    private const int CaptionLength = 2;
    private const int NamesShown = 3;

    /// <summary>Summarizes one title's breakdown.</summary>
    /// <param name="reasons">The breakdown.</param>
    /// <param name="showPrivateNames">
    /// Whether to name the sets and hand-made collections. Only administrators can otherwise see
    /// the sets, and a user may lack access to a collection that holds two titles they can see.
    /// </param>
    /// <returns>The summary; empty when nothing matched.</returns>
    public static ReasonSummary From(IReadOnlyList<ScoreReason> reasons, bool showPrivateNames)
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

        // A set and the collection limit explain why a title is listed even at zero points.
        var shown = factors
            .Where(f => Math.Abs(f.Points) >= Threshold || f.Kind is ReasonKind.Set or ReasonKind.CollectionOrder)
            .ToList();
        if (!shown.Any(f => IsMatch(f.Kind)))
        {
            // Every title gets a reason, so a weak match shows the largest factor that can be one.
            shown.InsertRange(0, factors.Where(f => IsMatch(f.Kind) && f.Points > 0).Take(1));
        }

        return new ReasonSummary(
            [.. shown.Where(f => IsMatch(f.Kind)).Take(CaptionLength).Select(f => Label(f.Kind, f.Reasons.Count))],
            [.. shown.Select(f => new ReasonLine(
                Label(f.Kind, f.Reasons.Count),
                f.Kind is ReasonKind.Set or ReasonKind.MyCollection && !showPrivateNames ? null : Detail(f.Kind, f.Reasons),
                Math.Round(f.Points, 1)))]);
    }

    /// <summary>
    /// Whether a factor can be why a title matched. The others only adjust titles that already
    /// share something, so a caption never names them.
    /// </summary>
    private static bool IsMatch(ReasonKind kind)
        => kind is not (ReasonKind.Year or ReasonKind.Rating or ReasonKind.Language or ReasonKind.Country or ReasonKind.Watched or ReasonKind.CollectionOrder);

    private static string? Detail(ReasonKind kind, List<ScoreReason> reasons)
    {
        if (kind is ReasonKind.Set or ReasonKind.Year or ReasonKind.Rating or ReasonKind.CollectionOrder)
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
        ReasonKind.CollectionOrder => "Place in the film series",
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
public sealed record ReasonLine(string Label, string? Detail, double Points);
