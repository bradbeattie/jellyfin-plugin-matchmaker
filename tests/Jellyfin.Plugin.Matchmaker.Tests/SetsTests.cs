using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Jellyfin.Plugin.Matchmaker.Sets;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

/// <summary>Hand-made sets earn a bonus on top of what they score, and always show.</summary>
public class SetsTests
{
    private static ItemFeatures Film(string name, params string[] externalIds)
        => new(Guid.NewGuid(), name) { PresentationKey = name.ToLowerInvariant(), ExternalIds = externalIds };

    private static SimilarityWeights DirectorWeights(double minimum = 0)
    {
        var w = new SimilarityWeights { MinimumScore = minimum };
        w.PerMatch[Dimension.Director] = 30;
        return w;
    }

    private static IReadOnlyList<ScoredItem> Score(ItemFeatures source, IEnumerable<ItemFeatures> library, string sets, SimilarityWeights? weights = null, ScoreRequest? request = null, bool series = false)
    {
        request ??= new ScoreRequest { Limit = 50 };
        request.Explain = true;
        request.SetMembers = FilmSetIndex.Parse(sets).MembersFor(source.ExternalIds, series);
        return FeatureIndex.Build(library.Prepend(source)).Score(source, request, weights ?? DirectorWeights());
    }

    [Fact]
    public void SetMembersEarnTheBonusAndLead_EvenSharingNothing()
    {
        var source = Film("Source", "Imdb:tt1000001").With(Dimension.Director, "Director D");
        var first = Film("First in set", "Imdb:tt1000002");
        var second = Film("Second in set", "Imdb:tt1000003");
        var sameDirector = Film("Same director", "Imdb:tt1000004").With(Dimension.Director, "Director D");

        var results = Score(source, [sameDirector, second, first], "My set: [tt1000001, tt1000002, tt1000003]");

        // Ties between set members can come in either order.
        Assert.Equal(new[] { "First in set", "Second in set" }, results.Take(2).Select(r => r.Name).Order());
        Assert.Equal("Same director", results[2].Name);
        Assert.Equal(new[] { "My set" }, results[0].Sets);
        Assert.Null(results[2].Sets);
        Assert.Equal(100, results[0].Score, 6);
        var line = Assert.Single(results[0].Reasons!);
        Assert.Equal("Manual match: My set", line.Reason);
        Assert.Equal(100, line.Points, 6);
        Assert.Equal(ReasonKind.Set, line.Kind);
    }

    [Fact]
    public void ASetMemberThatAlsoScoresListsTheSetFirstAndKeepsItsPoints()
    {
        var a = Film("A", "Imdb:tt01").With(Dimension.Director, "D");
        var b = Film("B", "Imdb:tt02").With(Dimension.Director, "D");

        var only = Assert.Single(Score(a, [b], "pair: [tt01, tt02]"));

        Assert.Equal(130, only.Score, 6);
        Assert.Equal(ReasonKind.Set, only.Reasons![0].Kind);
        Assert.Equal(ReasonKind.Director, only.Reasons[1].Kind);
    }

    [Fact]
    public void WithNoBonusSetMembersStillShowOnTheirOwnScore()
    {
        var a = Film("A", "Imdb:tt01").With(Dimension.Director, "D");
        var member = Film("Member", "Imdb:tt02");
        var sameDirector = Film("Same director", "Imdb:tt03").With(Dimension.Director, "D");
        var weights = DirectorWeights();
        weights.SetBonus = 0;

        var results = Score(a, [member, sameDirector], "pair: [tt01, tt02]", weights);

        Assert.Equal(new[] { "Same director", "Member" }, results.Select(r => r.Name));
        Assert.Equal(0, results[1].Score, 6);
        Assert.Equal("Manual match: pair", Assert.Single(results[1].Reasons!).Reason);
    }

    [Fact]
    public void TheBonusComesFromTheSettings()
    {
        Assert.Equal(100, SimilarityWeights.FromConfiguration(new Configuration.PluginConfiguration()).SetBonus, 6);
        Assert.Equal(25, SimilarityWeights.FromConfiguration(new Configuration.PluginConfiguration { SetBonus = 25 }).SetBonus, 6);
        Assert.Equal(0, SimilarityWeights.FromConfiguration(new Configuration.PluginConfiguration { UseSets = false }).SetBonus);
    }

    [Fact]
    public void SetMembersIgnoreTheMinimumScoreAndTheWatchedPenalty()
    {
        var a = Film("A", "Imdb:tt01");
        var watched = Film("Watched", "Imdb:tt02");
        var weights = DirectorWeights(minimum: 100);
        weights.WatchedPenalty = 1; // a watched title would lose everything

        var only = Assert.Single(Score(a, [watched], "pair: [tt01, tt02]", weights, new ScoreRequest { Limit = 50, Played = new HashSet<Guid> { watched.Id } }));

        Assert.Equal("Watched", only.Name);
        Assert.True(only.Watched);
    }

    [Fact]
    public void SetMembersStillRespectAccessExclusionsAndTheLimit()
    {
        var a = Film("A", "Imdb:tt01");
        var hidden = Film("Hidden", "Imdb:tt02");
        var shownElsewhere = Film("Shown elsewhere", "Imdb:tt03");
        var third = Film("Third", "Imdb:tt04");
        var fourth = Film("Fourth", "Imdb:tt05");
        var request = new ScoreRequest
        {
            Limit = 1,
            IsAllowed = id => id != hidden.Id,
            Exclude = new HashSet<Guid> { shownElsewhere.Id }
        };

        var results = Score(a, [hidden, shownElsewhere, third, fourth], "group: [tt01, tt02, tt03, tt04, tt05]", request: request);

        Assert.Equal(new[] { "Third" }, results.Select(r => r.Name));
    }

    [Fact]
    public void TheViewedTitleAndItsCopiesNeverShowForThemselves()
    {
        var a = Film("A", "Imdb:tt01", "Tmdb:1");
        var copyOfA = Film("A (4K)", "Tmdb:1");
        var b = Film("B", "Imdb:tt02");

        var results = Score(a, [copyOfA, b], "pair: [tt01, tt02]");

        Assert.Equal(new[] { "B" }, results.Select(r => r.Name));
    }

    [Fact]
    public void ATitleListedByTwoIdsOrInTwoLibrariesShowsOnceWithEverySet()
    {
        var a = Film("A", "Imdb:tt01");
        var b = Film("B", "Imdb:tt02", "Tmdb:2");
        var bCopy = Film("B (other library)", "Tmdb:2");

        var only = Assert.Single(Score(a, [b, bCopy], """
            by imdb: [tt01, tt02]
            by tmdb: [tt01, "tmdb:2"]
            """));

        Assert.Equal(new[] { "by imdb", "by tmdb" }, only.Sets);
    }

    [Fact]
    public void TitlesOutsideTheLibraryAreSkipped()
    {
        var a = Film("A", "Imdb:tt01");
        var b = Film("B", "Imdb:tt03");

        var results = Score(a, [b], "group: [tt01, tt02, tt03]");

        Assert.Equal(new[] { "B" }, results.Select(r => r.Name));
    }

    [Fact]
    public void SubGroupsKeepTheirMeaning()
    {
        var a = Film("Film A", "Imdb:tt2000001");
        var b = Film("Film B", "Imdb:tt2000002");
        var c = Film("Film C", "Imdb:tt2000003");
        const string sets = "Nested: [[tt2000001, tt2000002], tt2000003]";

        Assert.Equal(new[] { "Film C" }, Score(a, [b, c], sets).Select(r => r.Name));
        Assert.Equal(new[] { "Film A", "Film B" }, Score(c, [a, b], sets).Select(r => r.Name));
    }

    [Fact]
    public void SeriesMatchByImdbAndTvdbButNotByTmdb()
    {
        var seriesA = Film("Series A", "Imdb:tt3000001", "Tvdb:300001", "Tmdb:4001");
        var seriesB = Film("Series B", "Imdb:tt3000002", "Tvdb:300002");
        var tmdbClash = Film("Series with TMDb id 4002", "Tmdb:4002");
        const string sets = """
            Pair by imdb: [tt3000001, tt3000002]
            Pair by tvdb: ["tvdb:300001", "tvdb:300002"]
            movie ids: ["tmdb:4001", "tmdb:4002"]
            """;

        var only = Assert.Single(Score(seriesA, [seriesB, tmdbClash], sets, series: true));

        Assert.Equal("Series B", only.Name);
        Assert.Equal(new[] { "Pair by imdb", "Pair by tvdb" }, only.Sets);
    }

    [Fact]
    public void MembersForReturnsNullWhenNothingRelates()
    {
        var sets = FilmSetIndex.Parse("pair: [tt01, tt02]");

        Assert.Null(sets.MembersFor(["Imdb:tt99"], false));
        Assert.Null(sets.MembersFor([], false));
        Assert.Null(FilmSetIndex.Empty.MembersFor(["Imdb:tt01"], false));
        Assert.Equal(new[] { ("imdb:tt02", "pair") }, sets.MembersFor(["Imdb:tt01", "Tmdb:5"], false));
    }

    [Fact]
    public void WithoutSetsNothingChanges()
    {
        var a = Film("A", "Imdb:tt01").With(Dimension.Director, "D");
        var b = Film("B", "Imdb:tt02");
        var c = Film("C", "Imdb:tt03").With(Dimension.Director, "D");

        Assert.Equal(new[] { "C" }, Score(a, [b, c], string.Empty).Select(r => r.Name));
    }

    [Fact]
    public void VeryDeepNestingIsAProblemToReportNotACrash()
    {
        var text = "A: " + new string('[', 100_000) + "tt1" + new string(']', 100_000) + "\n";

        var index = FilmSetIndex.Parse(text);

        Assert.True(index.Failed);
        Assert.Equal(["The lists are nested too deeply."], index.Warnings);
    }
}
