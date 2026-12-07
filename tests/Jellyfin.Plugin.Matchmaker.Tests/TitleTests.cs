using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class TitleTests
{
    // Enough unrelated titles that "the" and "part" are common words.
    private static readonly string[] Library =
    [
        "The Matrix", "The Mummy", "The Thing", "The Thing", "Dune", "Dune: Part Two", "Rocky", "Rocky II",
        "Alien", "Aliens", "Love Actually", "Love Story", "Part of the Family", "The Godfather Part II",
        "The Birds", "The Departed", "The Prestige", "The Lighthouse", "The Shining", "The Others",
        "Heat", "Heathers", "Jaws", "Glass", "Up", "Us"
    ];

    private static TitleIndex Index() => TitleIndex.Build(Library);

    private static double Similarity(string source, string other)
        => Index().Score(source, new HashSet<int>()).GetValueOrDefault(Array.IndexOf(Library, other));

    [Fact]
    public void WordsAreNormalised()
    {
        Assert.Equal(["rocky", "2"], TitleIndex.Words("Rocky II"));
        Assert.Equal(["rocky", "2"], TitleIndex.Words("Rocky Two"));
        Assert.Equal(["alien"], TitleIndex.Words("Aliens"));
        Assert.Equal(["glass"], TitleIndex.Words("Glass"));
        Assert.Equal(["amelie"], TitleIndex.Words("Amélie"));
        Assert.Equal(["ocean", "11"], TitleIndex.Words("Ocean's 11"));
        Assert.Empty(TitleIndex.Words("  "));
    }

    [Fact]
    public void TheSameNameMatchesFully()
    {
        Assert.Equal(1, Similarity("The Thing", "The Thing"), 3);
    }

    [Fact]
    public void SequelsAndPluralsMatch()
    {
        Assert.InRange(Similarity("Dune", "Dune: Part Two"), TitleIndex.Threshold, 0.99);
        Assert.InRange(Similarity("Rocky", "Rocky II"), TitleIndex.Threshold, 0.99);
        Assert.Equal(1, Similarity("Alien", "Aliens"), 3);
    }

    [Fact]
    public void CommonOrMerelySimilarWordsDoNotMatch()
    {
        Assert.Equal(0, Similarity("The Matrix", "The Mummy"));
        Assert.Equal(0, Similarity("Love Actually", "Love Story"));
        Assert.Equal(0, Similarity("Heat", "Heathers"));
        Assert.Equal(0, Similarity("Up", "Us"));
        Assert.Equal(0, Similarity("Part of the Family", "The Godfather Part II"));
    }

    [Fact]
    public void TitlesScoreInTheFullIndexWithAnExplanation()
    {
        var weights = SimilarityWeights.FromConfiguration(new PluginConfiguration());
        var source = new ItemFeatures(Guid.NewGuid(), "Dune");
        var sequel = new ItemFeatures(Guid.NewGuid(), "Dune: Part Two");
        var unrelated = Library.Where(t => !t.StartsWith("Dune", StringComparison.Ordinal)).Select(t => new ItemFeatures(Guid.NewGuid(), t));

        var results = FeatureIndex.Build([source, sequel, .. unrelated]).Score(source, new ScoreRequest { Explain = true }, weights);

        var match = Assert.Single(results);
        Assert.Equal(sequel.Id, match.Id);
        var reason = Assert.Single(match.Reasons!);
        Assert.Equal(ReasonKind.Title, reason.Kind);
        Assert.StartsWith("Similar title: dune (", reason.Reason, StringComparison.Ordinal);
        Assert.InRange(reason.Points, weights.Title * TitleIndex.Threshold * TitleIndex.Threshold, weights.Title);
    }

    [Fact]
    public void TitlesCanBeSwitchedOff()
    {
        var weights = SimilarityWeights.FromConfiguration(new PluginConfiguration { UseTitle = false });
        var source = new ItemFeatures(Guid.NewGuid(), "The Thing");
        var remake = new ItemFeatures(Guid.NewGuid(), "The Thing");

        Assert.Empty(FeatureIndex.Build([source, remake]).Score(source, new ScoreRequest(), weights));
    }
}
