using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class ReasonSummaryTests
{
    private static ScoreReason Actor(string name, double points) => new($"Actor: {name} (billed #9 here, #9 there)", points, ReasonKind.Actor, name);

    [Fact]
    public void SmallFactorsAreAddedTogetherBeforeTheThreshold()
    {
        var summary = ReasonSummary.From([Actor("A", 0.3), Actor("B", 0.4), Actor("C", 0.2), Actor("D", 0.3)], false, false, 1);

        Assert.Equal(["4 shared actors"], summary.Caption);
        Assert.Equal(new ReasonLine("4 shared actors", "B, A, D and 1 more", 1.2), Assert.Single(summary.Lines));
    }

    [Fact]
    public void LeavesOutFactorsBelowTheThresholdAndPutsTheStrongestFirst()
    {
        var summary = ReasonSummary.From(
            [
                new("Year released: same (1999)", 0.9, ReasonKind.Year),
                new("Director: X", 1, ReasonKind.Director, "X"),
                new("Tags: 50% alike (shared: heist)", 15, ReasonKind.Tag, "heist"),
                new("Genres: 60% alike (shared: Crime)", 2, ReasonKind.Genre, "Crime"),
                new("Already watched", -3.8, ReasonKind.Watched)
            ],
            false,
            false,
            0.9);

        Assert.Equal(["Shared tags", "Shared genres"], summary.Caption);
        Assert.Equal(["Shared tags", "Shared genres", "Same director", "Already watched"], summary.Lines.Select(l => l.Label));
        Assert.Equal(-3.8, summary.Lines[^1].Points);
    }

    [Fact]
    public void AWeakMatchStillGetsItsLargestFactor()
    {
        var summary = ReasonSummary.From([Actor("A", 0.2), new("Genres: 10% alike (shared: Drama)", 0.4, ReasonKind.Genre, "Drama")], false, false, 1);

        Assert.Equal(["Shared genres"], summary.Caption);
        Assert.Empty(summary.Lines);
        Assert.Empty(ReasonSummary.From([], false, false, 1).Lines);
    }

    [Fact]
    public void ACaptionNeverNamesAFactorThatOnlyAdjustsAMatch()
    {
        var summary = ReasonSummary.From([Actor("A", 0.2), new("Parental rating: same", 2, ReasonKind.Rating), new("Year released: same (1999)", 1, ReasonKind.Year)], false, false, 0.9);

        Assert.Equal(["Shared actor"], summary.Caption);
        Assert.Equal(["Parental rating", "Release year"], summary.Lines.Select(l => l.Label));
    }

    [Fact]
    public void SetAndCollectionNamesAreShownSeparately()
    {
        ScoreReason[] reasons =
        [
            new("Manual match: Secret name", 100, ReasonKind.Set),
            new("Your collections: 100% alike (shared: Private)", 2, ReasonKind.MyCollection, "Private")
        ];

        IEnumerable<string?> Details(bool sets, bool collections) => ReasonSummary.From(reasons, sets, collections, 1).Lines.Select(l => l.Detail);
        Assert.Equal([null, null], Details(false, false));
        Assert.Equal(["Secret name", null], Details(true, false));
        Assert.Equal([null, "Private"], Details(false, true));
        Assert.False(new PluginConfiguration().ShowSetNames);
    }

    [Fact]
    public void ASetShowsEvenWithoutABonus()
    {
        var summary = ReasonSummary.From([new("Manual match: S", 0, ReasonKind.Set), new("Director: X", 1, ReasonKind.Director, "X")], false, false, 0.9);

        Assert.Equal(["Manual match", "Same director"], summary.Caption);
        Assert.True(summary.InSet);
    }

    [Fact]
    public void TheDefaultThresholdHidesTwoPointsEitherWay()
    {
        var threshold = new PluginConfiguration().ReasonThreshold;
        var summary = ReasonSummary.From(
            [
                new("Tags: 9% alike (shared: a)", 2.001, ReasonKind.Tag, "a"),
                new("Genres: 60% alike (shared: Crime)", 2, ReasonKind.Genre, "Crime"),
                new("Parental rating: same", 2, ReasonKind.Rating),
                new("Already watched", -2, ReasonKind.Watched)
            ],
            false,
            false,
            threshold);

        Assert.Equal(["Shared tags"], summary.Lines.Select(l => l.Label));
        Assert.Equal(["Shared tags"], summary.Caption);
        Assert.False(ReasonSummary.IsMinor(-2.001, threshold));

        // The total still counts what's hidden.
        Assert.Equal(4, summary.Total);
    }
}
