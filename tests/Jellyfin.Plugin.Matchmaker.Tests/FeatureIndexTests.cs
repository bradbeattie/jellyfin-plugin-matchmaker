using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

internal static class TestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}

public class FeatureIndexTests
{
    private static ItemFeatures Film(string name) => new(Guid.NewGuid(), name) { PresentationKey = name.ToLowerInvariant() };

    private static SimilarityWeights Weights(params (Dimension Dimension, double Points)[] perMatch)
    {
        var w = new SimilarityWeights();
        foreach (var (dimension, points) in perMatch)
        {
            w.PerMatch[dimension] = points;
        }

        return w;
    }

    private static IReadOnlyList<ScoredItem> Score(ItemFeatures source, IEnumerable<ItemFeatures> library, SimilarityWeights weights, ScoreRequest? request = null)
        => FeatureIndex.Build(library.Prepend(source)).Score(source, request ?? new ScoreRequest { Limit = 50 }, weights);

    [Fact]
    public void FindsItemsByExternalIdAsJellyfinStoresThem()
    {
        // Jellyfin's provider names are capitalised ("Imdb"), as LibraryFeatureIndex stores them.
        var matrix = Film("The Matrix").Also(f => f.ExternalIds = ["Imdb:tt0133093", "Tmdb:603"]);
        var copy = Film("The Matrix (4K)").Also(f => f.ExternalIds = ["Imdb:tt0133093"]);
        var other = Film("Other").Also(f => f.ExternalIds = ["Imdb:tt0000001"]);
        var index = FeatureIndex.Build([matrix, copy, other]);

        Assert.Equal(new[] { matrix.Id, copy.Id }.Order(), index.FindByExternalId("Imdb:tt0133093").Order());
        Assert.Equal([matrix.Id], index.FindByExternalId("Tmdb:603"));
        Assert.Equal([matrix.Id], index.FindByExternalId("tmdb:603"));
        Assert.Empty(index.FindByExternalId("Imdb:tt9999999"));
    }

    [Fact]
    public void SharedDirectorOutranksSharedGenre()
    {
        var source = Film("Quiet Hotel").With(Dimension.Director, "Dana Reyes").With(Dimension.Genre, "Drama");
        var genreOnly = Film("Some Drama").With(Dimension.Genre, "Drama");
        var sameDirector = Film("Slow Afternoon").With(Dimension.Director, "Dana Reyes");

        var results = Score(source, [genreOnly, sameDirector], Weights((Dimension.Director, 30), (Dimension.Genre, 8)));

        Assert.Equal(new[] { "Slow Afternoon", "Some Drama" }, results.Select(r => r.Name));
        Assert.Equal(30, results[0].Score, 6);
        Assert.Equal(8, results[1].Score, 6);
    }

    [Fact]
    public void WritersProducersComposersAndCreatorsAllCount()
    {
        var source = Film("Source")
            .With(Dimension.Writer, "W").With(Dimension.Producer, "P").With(Dimension.Composer, "C").With(Dimension.Creator, "K");
        var writer = Film("Writer").With(Dimension.Writer, "W");
        var producer = Film("Producer").With(Dimension.Producer, "P");
        var composer = Film("Composer").With(Dimension.Composer, "C");
        var creator = Film("Creator").With(Dimension.Creator, "K");

        var results = Score(
            source,
            [writer, producer, composer, creator],
            Weights((Dimension.Writer, 20), (Dimension.Producer, 6), (Dimension.Composer, 10), (Dimension.Creator, 30)));

        Assert.Equal(new[] { "Creator", "Writer", "Composer", "Producer" }, results.Select(r => r.Name));
    }

    [Fact]
    public void CommonGenreCountsLessThanRareOne()
    {
        var source = Film("Ember").With(Dimension.Genre, "Drama", "Heist");
        var filler = Enumerable.Range(0, 10).Select(i => Film("Filler " + i).With(Dimension.Genre, "Drama"));
        var dramaMatch = Film("Drama match").With(Dimension.Genre, "Drama");
        var heistMatch = Film("Heist match").With(Dimension.Genre, "Heist");
        var library = filler.Append(dramaMatch).Append(heistMatch).ToList();

        var weights = Weights((Dimension.Genre, 10));
        weights.RarityStrength = 1;
        var withRarity = Score(source, library, weights);

        Assert.Equal("Heist match", withRarity[0].Name);
        Assert.Equal(10, withRarity[0].Score, 6); // only two titles have "Heist": no discount
        Assert.True(withRarity.Single(r => r.Name == "Drama match").Score < 1);

        weights.RarityStrength = 0;
        var without = Score(source, library, weights);
        Assert.Equal(10, without.Single(r => r.Name == "Drama match").Score, 6);
        Assert.Equal(10, without.Single(r => r.Name == "Heist match").Score, 6);
    }

    [Theory]
    [InlineData(2, 1.0)]
    [InlineData(3, 0.7071)]
    [InlineData(5, 0.3536)]
    [InlineData(10, 0.0625)]
    public void TagPointsHalveEveryHalfLife(int titles, double expected)
        => Assert.Equal(expected, FeatureIndex.Exponential(titles, 2), 4);

    [Fact]
    public void RareTagsEarnFullPointsAndCommonTagsNone()
    {
        var source = Film("Source").With(Dimension.Tag, "heist", "rare");
        var filler = Enumerable.Range(0, 30).Select(i => Film("Filler " + i).With(Dimension.Tag, "heist"));
        var rare = Film("Rare match").With(Dimension.Tag, "rare");
        var common = Film("Common match").With(Dimension.Tag, "heist").With(Dimension.Language, "en");
        source.With(Dimension.Language, "en");
        var weights = Weights((Dimension.Tag, 20), (Dimension.Language, 3));
        weights.RarityStrength = 0.9;
        weights.Curves[Dimension.Tag] = (RarityCurve.Exponential, 2);

        var results = Score(source, filler.Append(rare).Append(common), weights, new ScoreRequest { Explain = true, Limit = 50 });

        Assert.Equal(20, results.Single(r => r.Name == "Rare match").Score, 6);
        // "heist" is in 32 titles: too common to count, so the language can't add to it either.
        Assert.DoesNotContain(results, r => r.Name == "Common match");

        weights.Curves[Dimension.Tag] = (RarityCurve.Log, 0.9);
        Assert.Contains(Score(source, filler.Append(rare).Append(common), weights), r => r.Name == "Common match");
    }

    [Fact]
    public void EachKindOfValueCanHaveItsOwnCurve()
    {
        var source = Film("Source").With(Dimension.Genre, "Drama").With(Dimension.Studio, "Big");
        var library = Enumerable.Range(0, 20).Select(i => Film("Film " + i).With(Dimension.Genre, "Drama").With(Dimension.Studio, "Big")).ToList();
        var weights = Weights((Dimension.Genre, 10), (Dimension.Studio, 10));
        weights.RarityStrength = 0.9;
        weights.Curves[Dimension.Genre] = (RarityCurve.None, 0);
        weights.Curves[Dimension.Studio] = (RarityCurve.Exponential, 7);

        var score = Score(source, library, weights)[0].Score;

        // Drama keeps all 10 points; "Big" is in 21 titles, 19 past two, so 10 * 0.5^(19/7).
        Assert.Equal(10 + (10 * Math.Pow(0.5, 19 / 7.0)), score, 6);

        weights.Curves[Dimension.Studio] = (RarityCurve.PowerLaw, 1);
        Assert.Equal(10 + (10 * 2.0 / 21), Score(source, library, weights)[0].Score, 6);

        // "Discount common values" off: no curve applies.
        var off = SimilarityWeights.FromConfiguration(new PluginConfiguration { UseRarity = false });
        Assert.All(off.Curves.Values, c => Assert.Equal((RarityCurve.None, 0.0), c));
    }

    [Theory]
    [InlineData("Exponential", 5, RarityCurve.Exponential, 5)]
    [InlineData("halflife", 5, RarityCurve.Exponential, 5)] // the name from earlier builds
    [InlineData("PowerLaw", 5, RarityCurve.PowerLaw, 1.5)]
    [InlineData("None", 5, RarityCurve.None, 0)]
    [InlineData("auto", 5, RarityCurve.Auto, 0.5)]
    [InlineData("Exponential", 0, RarityCurve.Log, 0.4)]
    [InlineData("Shared", 5, RarityCurve.Log, 0.4)]
    [InlineData("bogus", 5, RarityCurve.Log, 0.4)]
    [InlineData("7", 5, RarityCurve.Log, 0.4)]
    public void CurveSettingsAreReadSafely(string name, double halfLife, RarityCurve curve, double expected)
    {
        var w = SimilarityWeights.FromConfiguration(new PluginConfiguration
        {
            StudioRarity = name, StudioHalfLife = halfLife, StudioPowerLawExponent = 1.5, StudioLogStrengthPercent = 40, StudioAutoMultiplier = 0.5
        });
        Assert.Equal((curve, expected), w.Curves[Dimension.Studio]);
    }

    [Fact]
    public void AnUnsetLogStrengthUsesTheOldSingleStrength()
    {
        var w = SimilarityWeights.FromConfiguration(new PluginConfiguration { RarityStrengthPercent = 40, GenreLogStrengthPercent = null, StudioLogStrengthPercent = 70 });
        Assert.Equal((RarityCurve.Log, 0.4), w.Curves[Dimension.Genre]);
        Assert.Equal((RarityCurve.Log, 0.7), w.Curves[Dimension.Studio]);
        Assert.Equal(0.4, w.RarityStrength, 6); // genre mismatches follow the genre strength
    }

    [Theory]
    [InlineData(2, 1.0)]
    [InlineData(3, 0.6667)]
    [InlineData(5, 0.4)]
    [InlineData(100, 0.02)]
    public void PowerLawKeepsHalfThePointsPerDoubling(int titles, double expected)
        => Assert.Equal(expected, FeatureIndex.PowerLaw(titles, 1), 4);

    [Fact]
    public void TheTypicalSizeIsTheAverageTitlesPerValue()
    {
        var stats = RarityStats.Of([1, 1, 2, 8]);
        Assert.Equal(new RarityStats(4, 12, 8), stats);
        Assert.Equal(3, stats.Typical, 6);
        Assert.Equal(0, RarityStats.Of([]).Typical);
    }

    [Fact]
    public void AutoScalesEachKindByItsTypicalSize()
    {
        // 40 films. Tags: 20 one-off tags plus "heist" in 10 films (typical 30 / 21 = 1.43).
        // Genres: "Drama" in 30 films and "Thriller" in 10 (typical 20).
        var films = Enumerable.Range(0, 40).Select(i => Film("Film " + i)
            .With(Dimension.Tag, i < 20 ? ["one-off " + i] : i < 30 ? ["heist"] : [])
            .With(Dimension.Genre, i < 30 ? "Drama" : "Thriller")).ToList();
        var source = Film("Source").With(Dimension.Tag, "heist").With(Dimension.Genre, "Thriller");
        var index = FeatureIndex.Build(films.Prepend(source));
        var weights = Weights((Dimension.Tag, 10), (Dimension.Genre, 10));
        weights.Curves[Dimension.Tag] = (RarityCurve.Auto, 1);
        weights.Curves[Dimension.Genre] = (RarityCurve.Auto, 1);

        var tags = index.StatsFor(Dimension.Tag);
        var genres = index.StatsFor(Dimension.Genre);
        Assert.Equal(21, tags.Values);
        Assert.Equal(31.0 / 21, tags.Typical, 6); // the source's "heist" makes 11
        Assert.Equal(41.0 / 2, genres.Typical, 6);

        // "heist" (11 films) is common for a tag; "Thriller" (11 films) is rare for a genre.
        var tagShare = index.Discount(Dimension.Tag, 11, weights);
        var genreShare = index.Discount(Dimension.Genre, 11, weights);
        Assert.Equal(Math.Pow(0.5, 9 / (31.0 / 21)), tagShare, 6);
        Assert.Equal(Math.Pow(0.5, 9 / 20.5), genreShare, 6);
        Assert.True(genreShare > 0.7 && tagShare < 0.02);

        // The multiplier stretches the half-life.
        weights.Curves[Dimension.Tag] = (RarityCurve.Auto, 4);
        Assert.Equal(Math.Pow(0.5, 9 / (4 * 31.0 / 21)), index.Discount(Dimension.Tag, 11, weights), 6);
    }

    [Fact]
    public void TheBreakdownNamesTheTypicalSizeForAuto()
    {
        var films = Enumerable.Range(0, 6).Select(i => Film("Film " + i).With(Dimension.Genre, "Drama")).ToList();
        var source = Film("Source").With(Dimension.Genre, "Drama");
        var weights = Weights((Dimension.Genre, 10));
        weights.Curves[Dimension.Genre] = (RarityCurve.Auto, 0.5);

        var result = Score(source, films, weights, new ScoreRequest { Explain = true })[0];

        // One genre in all 7 titles: typical 7, half-life 3.5, 5 titles past two.
        var reason = Assert.Single(result.Reasons!);
        Assert.StartsWith("Genre: Drama (in 7 of your titles; a typical genre is in 7.0; score dropped by", reason.Reason, StringComparison.Ordinal);
        Assert.Equal(10 * Math.Pow(0.5, 5 / 3.5), reason.Points, 6);
    }

    [Fact]
    public void SharedPeopleAlwaysEarnTheirFullWeight()
    {
        var source = Film("Source").With(Dimension.Director, "Prolific").With(Dimension.Actor, "Everywhere");
        var others = Enumerable.Range(0, 30).Select(i => Film("Film " + i).With(Dimension.Director, "Prolific").With(Dimension.Actor, "Everywhere")).ToList();
        var weights = Weights((Dimension.Director, 2), (Dimension.Actor, 3));
        weights.RarityStrength = 1;

        var results = Score(source, others, weights, new ScoreRequest { Explain = true });

        Assert.All(results, r => Assert.Equal(5, r.Score, 6));
        Assert.Contains(results[0].Reasons!, r => r.Reason == "Director: Prolific"); // no discount to mention
    }

    [Fact]
    public void TheBreakdownShowsTheRarityDiscount()
    {
        var source = Film("Source").With(Dimension.Genre, "Drama", "Heist");
        var filler = Enumerable.Range(0, 1200).Select(i => Film("Drama " + i).With(Dimension.Genre, "Drama"));
        var heist = Film("Heist film").With(Dimension.Genre, "Heist", "Drama");
        var weights = Weights((Dimension.Genre, 8));
        weights.RarityStrength = 0.7;

        var result = Score(source, filler.Append(heist), weights, new ScoreRequest { Explain = true }).Single(r => r.Name == "Heist film");

        var drama = result.Reasons!.Single(r => r.Reason.StartsWith("Genre: Drama", StringComparison.Ordinal));
        var rarity = drama.Points / 8;
        Assert.InRange(rarity, 0.30, 0.40);
        Assert.Equal(
            string.Create(CultureInfo.InvariantCulture, $"Genre: Drama (in 1,202 of your titles, score dropped by {(1 - rarity) * 100:F0}% from 8.0 to {drama.Points:F1})"),
            drama.Reason);
        Assert.Contains(result.Reasons!, r => r.Reason == "Genre: Heist" && r.Points == 8); // only two titles: no discount
    }

    [Fact]
    public void RarityFollowsDocumentFrequency()
    {
        var index = FeatureIndex.Build(Enumerable.Range(0, 1000).Select(i => Film("F" + i)));

        Assert.Equal(1, index.Rarity(2, 1), 6);
        Assert.Equal(0, index.Rarity(1000, 1), 6);
        Assert.Equal(0.3, index.Rarity(1000, 0.7), 6); // floor is 1 - strength
        Assert.Equal(1, index.Rarity(500, 0), 6);

        var half = index.Rarity(500, 1);
        Assert.InRange(half, 0.05, 0.15);
    }

    [Fact]
    public void WatchedTitleLosesHalfItsScoreButStays()
    {
        var source = Film("Source").With(Dimension.Genre, "Noir");
        var watched = Film("Watched").With(Dimension.Genre, "Noir");
        var unwatched = Film("Unwatched").With(Dimension.Genre, "Noir");

        var weights = Weights((Dimension.Genre, 10));
        weights.WatchedPenalty = 0.5;
        var results = Score(source, [watched, unwatched], weights, new ScoreRequest { Limit = 10, Played = new HashSet<Guid> { watched.Id } });

        Assert.Equal(new[] { "Unwatched", "Watched" }, results.Select(r => r.Name));
        Assert.Equal(5, results[1].Score, 6);
        Assert.True(results[1].Watched);
        Assert.False(results[0].Watched);
    }

    [Fact]
    public void ActorPointsFollowBillingInBothTitles()
    {
        var source = Film("Source").With(Dimension.Actor, "Lead", "X", "Y", "Z");
        var leadAsLead = Film("Lead as lead").With(Dimension.Actor, "Lead");
        var leadFourth = Film("Lead fourth").With(Dimension.Actor, "a", "b", "c", "Lead");
        var leadFifth = Film("Lead fifth").With(Dimension.Actor, "a", "b", "c", "d", "Lead");
        var sharesFourthBilled = Film("Shares Z").With(Dimension.Actor, "Z");

        var weights = Weights((Dimension.Actor, 10));
        weights.ActorHalfPointBilling = 4; // 4th billed counts half
        var results = Score(source, [leadAsLead, leadFourth, leadFifth, sharesFourthBilled], weights);

        Assert.Equal(new[] { "Lead as lead", "Lead fourth", "Shares Z", "Lead fifth" }, results.Select(r => r.Name));
        Assert.Equal(10, results[0].Score, 6);
        Assert.Equal(5, results[1].Score, 6);         // 1 × 0.5
        Assert.Equal(5, results[2].Score, 6);         // the same, the other way round
        Assert.Equal(10.0 * 3 / 7, results[3].Score, 6); // past the half point it keeps falling but still counts
    }

    [Fact]
    public void TopBillingCountsMoreThanEveryLaterBilling()
    {
        Assert.Equal(1, FeatureIndex.Billing(0, 15), 6);
        Assert.Equal(0.5, FeatureIndex.Billing(14, 15), 6);        // 15th billed
        Assert.Equal(14.0 / 27, FeatureIndex.Billing(13, 15), 6);  // 14th billed, about 0.52
        Assert.Equal(14.0 / 43, FeatureIndex.Billing(29, 15), 6);  // 30th, about a third
        Assert.Equal(14.0 / 113, FeatureIndex.Billing(99, 15), 6); // 100th, about an eighth

        for (var rank = 1; rank < 200; rank++)
        {
            Assert.True(FeatureIndex.Billing(rank, 15) < FeatureIndex.Billing(rank - 1, 15));
            Assert.True(FeatureIndex.Billing(rank, 15) > 0);
        }
    }

    [Fact]
    public void ACameoCountsLessThanASharedTagByDefault()
    {
        var weights = SimilarityWeights.FromConfiguration(new PluginConfiguration());
        weights.RarityStrength = 0;
        var source = Film("Source").With(Dimension.Actor, "Lead");
        var cameo = Film("Cameo").With(Dimension.Actor, Enumerable.Range(1, 14).Select(i => "Extra " + i).Append("Lead").ToArray());
        var coLead = Film("Co-lead").With(Dimension.Actor, "Someone", "Lead");

        var results = Score(source, [cameo, coLead], weights);

        var actor = weights.For(Dimension.Actor);
        Assert.Equal(actor * 0.8, results.Single(r => r.Name == "Co-lead").Score, 6);
        Assert.Equal(actor * 4 / 18, results.Single(r => r.Name == "Cameo").Score, 6); // about a fifth
        Assert.True(results.Single(r => r.Name == "Cameo").Score < weights.For(Dimension.Tag));
    }

    private static double Bonus(ScoredItem item)
        => item.Reasons!.Where(r => r.Reason.StartsWith("Shared people:", StringComparison.Ordinal)).Sum(r => r.Points);

    private static SimilarityWeights PeopleWeights()
    {
        var w = Weights((Dimension.Director, 30), (Dimension.Writer, 20), (Dimension.Actor, 15));
        w.ActorHalfPointBilling = 5;
        w.SharedPeople = 40;
        return w;
    }

    [Fact]
    public void ReunitedTeamScoresFarAboveASharedLead()
    {
        var weights = SimilarityWeights.FromConfiguration(new PluginConfiguration());
        weights.RarityStrength = 0;
        var source = Film("Ribbon Day").With(Dimension.Director, "Gale").With(Dimension.Writer, "Gale", "Ross")
            .With(Dimension.Actor, "A", "B", "C", "D", "E", "F", "G", "H");
        var reunion = Film("Folk Revival").With(Dimension.Director, "Gale").With(Dimension.Writer, "Gale", "Ross")
            .With(Dimension.Actor, "B", "A", "C", "D", "E", "F", "H", "G", "New1", "New2", "New3", "New4");
        var leadOnly = Film("Lead only").With(Dimension.Actor, "A");

        var results = Score(source, [leadOnly, reunion], weights, new ScoreRequest { Explain = true });

        Assert.Equal("Folk Revival", results[0].Name);
        Assert.Contains(results[0].Reasons!, r => r.Reason.StartsWith("Shared people: 10,", StringComparison.Ordinal));
        Assert.InRange(Bonus(results[0]), 0.875 * weights.SharedPeople, weights.SharedPeople); // nearly the whole team carries over
        Assert.Equal(0, Bonus(results[1]));          // one person isn't a team
        Assert.True(results[0].Score > 5 * results[1].Score);
    }

    [Fact]
    public void KeyPeopleCarryingOverBeatsTheSupportingCastCarryingOver()
    {
        var weights = PeopleWeights();
        var supporting = Enumerable.Range(1, 10).Select(i => "s" + i).ToArray();
        var source = Film("Source").With(Dimension.Director, "D").With(Dimension.Writer, "W")
            .With(Dimension.Actor, new[] { "L1", "L2" }.Concat(supporting).ToArray());
        var sameKeyPeople = Film("Same director, writer and leads").With(Dimension.Director, "D").With(Dimension.Writer, "W")
            .With(Dimension.Actor, new[] { "L1", "L2" }.Concat(Enumerable.Range(1, 10).Select(i => "t" + i)).ToArray());
        var sameSupporting = Film("Same supporting cast").With(Dimension.Director, "Other D").With(Dimension.Writer, "Other W")
            .With(Dimension.Actor, new[] { "x1", "x2" }.Concat(supporting).ToArray());

        var results = Score(source, [sameSupporting, sameKeyPeople], weights, new ScoreRequest { Explain = true });

        // Four people outweigh ten, because of who they are.
        Assert.True(Bonus(results.Single(r => r.Name == "Same director, writer and leads"))
            > Bonus(results.Single(r => r.Name == "Same supporting cast")));
        Assert.Equal("Same director, writer and leads", results[0].Name);
    }

    [Fact]
    public void PeopleCountWhateverRoleTheyHaveInEachTitle()
    {
        var weights = PeopleWeights();
        var source = Film("Source").With(Dimension.Director, "X").With(Dimension.Writer, "Y").With(Dimension.Actor, "Z");
        var swapped = Film("Swapped").With(Dimension.Writer, "X").With(Dimension.Director, "Y").With(Dimension.Actor, "Z");

        var result = Assert.Single(Score(source, [swapped], weights, new ScoreRequest { Explain = true }));

        // Each person counts at their smaller role: X 20 (wrote it), Y 20, Z 15, out of 65.
        Assert.Equal(40 * Math.Pow(55.0 / 65, 2), Bonus(result), 6);
        Assert.Equal(15 + Bonus(result), result.Score, 6); // only the actor matches role for role
    }

    [Fact]
    public void FewerThanThreeSharedPeopleEarnNoBonus()
    {
        var source = Film("Source").With(Dimension.Director, "A").With(Dimension.Writer, "B");
        var other = Film("Other").With(Dimension.Director, "A").With(Dimension.Writer, "B");

        Assert.Equal(50, Assert.Single(Score(source, [other], PeopleWeights())).Score, 6);
    }

    [Fact]
    public void AWholeTeamInsideABiggerProductionGetsTheFullBonus()
    {
        var source = Film("Small").With(Dimension.Director, "D").With(Dimension.Actor, "A", "B", "C");
        var bigger = Film("Bigger").With(Dimension.Director, "D")
            .With(Dimension.Actor, new[] { "A", "B", "C" }.Concat(Enumerable.Range(0, 30).Select(i => "x" + i)).ToArray());

        var result = Assert.Single(Score(source, [bigger], PeopleWeights(), new ScoreRequest { Explain = true }));

        Assert.Equal(40, Bonus(result), 6);
    }

    [Fact]
    public void RolesWeightedZeroDontCountTowardsTheBonus()
    {
        var source = Film("Source").With(Dimension.Producer, "P1", "P2", "P3");
        var other = Film("Other").With(Dimension.Producer, "P1", "P2", "P3");

        Assert.Empty(Score(source, [other], PeopleWeights())); // producers weighted 0 here
    }

    [Fact]
    public void OtherCrewCountsALittle()
    {
        var weights = SimilarityWeights.FromConfiguration(new PluginConfiguration());
        var source = Film("Source").With(Dimension.OtherCrew, "Editor E");
        var other = Film("Other").With(Dimension.OtherCrew, "Editor E");

        Assert.Equal(weights.For(Dimension.OtherCrew), Assert.Single(Score(source, [other], weights)).Score, 6);
    }

    [Fact]
    public void SharedPeopleBonusIsTheSameInBothDirections()
    {
        var weights = PeopleWeights();
        var first = Film("First").With(Dimension.Director, "D").With(Dimension.Actor, "A", "B", "C", "D2", "x1");
        var second = Film("Second").With(Dimension.Writer, "D").With(Dimension.Actor, "y1", "C", "A", "D2", "B", "y2", "y3");
        var index = FeatureIndex.Build([first, second]);

        var forward = Assert.Single(index.Score(first, new ScoreRequest(), weights)).Score;
        var backward = Assert.Single(index.Score(second, new ScoreRequest(), weights)).Score;

        Assert.Equal(forward, backward, 9);
    }

    [Fact]
    public void HalfPointOfZeroCountsEveryoneFully()
    {
        Assert.Equal(1, FeatureIndex.Billing(0, 0), 6);
        Assert.Equal(1, FeatureIndex.Billing(40, 0), 6);
    }

    [Fact]
    public void YearPointsShrinkWithTheGap()
    {
        var source = Film("Source").With(Dimension.Genre, "G");
        source.Year = 2000;
        var same = Film("Same year").With(Dimension.Genre, "G");
        same.Year = 2000;
        var five = Film("Five apart").With(Dimension.Genre, "G");
        five.Year = 2005;
        var fifteen = Film("Fifteen apart").With(Dimension.Genre, "G");
        fifteen.Year = 1985;

        var weights = Weights((Dimension.Genre, 1));
        weights.Year = 10;
        weights.YearRange = 10;
        var results = Score(source, [fifteen, five, same], weights);

        Assert.Equal(new[] { "Same year", "Five apart", "Fifteen apart" }, results.Select(r => r.Name));
        Assert.Equal(11, results[0].Score, 6);
        Assert.Equal(6, results[1].Score, 6);
        Assert.Equal(1, results[2].Score, 6);
    }

    [Fact]
    public void RatingPointsShrinkWithTheGapAndNeedBothRatings()
    {
        var source = Film("Source").With(Dimension.Genre, "G");
        source.Rating = 13;
        var same = Film("PG-13").With(Dimension.Genre, "G");
        same.Rating = 13;
        var r = Film("R").With(Dimension.Genre, "G");
        r.Rating = 17;
        var unrated = Film("Unrated").With(Dimension.Genre, "G");

        var weights = Weights((Dimension.Genre, 1));
        weights.Rating = 8;
        var results = Score(source, [unrated, r, same], weights);

        Assert.Equal(9, results.Single(x => x.Name == "PG-13").Score, 6);
        Assert.Equal(5.8, results.Single(x => x.Name == "R").Score, 6);     // 8 × (1 - 4/10)
        Assert.Equal(1, results.Single(x => x.Name == "Unrated").Score, 6);
    }

    [Fact]
    public void ThePreviewCallsItParentalRating()
    {
        var source = Film("Source").With(Dimension.Genre, "G");
        source.Rating = 13;
        var same = Film("Same").With(Dimension.Genre, "G");
        same.Rating = 13;
        var close = Film("Close").With(Dimension.Genre, "G");
        close.Rating = 17;

        var weights = Weights((Dimension.Genre, 1));
        weights.Rating = 8;
        var results = Score(source, [same, close], weights, new ScoreRequest { Explain = true });

        Assert.Contains(results.Single(r => r.Name == "Same").Reasons!, r => r.Reason == "Parental rating: same");
        Assert.Contains(results.Single(r => r.Name == "Close").Reasons!, r => r.Reason == "Parental rating: 4 years apart");
    }

    [Fact]
    public void RatingPointsReachZeroAtTheChosenGap()
    {
        var source = Film("For 7+").With(Dimension.Genre, "G");
        source.Rating = 7;
        var eight = Film("For 8+").With(Dimension.Genre, "G");
        eight.Rating = 8;
        var adult = Film("For 18+").With(Dimension.Genre, "G");
        adult.Rating = 18;

        var weights = Weights((Dimension.Genre, 1));
        weights.Rating = 10;
        weights.RatingRange = 10;
        var results = Score(source, [adult, eight], weights);

        Assert.Equal(10, results.Single(x => x.Name == "For 8+").Score, 6);  // 1 + 10 × 0.9
        Assert.Equal(1, results.Single(x => x.Name == "For 18+").Score, 6);  // 11 apart: nothing

        weights.RatingRange = 22;
        Assert.Equal(6, Score(source, [adult], weights).Single().Score, 6);  // 1 + 10 × (1 - 11/22)
    }

    [Fact]
    public void RatingsBelowTheFloorAreRaisedToIt()
    {
        var source = Film("Rated G").With(Dimension.Genre, "G");
        source.Rating = 0;
        var sevenPlus = Film("For 7+").With(Dimension.Genre, "G");
        sevenPlus.Rating = 7;
        var alsoG = Film("Also G").With(Dimension.Genre, "G");
        alsoG.Rating = 0;

        var weights = Weights((Dimension.Genre, 1));
        weights.Rating = 3;
        weights.RatingRange = 3;
        Assert.Equal(1, Score(source, [sevenPlus], weights).Single().Score, 6);  // 7 apart: nothing

        weights.RatingFloor = 6;
        var results = Score(source, [sevenPlus, alsoG], weights, new ScoreRequest { Limit = 50, Explain = true });
        Assert.Equal(3, results.Single(x => x.Name == "For 7+").Score, 6);  // 1 + 3 × (1 - 1/3)
        Assert.Equal(4, results.Single(x => x.Name == "Also G").Score, 6);  // both raised to 6: same
        Assert.Contains(results.Single(x => x.Name == "For 7+").Reasons!, r => r.Reason == "Parental rating: 1 year apart");
    }

    [Fact]
    public void YearAndRatingAloneDontMakeATitleSimilar()
    {
        var source = Film("Source").With(Dimension.Genre, "G");
        source.Year = 1999;
        source.Rating = 17;
        var lookalike = Film("Same year and rating");
        lookalike.Year = 1999;
        lookalike.Rating = 17;

        var weights = Weights((Dimension.Genre, 1));
        weights.Year = 10;
        weights.Rating = 10;

        Assert.Empty(Score(source, [lookalike], weights));
    }

    [Fact]
    public void SameCollectionScores()
    {
        var source = Film("The Family Business").With(Dimension.Collection, "500");
        var sequel = Film("The Family Business Part II").With(Dimension.Collection, "500");
        var other = Film("Other").With(Dimension.Collection, "999");

        var results = Score(source, [sequel, other], Weights((Dimension.Collection, 40)));

        Assert.Equal("The Family Business Part II", Assert.Single(results).Name);
    }

    private static ItemFeatures Released(string name, int year, int month = 6, string collection = "500")
        => Film(name).With(Dimension.Collection, collection).With(Dimension.Genre, "Drama")
            .Also(f => f.ReleaseDate = new DateTime(year, month, 1));

    private static SimilarityWeights CollectionLimited(int limit)
        => Weights((Dimension.Collection, 40), (Dimension.Genre, 1)).Also(w => w.CollectionLimit = limit);

    [Fact]
    public void CollectionLimitShowsTheNextTitleByReleaseDate()
    {
        var first = Released("Part I", 1972);
        var source = Released("Part II", 1974);
        var third = Released("Part III", 1990);
        var fourth = Released("Part IV", 2001);
        var unrelated = Film("Unrelated").With(Dimension.Genre, "Drama");

        // Part I would rank first among the collection (it's listed first), but Part III is next.
        var results = Score(source, [first, fourth, third, unrelated], CollectionLimited(1));

        Assert.Equal(new[] { "Part III", "Unrelated" }, results.Select(r => r.Name));
    }

    [Fact]
    public void CollectionLimitPrefersTheNextThenTheFirstThenThePrevious()
    {
        var first = Released("Part I", 1972);
        var second = Released("Part II", 1974);
        var source = Released("Part III", 1990);
        var fourth = Released("Part IV", 2001);
        var fifth = Released("Part V", 2010);
        var library = new[] { fifth, second, fourth, first };

        Assert.Equal(new[] { "Part IV" }, Score(source, library, CollectionLimited(1)).Select(r => r.Name));
        Assert.Equal(new[] { "Part IV", "Part I" }, Score(source, library, CollectionLimited(2)).Select(r => r.Name));
        Assert.Equal(new[] { "Part IV", "Part I", "Part II" }, Score(source, library, CollectionLimited(3)).Select(r => r.Name));
    }

    [Fact]
    public void CollectionLimitShowsTheFirstAfterTheLast()
    {
        var first = Released("Part I", 1972);
        var second = Released("Part II", 1974);
        var source = Released("Part III", 1990);

        Assert.Equal("Part I", Assert.Single(Score(source, [second, first], CollectionLimited(1))).Name);
        Assert.Equal(new[] { "Part I", "Part II" }, Score(source, [second, first], CollectionLimited(3)).Select(r => r.Name));
    }

    [Fact]
    public void CollectionLimitNeverShowsMoreThanThree()
    {
        var config = new PluginConfiguration { UseCollectionLimit = true, CollectionLimit = 10 };
        Assert.Equal(3, SimilarityWeights.FromConfiguration(config).CollectionLimit);
        Assert.Equal(1, SimilarityWeights.FromConfiguration(new PluginConfiguration()).CollectionLimit);
        Assert.Null(SimilarityWeights.FromConfiguration(new PluginConfiguration { UseCollectionLimit = false }).CollectionLimit);
    }

    [Fact]
    public void CollectionLimitTakesTheCollectionsBestPlace()
    {
        var source = Released("Part I", 1972);
        var next = Released("Part II", 1974);
        var later = Released("Part III", 1990).With(Dimension.Director, "Dana Reyes");
        var unrelated = Film("Unrelated").With(Dimension.Director, "Dana Reyes").With(Dimension.Genre, "Drama");
        source.With(Dimension.Director, "Dana Reyes");
        var weights = CollectionLimited(1);
        weights.PerMatch[Dimension.Director] = 30;
        weights.PerMatch[Dimension.Collection] = 5;

        // Part III outscores Unrelated and Part II; its place goes to Part II.
        var results = Score(source, [unrelated, later, next], weights);

        Assert.Equal(new[] { "Part II", "Unrelated" }, results.Select(r => r.Name));
        Assert.True(results[0].Score < results[1].Score);
    }

    [Fact]
    public void CollectionLimitLeavesOtherCollectionsAlone()
    {
        var source = Released("Mystery I", 1980, collection: "500");
        var otherFranchise = Enumerable.Range(1, 10).Select(n => Released($"Saga {n}", 1990 + n, collection: "999")).ToList();

        var results = Score(source, otherFranchise, CollectionLimited(1));

        Assert.Equal(10, results.Count);
    }

    [Fact]
    public void CollectionLimitDoesNothingWhenTheSourceIsInNoCollection()
    {
        var source = Film("Standalone").With(Dimension.Genre, "Drama").Also(f => f.ReleaseDate = new DateTime(1980, 1, 1));
        var franchise = Enumerable.Range(1, 10).Select(n => Released($"Saga {n}", 1990 + n, collection: "999")).ToList();

        var results = Score(source, franchise, CollectionLimited(1));

        Assert.Equal(10, results.Count);
    }

    private static SimilarityWeights OtherCollectionsLimited(int limit)
        => Weights((Dimension.Collection, 40), (Dimension.Genre, 1), (Dimension.Director, 30)).Also(w => w.OtherCollectionLimit = limit);

    [Fact]
    public void OtherCollectionLimitKeepsTheBestOfEachFranchise()
    {
        var source = Film("Heist").With(Dimension.Genre, "Drama");
        var best = Released("Saga 2", 1992, collection: "999").With(Dimension.Director, "Dana Reyes");
        source.With(Dimension.Director, "Dana Reyes");
        var saga = Enumerable.Range(3, 8).Select(n => Released($"Saga {n}", 1990 + n, collection: "999")).ToList();
        var otherSaga = Released("Other Saga 1", 2000, collection: "777");
        var standalone = Film("Standalone").With(Dimension.Genre, "Drama");

        var results = Score(source, [.. saga, best, otherSaga, standalone], OtherCollectionsLimited(1));

        // One title from each franchise: the best-scoring Saga film, and the only Other Saga film.
        Assert.Equal("Saga 2", results[0].Name);
        Assert.Equal(new[] { "Other Saga 1", "Standalone" }, results.Skip(1).Select(r => r.Name).Order());
    }

    [Fact]
    public void OtherCollectionLimitLeavesTheSourcesOwnCollectionToTheOtherLimit()
    {
        var source = Released("Part I", 1972);
        var mates = new[] { Released("Part II", 1974), Released("Part III", 1990) };

        Assert.Equal(2, Score(source, mates, OtherCollectionsLimited(1)).Count);
    }

    [Fact]
    public void OtherCollectionLimitLeavesSetMembersAlone()
    {
        var source = Film("Heist").With(Dimension.Genre, "Drama");
        var first = Released("Saga 1", 1991, collection: "999");
        var inSet = Released("Saga 2", 1992, collection: "999").Also(f => f.ExternalIds = ["imdb:tt0000002"]);
        var weights = OtherCollectionsLimited(1);
        weights.SetBonus = 100;

        var results = Score(source, [first, inSet], weights, new ScoreRequest { SetMembers = [("imdb:tt0000002", "Pair")] });

        Assert.Equal(new[] { "Saga 2", "Saga 1" }, results.Select(r => r.Name));
    }

    [Fact]
    public void OtherCollectionLimitIsOnByDefault()
    {
        Assert.Equal(1, SimilarityWeights.FromConfiguration(new PluginConfiguration()).OtherCollectionLimit);
        Assert.Null(SimilarityWeights.FromConfiguration(new PluginConfiguration { UseOtherCollectionLimit = false }).OtherCollectionLimit);
    }

    [Fact]
    public void CollectionLimitOfZeroHidesTheCollection()
    {
        var source = Released("Part I", 1972);
        var next = Released("Part II", 1974);
        var unrelated = Film("Unrelated").With(Dimension.Genre, "Drama");

        var results = Score(source, [next, unrelated], CollectionLimited(0));

        Assert.Equal("Unrelated", Assert.Single(results).Name);
    }

    [Fact]
    public void CollectionLimitFallsBackToTheYear()
    {
        var source = Film("Part II").With(Dimension.Collection, "500").Also(f => f.Year = 1974);
        var first = Film("Part I").With(Dimension.Collection, "500").Also(f => f.Year = 1972);
        var third = Film("Part III").With(Dimension.Collection, "500").Also(f => f.Year = 1990);
        var undated = Film("Part ?").With(Dimension.Collection, "500");

        // Part I is both the first and the previous, so it shows once; Part ? has no date.
        var results = Score(source, [undated, first, third], CollectionLimited(3));

        Assert.Equal(new[] { "Part III", "Part I" }, results.Select(r => r.Name));
    }

    [Fact]
    public void CollectionLimitLeavesSetMembersAlone()
    {
        var source = Released("Part I", 1972);
        var next = Released("Part II", 1974);
        var inSet = Released("Part III", 1990).Also(f => f.ExternalIds = ["imdb:tt0000003"]);
        var request = new ScoreRequest { SetMembers = [("imdb:tt0000003", "Pair")] };
        var weights = CollectionLimited(1);
        weights.SetBonus = 100;

        var results = Score(source, [inSet, next], weights, request);

        Assert.Equal(new[] { "Part III", "Part II" }, results.Select(r => r.Name));
    }

    [Fact]
    public void CollectionLimitExplainsTheSwap()
    {
        var source = Released("Part I", 1972);
        var next = Released("Part II", 1974);

        var results = Score(source, [next], CollectionLimited(1), new ScoreRequest { Explain = true });

        Assert.Contains(Assert.Single(results).Reasons!, r => r.Kind == ReasonKind.CollectionOrder && r.Reason == "Collection limit: the next in the TMDb collection (released 1974-06-01)");
    }

    [Fact]
    public void WithoutACollectionLimitEveryCollectionTitleShows()
    {
        var source = Released("Part I", 1972);
        var results = Score(source, [Released("Part II", 1974), Released("Part III", 1990)], Weights((Dimension.Collection, 40)));

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public void YourOwnCollectionsCountAndBigOnesCountLess()
    {
        var weights = Weights((Dimension.MyCollection, 25));
        weights.RarityStrength = 0.7;
        var source = Film("Tower Siege").With(Dimension.MyCollection, "Christmas", "Everything");
        var christmas = Film("Snowed In").With(Dimension.MyCollection, "Christmas");
        var everything = Enumerable.Range(0, 40).Select(i => Film("Film " + i).With(Dimension.MyCollection, "Everything")).ToList();

        var results = Score(source, everything.Append(christmas), weights, new ScoreRequest { Explain = true });

        Assert.Equal("Snowed In", results[0].Name);
        Assert.Equal(25, results[0].Score, 6); // only two titles in "Christmas": no discount
        Assert.Equal("Collection: Christmas", Assert.Single(results[0].Reasons!).Reason);
        Assert.True(results[1].Score < 10);    // "Everything" holds nearly every title
    }

    [Fact]
    public void SuggestionsHaveTheirOwnWatchedPenalty()
    {
        var config = new PluginConfiguration { WatchedPenaltyPercent = 20, SuggestionsWatchedPenaltyPercent = 95 };

        Assert.Equal(0.2, SimilarityWeights.FromConfiguration(config).WatchedPenalty, 6);
        Assert.Equal(0.95, SimilarityWeights.FromConfiguration(config, suggestions: true).WatchedPenalty, 6);

        // Each has its own switch.
        config.UseWatchedPenalty = false;
        Assert.Equal(0, SimilarityWeights.FromConfiguration(config).WatchedPenalty);
        Assert.Equal(0.95, SimilarityWeights.FromConfiguration(config, suggestions: true).WatchedPenalty, 6);

        config.UseWatchedPenalty = true;
        config.UseSuggestionsWatchedPenalty = false;
        Assert.Equal(0.2, SimilarityWeights.FromConfiguration(config).WatchedPenalty, 6);
        Assert.Equal(0, SimilarityWeights.FromConfiguration(config, suggestions: true).WatchedPenalty);
    }

    [Fact]
    public void AHighWatchedPenaltySinksWatchedTitlesWithoutDroppingThem()
    {
        var weights = Weights((Dimension.Director, 10), (Dimension.Genre, 1));
        weights.WatchedPenalty = 0.95;
        var source = Film("Source").With(Dimension.Director, "D").With(Dimension.Genre, "Drama");
        var watched = Film("Watched").With(Dimension.Director, "D");
        var unwatched = Film("Unwatched").With(Dimension.Genre, "Drama");
        var watchedSetMember = Film("Set member").Also(f => f.ExternalIds = ["imdb:tt0000002"]);

        var results = Score(source, [watched, unwatched, watchedSetMember], weights, new ScoreRequest
        {
            Played = new HashSet<Guid> { watched.Id, watchedSetMember.Id },
            SetMembers = [("imdb:tt0000002", "Pair")]
        });

        Assert.Equal(new[] { "Set member", "Unwatched", "Watched" }, results.Select(r => r.Name));
    }

    [Fact]
    public void TheWatchedPenaltyAppliesToTheSetBonus()
    {
        var source = Film("Source").With(Dimension.Director, "D").With(Dimension.Genre, "Drama");
        var unwatched = Film("Unwatched").With(Dimension.Genre, "Drama");
        var watchedSetMember = Film("Watched set member").With(Dimension.Director, "D").Also(f => f.ExternalIds = ["imdb:tt0000002"]);
        var unwatchedSetMember = Film("Unwatched set member").Also(f => f.ExternalIds = ["imdb:tt0000003"]);

        IReadOnlyList<ScoredItem> Ranked(double penalty)
        {
            var weights = Weights((Dimension.Director, 10), (Dimension.Genre, 5));
            weights.WatchedPenalty = penalty;
            return Score(source, [unwatched, watchedSetMember, unwatchedSetMember], weights, new ScoreRequest
            {
                Played = new HashSet<Guid> { watchedSetMember.Id },
                SetMembers = [("imdb:tt0000002", "Pair"), ("imdb:tt0000003", "Pair")]
            });
        }

        // 20%: the watched set member keeps 88 of its 110 points and stays near the top.
        var mild = Ranked(0.2);
        Assert.Equal(new[] { "Unwatched set member", "Watched set member", "Unwatched" }, mild.Select(r => r.Name));
        Assert.Equal(88, mild[1].Score, 6);

        // 99%: it keeps 1.1 points, behind the unwatched title's 5, but still shows.
        var harsh = Ranked(0.99);
        Assert.Equal(new[] { "Unwatched set member", "Unwatched", "Watched set member" }, harsh.Select(r => r.Name));
        Assert.Equal(1.1, harsh[2].Score, 6);
    }

    [Fact]
    public void LanguageAndCountryOnlyAddToTitlesThatShareSomethingElse()
    {
        var weights = Weights((Dimension.Director, 10), (Dimension.Language, 3), (Dimension.Country, 2));
        var source = Film("Harbour Lights").With(Dimension.Director, "Min Seo").With(Dimension.Language, "ko").With(Dimension.Country, "South Korea");
        var sameDirector = Film("Night Ferry").With(Dimension.Director, "Min Seo").With(Dimension.Language, "ko").With(Dimension.Country, "South Korea", "Japan");
        var onlyLanguage = Film("Unrelated").With(Dimension.Language, "ko").With(Dimension.Country, "South Korea");

        var results = Score(source, [sameDirector, onlyLanguage], weights, new ScoreRequest { Explain = true });

        var result = Assert.Single(results);
        Assert.Equal("Night Ferry", result.Name);
        Assert.Equal(15, result.Score, 6);
        Assert.Contains(result.Reasons!, r => r.Reason == "Language: Korean" && r.Kind == ReasonKind.Language);
        Assert.Contains(result.Reasons!, r => r.Reason == "Country: South Korea" && r.Kind == ReasonKind.Country);
    }

    [Fact]
    public void LanguageAndCountryCountForLessWhenCommon()
    {
        var weights = Weights((Dimension.Genre, 1), (Dimension.Language, 10));
        weights.RarityStrength = 1;
        var source = Film("Source").With(Dimension.Genre, "Thriller").With(Dimension.Language, "ko");
        var korean = Film("Korean").With(Dimension.Genre, "Thriller").With(Dimension.Language, "ko");
        var english = Enumerable.Range(0, 40).Select(i => Film("English " + i).With(Dimension.Language, "en")).ToList();
        var englishSource = Film("English source").With(Dimension.Genre, "Thriller").With(Dimension.Language, "en");
        var englishThriller = Film("English thriller").With(Dimension.Genre, "Thriller").With(Dimension.Language, "en");

        var index = FeatureIndex.Build(english.Concat([source, korean, englishSource, englishThriller]));
        var koreanScore = index.Score(source, new ScoreRequest(), weights).Single(r => r.Name == "Korean").Score;
        var englishScore = index.Score(englishSource, new ScoreRequest(), weights).Single(r => r.Name == "English thriller").Score;

        Assert.True(koreanScore > englishScore + 3, $"{koreanScore} vs {englishScore}");
    }

    private static SimilarityWeights MismatchWeights(double rarity = 0)
    {
        var w = Weights((Dimension.Director, 30), (Dimension.Genre, 10));
        w.GenreMismatch = 0.5;
        w.RarityStrength = rarity;
        return w;
    }

    [Fact]
    public void PenaltiesOnTheWholeSumComeLastInAlphabeticalOrder()
    {
        var source = Film("Comedy").With(Dimension.Director, "D").With(Dimension.Genre, "Comedy");
        var horror = Film("Horror").With(Dimension.Director, "D").With(Dimension.Genre, "Horror");
        var weights = MismatchWeights();
        weights.WatchedPenalty = 0.5;

        var result = Assert.Single(Score(source, [horror], weights, new ScoreRequest { Explain = true, Played = new HashSet<Guid> { horror.Id } }));

        Assert.Equal(
            new[] { ReasonKind.Director, ReasonKind.Watched, ReasonKind.GenreMismatch },
            result.Reasons!.Select(r => r.Kind));
    }

    [Fact]
    public void CompletelyDifferentGenresHalveTheScore()
    {
        var source = Film("Comedy").With(Dimension.Director, "D").With(Dimension.Genre, "Comedy");
        var horror = Film("Horror").With(Dimension.Director, "D").With(Dimension.Genre, "Horror");

        var result = Assert.Single(Score(source, [horror], MismatchWeights(), new ScoreRequest { Explain = true }));

        Assert.Equal(15, result.Score, 6);
        Assert.Contains(result.Reasons!, r => r.Reason == "Different genres: Comedy vs Horror (-50%)" && r.Points == -15);
    }

    [Fact]
    public void PartlyDifferentGenresCostProportionally()
    {
        var source = Film("Animated film").With(Dimension.Genre, "Animation", "Family", "Comedy");
        var horrorComedy = Film("Horror comedy").With(Dimension.Genre, "Horror", "Comedy");

        var result = Assert.Single(Score(source, [horrorComedy], MismatchWeights(), new ScoreRequest { Explain = true }));

        Assert.Equal(10 * (1 - (0.5 * 3 / 4)), result.Score, 6); // 3 of the 4 genres differ
        Assert.Contains(result.Reasons!, r => r.Reason.StartsWith("Different genres: Animation, Family vs Horror (", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingACommonGenreCostsLittle()
    {
        var source = Film("Heist drama").With(Dimension.Director, "D").With(Dimension.Genre, "Drama", "Heist");
        var heistOnly = Film("Heist").With(Dimension.Director, "D").With(Dimension.Genre, "Heist");
        var family = Film("Family").With(Dimension.Director, "D").With(Dimension.Genre, "Family");
        var reference = Film("Same genres").With(Dimension.Director, "D").With(Dimension.Genre, "Drama", "Heist");
        var filler = Enumerable.Range(0, 20).Select(i => Film("Drama " + i).With(Dimension.Genre, "Drama"));

        var weights = Weights((Dimension.Director, 30));
        weights.GenreMismatch = 0.5;
        weights.RarityStrength = 1;
        var results = Score(source, filler.Append(heistOnly).Append(family).Append(reference), weights);
        var unpenalised = results.Single(r => r.Name == "Same genres").Score;

        Assert.True(results.Single(r => r.Name == "Heist").Score > 0.95 * unpenalised); // only "Drama" differs, and nearly everything is Drama
        Assert.Equal(0.5 * unpenalised, results.Single(r => r.Name == "Family").Score, 6); // nothing in common: the full 50%
    }

    [Fact]
    public void SameOrMissingGenresCostNothing()
    {
        var source = Film("Source").With(Dimension.Director, "D").With(Dimension.Genre, "Comedy", "Romance");
        var same = Film("Same").With(Dimension.Director, "D").With(Dimension.Genre, "romance", "Comedy");
        var noGenres = Film("No genres").With(Dimension.Director, "D");

        var results = Score(source, [same, noGenres], MismatchWeights());

        Assert.Equal(30 + 20, results.Single(r => r.Name == "Same").Score, 6);
        Assert.Equal(30, results.Single(r => r.Name == "No genres").Score, 6);
    }

    [Fact]
    public void ComparingTwoTitlesScoresJustThatPairEvenBelowTheMinimum()
    {
        var source = Film("Ember").With(Dimension.Director, "Victor Hale").With(Dimension.Genre, "Crime");
        var best = Film("Night Fare").With(Dimension.Director, "Victor Hale");
        var weak = Film("Some crime film").With(Dimension.Genre, "Crime");

        var weights = Weights((Dimension.Director, 30), (Dimension.Genre, 8));
        weights.MinimumScore = 0; // the comparison drops the minimum, as the preview does
        var results = Score(source, [best, weak], weights, new ScoreRequest { Limit = 1, Explain = true, IsAllowed = id => id == weak.Id });

        var only = Assert.Single(results);
        Assert.Equal("Some crime film", only.Name);
        Assert.Equal(8, only.Score, 6);
        Assert.Equal("Genre: Crime", Assert.Single(only.Reasons!).Reason);
    }

    [Fact]
    public void ExplanationsAreSortedAlphabeticallyWithPenaltiesLast()
    {
        var source = Film("Ember").With(Dimension.Genre, "Crime").With(Dimension.Actor, "Leo Marsh", "Sam Okafor").With(Dimension.Director, "Victor Hale");
        source.Year = 1995;
        var other = Film("Night Fare").With(Dimension.Genre, "Crime").With(Dimension.Actor, "Sam Okafor", "Leo Marsh").With(Dimension.Director, "Victor Hale");
        other.Year = 2004;

        var weights = Weights((Dimension.Director, 30), (Dimension.Actor, 15), (Dimension.Genre, 8));
        weights.Year = 10;
        weights.WatchedPenalty = 0.5;
        var result = Assert.Single(Score(source, [other], weights, new ScoreRequest { Explain = true, Played = new HashSet<Guid> { other.Id } }));

        Assert.Equal(
            new[] { ReasonKind.Actor, ReasonKind.Actor, ReasonKind.Director, ReasonKind.Genre, ReasonKind.Year, ReasonKind.Watched },
            result.Reasons!.Select(r => r.Kind));
        Assert.StartsWith("Actor: Leo Marsh", result.Reasons![0].Reason, StringComparison.Ordinal);
        Assert.StartsWith("Actor: Sam Okafor", result.Reasons![1].Reason, StringComparison.Ordinal);
        Assert.Equal("Year released: 2004 (9 years apart)", result.Reasons![4].Reason);
        Assert.Equal("Already watched", result.Reasons![5].Reason); // penalties on the whole sum come last
    }

    [Fact]
    public void OneYearApartIsSingular()
    {
        var source = Film("A").With(Dimension.Genre, "G");
        source.Year = 2000;
        var other = Film("B").With(Dimension.Genre, "G");
        other.Year = 2001;
        var weights = Weights((Dimension.Genre, 1));
        weights.Year = 10;

        var result = Assert.Single(Score(source, [other], weights, new ScoreRequest { Explain = true }));

        Assert.Contains(result.Reasons!, r => r.Reason == "Year released: 2001 (1 year apart)");
    }

    [Fact]
    public void IgnoredTagsDontCountAsSharedTags()
    {
        var source = Film("Steel Suit").With(Dimension.Tag, "duringcreditsstinger", "superhero");
        var stingerOnly = Film("A comedy").With(Dimension.Tag, "DuringCreditsStinger");
        var superhero = Film("Orrin").With(Dimension.Tag, "superhero", "duringcreditsstinger");

        var defaults = SimilarityWeights.FromConfiguration(new PluginConfiguration());
        defaults.RarityStrength = 0;
        var results = Score(source, [stingerOnly, superhero], defaults, new ScoreRequest { Explain = true });

        var only = Assert.Single(results);
        Assert.Equal("Orrin", only.Name);
        Assert.Equal("Tag: superhero", Assert.Single(only.Reasons!).Reason);

        var nothingIgnored = SimilarityWeights.FromConfiguration(new PluginConfiguration { IgnoredTags = string.Empty });
        nothingIgnored.RarityStrength = 0;
        Assert.Equal(2, Score(source, [stingerOnly, superhero], nothingIgnored).Count);

        var custom = SimilarityWeights.FromConfiguration(new PluginConfiguration { IgnoredTags = "Superhero" });
        custom.RarityStrength = 0;
        Assert.Equal(new[] { "A comedy", "Orrin" }, Score(source, [stingerOnly, superhero], custom).Select(r => r.Name).OrderBy(n => n));
    }

    [Fact]
    public void MatchingIgnoresCaseAndSpacing()
    {
        var source = Film("Source").With(Dimension.Director, "Dana Reyes");
        var candidate = Film("Candidate").With(Dimension.Director, "  dana reyes ");

        Assert.Single(Score(source, [candidate], Weights((Dimension.Director, 30))));
    }

    [Fact]
    public void VersionsCollapseAndTheSourcesOtherVersionsNeverShow()
    {
        var source = Film("Ember").With(Dimension.Genre, "Crime");
        var sourceAlt = new ItemFeatures(Guid.NewGuid(), "Ember (4K)") { PresentationKey = "ember", IsAlternateVersion = true }
            .With(Dimension.Genre, "Crime");
        var courierAlt = new ItemFeatures(Guid.NewGuid(), "Courier (4K)") { PresentationKey = "courier", IsAlternateVersion = true }
            .With(Dimension.Genre, "Crime");
        var courier = new ItemFeatures(Guid.NewGuid(), "Courier") { PresentationKey = "courier" }.With(Dimension.Genre, "Crime");

        var results = Score(source, [sourceAlt, courierAlt, courier], Weights((Dimension.Genre, 10)));

        var only = Assert.Single(results);
        Assert.Equal(courier.Id, only.Id);
    }

    private static ItemFeatures Copy(string name, params string[] externalIds)
        => Film(name).With(Dimension.Genre, "Drama").With(Dimension.Director, "D").Also(f => f.ExternalIds = externalIds);

    [Fact]
    public void ADuplicateOfTheSourceNeverShows()
    {
        var source = Copy("Quiet Hotel", "Imdb:tt1234567");
        var duplicate = Copy("Quiet Hotel (other library)", "imdb:TT1234567", "tmdb:12345");
        var other = Copy("Slow Afternoon", "imdb:tt7654321");

        var results = Score(source, [duplicate, other], Weights((Dimension.Director, 30)));

        Assert.Equal("Slow Afternoon", Assert.Single(results).Name);
    }

    [Fact]
    public void DuplicateResultsShowOnce()
    {
        var source = Copy("Source", "imdb:tt1");
        var first = Copy("Film Y", "imdb:tt2");
        var second = Copy("Film Y copy", "tmdb:99", "imdb:tt2");
        var linkedByTmdbOnly = Copy("Film Y third copy", "tmdb:99");

        var results = Score(source, [first, second, linkedByTmdbOnly], Weights((Dimension.Director, 30)));

        Assert.Equal("Film Y", Assert.Single(results).Name);
    }

    [Fact]
    public void ChainedCopiesCollapseEvenWhenTheLinkRanksLast()
    {
        var source = Copy("Source", "imdb:tt1");
        var a = Copy("Film Y", "imdb:tt2");
        var c = Copy("Film Y (TMDb only)", "tmdb:99");
        var link = Film("Film Y (both ids, sparse metadata)").With(Dimension.Genre, "Drama").Also(f => f.ExternalIds = ["imdb:tt2", "tmdb:99"]);

        var results = Score(source, [link, c, a], Weights((Dimension.Director, 30), (Dimension.Genre, 8)));

        Assert.Single(results);
    }

    [Fact]
    public void AnInaccessibleCopyDoesntHideAnAccessibleOne()
    {
        var source = Copy("Source", "imdb:tt1");
        var hidden = Copy("Film Y (4K library)", "imdb:tt2");
        var visible = Copy("Film Y", "imdb:tt2");

        var results = Score(source, [hidden, visible], Weights((Dimension.Director, 30)), new ScoreRequest { IsAllowed = id => id != hidden.Id });

        Assert.Equal(visible.Id, Assert.Single(results).Id);
    }

    [Fact]
    public void WatchingOneCopyCountsAsWatchingTheTitle()
    {
        var source = Copy("Source", "imdb:tt1");
        var watchedCopy = Copy("Film Y (watched here)", "imdb:tt2");
        var otherCopy = Copy("Film Y", "imdb:tt2");

        var weights = Weights((Dimension.Director, 30));
        weights.WatchedPenalty = 0.5;
        var result = Assert.Single(Score(source, [watchedCopy, otherCopy], weights, new ScoreRequest
        {
            IsAllowed = id => id == otherCopy.Id,
            Played = new HashSet<Guid> { watchedCopy.Id }
        }));

        Assert.True(result.Watched);
        Assert.Equal(15, result.Score, 6);
    }

    [Fact]
    public void ATitleAnotherProviderShowedIsExcludedInEveryCopy()
    {
        var source = Copy("Source", "imdb:tt1");
        var shownCopy = Copy("Film Y", "imdb:tt2");
        var otherCopy = Copy("Film Y copy", "imdb:tt2");

        Assert.Empty(Score(source, [shownCopy, otherCopy], Weights((Dimension.Director, 30)), new ScoreRequest
        {
            Exclude = new HashSet<Guid> { shownCopy.Id }
        }));
    }

    [Fact]
    public void SourceNotInIndexStillScores()
    {
        var index = FeatureIndex.Build([Film("Indexed").With(Dimension.Tag, "heist")]);
        var newlyAdded = Film("Just added").With(Dimension.Tag, "Heist");

        var results = index.Score(newlyAdded, new ScoreRequest(), Weights((Dimension.Tag, 6)));

        Assert.Equal("Indexed", Assert.Single(results).Name);
    }

    [Fact]
    public void ExcludedAndInaccessibleTitlesAreDropped()
    {
        var source = Film("Source").With(Dimension.Genre, "G");
        var shownAlready = Film("Shown already").With(Dimension.Genre, "G");
        var hidden = Film("Hidden library").With(Dimension.Genre, "G");
        var visible = Film("Visible").With(Dimension.Genre, "G");

        var results = Score(source, [shownAlready, hidden, visible], Weights((Dimension.Genre, 1)), new ScoreRequest
        {
            Exclude = new HashSet<Guid> { shownAlready.Id },
            IsAllowed = id => id != hidden.Id
        });

        Assert.Equal("Visible", Assert.Single(results).Name);
    }

    [Fact]
    public void MinimumScoreAndLimitApply()
    {
        var source = Film("Source").With(Dimension.Genre, "A", "B", "C");
        var three = Film("Three").With(Dimension.Genre, "A", "B", "C");
        var two = Film("Two").With(Dimension.Genre, "A", "B");
        var one = Film("One").With(Dimension.Genre, "A");

        var weights = Weights((Dimension.Genre, 10));
        weights.MinimumScore = 15;
        Assert.Equal(new[] { "Three", "Two" }, Score(source, [one, two, three], weights).Select(r => r.Name));

        weights.MinimumScore = 0;
        Assert.Equal(new[] { "Three" }, Score(source, [one, two, three], weights, new ScoreRequest { Limit = 1 }).Select(r => r.Name));
    }

    [Fact]
    public void ExplanationAddsUpToTheScore()
    {
        var source = Film("Source").With(Dimension.Director, "D").With(Dimension.Actor, "A", "B");
        source.Year = 2010;
        var candidate = Film("Candidate").With(Dimension.Director, "D").With(Dimension.Actor, "B", "A");
        candidate.Year = 2012;

        var weights = Weights((Dimension.Director, 30), (Dimension.Actor, 15));
        weights.ActorHalfPointBilling = 15;
        weights.Year = 10;
        weights.WatchedPenalty = 0.5;

        var result = Assert.Single(Score(source, [candidate], weights, new ScoreRequest
        {
            Explain = true,
            Played = new HashSet<Guid> { candidate.Id }
        }));

        Assert.NotNull(result.Reasons);
        Assert.Equal(result.Score, result.Reasons!.Sum(r => r.Points), 6);
        Assert.Contains(result.Reasons!, r => r.Reason == "Director: D");
        Assert.Contains(result.Reasons!, r => r.Reason.StartsWith("Actor: A (billed #1 here, #2 there)", StringComparison.Ordinal));
        Assert.Contains(result.Reasons!, r => r.Reason == "Already watched" && r.Points < 0);
    }

    [Fact]
    public void ConfigurationIsClamped()
    {
        var w = SimilarityWeights.FromConfiguration(new PluginConfiguration
        {
            GenreWeight = -5,
            DirectorWeight = double.NaN,
            RarityStrengthPercent = 250,
            WatchedPenaltyPercent = -10,
            YearRange = 0,
            ActorHalfPointBilling = 1
        });

        Assert.Equal(0, w.For(Dimension.Genre));
        Assert.Equal(0, w.For(Dimension.Director));
        Assert.Equal(1, w.RarityStrength);
        Assert.Equal(0, w.WatchedPenalty);
        Assert.Equal(1, w.YearRange);
        Assert.Equal(2, w.ActorHalfPointBilling); // 1 would leave no room for top billing to count more
    }

    [Fact]
    public void DefaultsMatchTheDocumentedValues()
    {
        var w = SimilarityWeights.FromConfiguration(new PluginConfiguration());

        Assert.Equal(1, w.For(Dimension.Director));
        Assert.Equal(1, w.For(Dimension.Actor));
        Assert.Equal(20, w.For(Dimension.Tag));
        Assert.Equal((RarityCurve.Auto, 1.0), w.Curves[Dimension.Tag]);
        Assert.Equal((RarityCurve.Auto, 1.0), w.Curves[Dimension.MyCollection]);
        Assert.Equal((RarityCurve.Log, 0.9), w.Curves[Dimension.Genre]);
        Assert.Equal(5, w.ActorHalfPointBilling);
        Assert.Equal(10, w.SharedPeople);
        Assert.Equal(10, w.Characters);
        Assert.Equal(1, w.For(Dimension.OtherCrew));
        Assert.Equal(40, w.Plot);
        Assert.Equal(40, w.SimilarTags);
        Assert.Equal(30, w.YearRange);
        Assert.Equal(3, w.RatingRange);
        Assert.Equal(6, w.RatingFloor);
        Assert.Equal(0.9, w.RarityStrength, 6);
        Assert.Equal(0.4, w.GenreMismatch, 6);
        Assert.Equal(0.2, w.WatchedPenalty, 6);
        Assert.Equal(0.95, SimilarityWeights.FromConfiguration(new PluginConfiguration(), suggestions: true).WatchedPenalty, 6);
    }
}
