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
    public void ExplainingSomeTitlesChangesNothingElse()
    {
        var source = Film("Source").With(Dimension.Director, "D").With(Dimension.Genre, "Drama", "Crime").With(Dimension.Collection, "1").Also(f => f.Year = 2000);
        var sequel = Film("Sequel").With(Dimension.Director, "D").With(Dimension.Collection, "1").Also(f => f.Year = 2002);
        var drama = Film("Drama").With(Dimension.Genre, "Drama", "Crime").Also(f => f.Year = 2001);
        var other = Film("Other").With(Dimension.Director, "D").With(Dimension.Genre, "Drama");
        var weights = Weights((Dimension.Director, 30), (Dimension.Genre, 8), (Dimension.Collection, 40)).Also(w => w.CollectionLimit = 1);
        IReadOnlyList<ScoredItem> Run(IReadOnlySet<Guid>? only) => Score(source, [sequel, drama, other], weights, new ScoreRequest { Explain = true, ExplainOnly = only });

        var all = Run(null);
        var some = Run(new HashSet<Guid> { sequel.Id, drama.Id });

        Assert.Equal(all.Select(r => (r.Id, r.Score)), some.Select(r => (r.Id, r.Score)));
        foreach (var id in new[] { sequel.Id, drama.Id })
        {
            Assert.Equal(all.Single(r => r.Id == id).Reasons, some.Single(r => r.Id == id).Reasons);
        }

        Assert.Contains(some.Single(r => r.Id == sequel.Id).Reasons!, r => r.Kind == ReasonKind.CollectionOrder);
        Assert.Null(some.Single(r => r.Id == other.Id).Reasons);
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
        var both = Film("Both").With(Dimension.Genre, "Heist", "Drama");
        var results = Score(source, filler.Append(dramaMatch).Append(heistMatch).Append(both), Weights((Dimension.Genre, 10)));

        Assert.Equal(new[] { "Both", "Heist match" }, results.Take(2).Select(r => r.Name));
        Assert.Equal(10, results[0].Score, 6); // the same genres: full points
        Assert.True(results[1].Score > 9);    // "Heist" carries almost all the weight
        Assert.True(results.Single(r => r.Name == "Drama match").Score < 0.4 * results[1].Score);
    }

    [Fact]
    public void ExactListsEarnFullPointsEvenWhenCommon()
    {
        // Every title is a drama: the genre is as common as it gets, and the lists still match.
        var source = Film("Source").With(Dimension.Genre, "Drama");
        var library = Enumerable.Range(0, 20).Select(i => Film("Film " + i).With(Dimension.Genre, "Drama")).ToList();

        Assert.All(Score(source, library, Weights((Dimension.Genre, 6))), r => Assert.Equal(6, r.Score, 6));
    }

    [Fact]
    public void PartialMatchesEarnTheRootOfTheWeightedCosine()
    {
        // 40 titles. "rare" is in 2 (source and match), "common" in 31, "shared" in 3 (match and two others).
        var source = Film("Source").With(Dimension.Tag, "rare", "common");
        var match = Film("Match").With(Dimension.Tag, "rare", "shared");
        var filler = Enumerable.Range(0, 30).Select(i => Film("Filler " + i).With(Dimension.Tag, "common", "filler " + i));
        var others = Enumerable.Range(0, 8).Select(i => Film("Other " + i).With(Dimension.Tag, i < 2 ? "shared" : "other " + i));
        var results = Score(source, filler.Concat(others).Append(match), Weights((Dimension.Tag, 10)), new ScoreRequest { Explain = true, Limit = 50 });

        // Each value weighs its IDF squared, and the cosine squares the weights again.
        double W(int titles) => Math.Pow(Math.Log(41.0 / titles), 4);
        var expected = 10 * Math.Sqrt(W(2) / Math.Sqrt((W(2) + W(31)) * (W(2) + W(3))));
        var top = results[0];
        Assert.Equal("Match", top.Name);
        Assert.Equal(expected, top.Score, 6);
        Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"Tags: {expected * 10:F0}% alike (shared: rare)"), Assert.Single(top.Reasons!).Reason);

        // Sharing only the common tag earns far less.
        Assert.True(results.Single(r => r.Name == "Filler 0").Score < expected / 3);
    }

    [Fact]
    public void ValuesNoOtherTitleHasDontCountAgainstAMatch()
    {
        var source = Film("Source").With(Dimension.Tag, "heist", "vault", "source only");
        var plain = Film("Plain").With(Dimension.Tag, "heist", "vault");
        var cluttered = Film("Cluttered").With(Dimension.Tag, ["heist", "vault", .. Enumerable.Range(0, 30).Select(i => "only here " + i)]);
        var filler = Enumerable.Range(0, 10).Select(i => Film("Filler " + i).With(Dimension.Tag, "filler"));

        var results = Score(source, filler.Append(plain).Append(cluttered), Weights((Dimension.Tag, 10)));

        // Tags that only one title has can never match, so both count as exact matches.
        Assert.Equal(10, results.Single(r => r.Name == "Plain").Score, 6);
        Assert.Equal(10, results.Single(r => r.Name == "Cluttered").Score, 6);
    }

    [Fact]
    public void ARareSharedValueEarnsFarMoreThanACommonOne()
    {
        // 200 titles, each with one of 14 ordinary tags spread across the library. Source and
        // match also share a tag, which 3 titles have; Common shares one that 100 titles have.
        var ordinary = Enumerable.Range(0, 14).Select(i => "ordinary " + i).ToArray();
        var source = Film("Source").With(Dimension.Tag, ["rare", "everywhere", .. ordinary[..7]]);
        var match = Film("Match").With(Dimension.Tag, ["rare", .. ordinary[7..]]);
        var third = Film("Third").With(Dimension.Tag, "rare");
        var common = Film("Common").With(Dimension.Tag, "everywhere", ordinary[7]);
        var library = Enumerable.Range(0, 196).Select(i => Film("Filler " + i).With(Dimension.Tag, ordinary[i % 14], i < 99 ? "everywhere" : "elsewhere"));

        var results = Score(source, library.Append(match).Append(third).Append(common), Weights((Dimension.Tag, 20)), new ScoreRequest { Limit = 300 });

        var rare = results.Single(r => r.Name == "Match").Score;
        var everywhere = results.Single(r => r.Name == "Common").Score;
        Assert.True(rare > 12 && everywhere < 4, $"rare {rare:F1}, common {everywhere:F1}");
    }

    [Fact]
    public void ExtraValuesDontBuyMoreChancesToMatch()
    {
        var source = Film("Source").With(Dimension.Tag, "heist", "vault", "crew");
        var few = Film("Few tags").With(Dimension.Tag, "heist", "vault", "chase");
        var many = Film("Many tags").With(Dimension.Tag, ["heist", "vault", .. Enumerable.Range(0, 30).Select(i => "extra " + i)]);

        // Each extra tag is on one other title too, so it can match something and so it counts.
        var filler = Enumerable.Range(0, 30).Select(i => Film("Filler " + i).With(Dimension.Tag, "filler", "extra " + i));

        var results = Score(source, filler.Append(few).Append(many), Weights((Dimension.Tag, 10)));

        Assert.True(results.Single(r => r.Name == "Few tags").Score > 1.5 * results.Single(r => r.Name == "Many tags").Score);
    }

    [Fact]
    public void TheBreakdownListsSharedValuesRarestFirst()
    {
        var source = Film("Source").With(Dimension.Tag, "a", "b", "c", "d", "e", "f", "g");
        var match = Film("Match").With(Dimension.Tag, "g", "f", "e", "d", "c", "b", "a");
        var commonness = Enumerable.Range(0, 6).Select(i => Film("Filler " + i).With(Dimension.Tag, [.. "abcdefg"[(i + 1)..].Select(c => c.ToString())]));

        var reason = Assert.Single(Score(source, commonness.Append(match), Weights((Dimension.Tag, 10)), new ScoreRequest { Explain = true })
            .Single(r => r.Name == "Match").Reasons!).Reason;

        // "a" is in 2 titles and "g" in 8, so "a" comes first. Past five, the rest are counted.
        Assert.Equal("Tags: 100% alike (shared: a, b, c, d, e and 2 more)", reason);
    }

    [Fact]
    public void SharedPeopleAlwaysEarnTheirFullWeight()
    {
        var source = Film("Source").With(Dimension.Director, "Prolific").With(Dimension.Actor, "Everywhere");
        var others = Enumerable.Range(0, 30).Select(i => Film("Film " + i).With(Dimension.Director, "Prolific").With(Dimension.Actor, "Everywhere")).ToList();
        var weights = Weights((Dimension.Director, 2), (Dimension.Actor, 3));

        var results = Score(source, others, weights, new ScoreRequest { Explain = true });

        Assert.All(results, r => Assert.Equal(5, r.Score, 6));
        Assert.Contains(results[0].Reasons!, r => r.Reason == "Director: Prolific");
    }

    [Fact]
    public void WeightsFollowDocumentFrequency()
    {
        var index = FeatureIndex.Build(Enumerable.Range(0, 1000).Select(i => Film("F" + i)));

        Assert.Equal(Math.Log(1001 / 2.0), index.Idf(2), 6);
        Assert.Equal(Math.Log(1001 / 1.0), index.Idf(0), 6); // a value no indexed title has
        Assert.True(index.Idf(1000) > 0);                    // every title: tiny, but not zero
        Assert.True(index.Idf(2) > index.Idf(20) && index.Idf(20) > index.Idf(500));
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
        var source = Film("Tower Siege").With(Dimension.MyCollection, "Christmas", "Everything");
        var christmas = Film("Snowed In").With(Dimension.MyCollection, "Christmas");
        var everything = Enumerable.Range(0, 40).Select(i => Film("Film " + i).With(Dimension.MyCollection, "Everything")).ToList();

        var results = Score(source, everything.Append(christmas), weights, new ScoreRequest { Explain = true });

        Assert.Equal("Snowed In", results[0].Name);
        Assert.True(results[0].Score > 24.9); // "Everything" weighs almost nothing next to "Christmas"
        Assert.Equal("Your collections: 100% alike (shared: Christmas)", Assert.Single(results[0].Reasons!).Reason);
        Assert.True(results[1].Score < 5);    // "Everything" holds nearly every title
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
        var sameDirector = Film("Night Ferry").With(Dimension.Director, "Min Seo").With(Dimension.Language, "ko").With(Dimension.Country, "South Korea");
        var onlyLanguage = Film("Unrelated").With(Dimension.Language, "ko").With(Dimension.Country, "South Korea");

        var results = Score(source, [sameDirector, onlyLanguage], weights, new ScoreRequest { Explain = true });

        var result = Assert.Single(results);
        Assert.Equal("Night Ferry", result.Name);
        Assert.Equal(15, result.Score, 6);
        Assert.Contains(result.Reasons!, r => r.Reason == "Language: 100% alike (shared: Korean)" && r.Kind == ReasonKind.Language);
        Assert.Contains(result.Reasons!, r => r.Reason == "Countries: 100% alike (shared: South Korea)" && r.Kind == ReasonKind.Country);
    }

    [Fact]
    public void AnExactLanguageMatchEarnsFullPointsWhateverTheLanguage()
    {
        var weights = Weights((Dimension.Genre, 1), (Dimension.Language, 10));
        var source = Film("Source").With(Dimension.Genre, "Thriller").With(Dimension.Language, "ko");
        var korean = Film("Korean").With(Dimension.Genre, "Thriller").With(Dimension.Language, "ko");
        var english = Enumerable.Range(0, 40).Select(i => Film("English " + i).With(Dimension.Language, "en")).ToList();
        var englishSource = Film("English source").With(Dimension.Genre, "Thriller").With(Dimension.Language, "en");
        var englishThriller = Film("English thriller").With(Dimension.Genre, "Thriller").With(Dimension.Language, "en");

        var index = FeatureIndex.Build(english.Concat([source, korean, englishSource, englishThriller]));
        var koreanScore = index.Score(source, new ScoreRequest(), weights).Single(r => r.Name == "Korean").Score;
        var englishScore = index.Score(englishSource, new ScoreRequest(), weights).Single(r => r.Name == "English thriller").Score;

        Assert.Equal(11, koreanScore, 6);
        Assert.Equal(11, englishScore, 6);
    }

    [Fact]
    public void TheWatchedPenaltyComesLast()
    {
        var source = Film("Comedy").With(Dimension.Director, "D").With(Dimension.Genre, "Comedy");
        var other = Film("Zany").With(Dimension.Director, "D").With(Dimension.Genre, "Comedy");
        var weights = Weights((Dimension.Director, 30), (Dimension.Genre, 10));
        weights.WatchedPenalty = 0.5;

        var result = Assert.Single(Score(source, [other], weights, new ScoreRequest { Explain = true, Played = new HashSet<Guid> { other.Id } }));

        Assert.Equal(
            new[] { ReasonKind.Director, ReasonKind.Genre, ReasonKind.Watched },
            result.Reasons!.Select(r => r.Kind));
        Assert.Equal(20, result.Score, 6);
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
        Assert.Equal("Genres: 100% alike (shared: Crime)", Assert.Single(only.Reasons!).Reason);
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
        var results = Score(source, [stingerOnly, superhero], defaults, new ScoreRequest { Explain = true });

        var only = Assert.Single(results);
        Assert.Equal("Orrin", only.Name);
        Assert.Equal("Tags: 100% alike (shared: superhero)", Assert.Single(only.Reasons!).Reason);

        var nothingIgnored = SimilarityWeights.FromConfiguration(new PluginConfiguration { IgnoredTags = string.Empty });
        Assert.Equal(2, Score(source, [stingerOnly, superhero], nothingIgnored).Count);

        var custom = SimilarityWeights.FromConfiguration(new PluginConfiguration { IgnoredTags = "Superhero" });
        Assert.Equal(new[] { "A comedy", "Orrin" }, Score(source, [stingerOnly, superhero], custom).Select(r => r.Name).OrderBy(n => n));
    }

    [Fact]
    public void TagImportanceScalesATagsWeight()
    {
        // "spotty" and "heist" are equally rare, so they normally earn the same. Every title has
        // other tags too, which some filler titles share, so they count.
        string[] Own(string who) => [.. Enumerable.Range(0, 6).Select(i => who + " " + i)];
        var source = Film("Source").With(Dimension.Tag, ["spotty", "heist", .. Own("source")]);
        var spotty = Film("Shares spotty").With(Dimension.Tag, ["spotty", .. Own("a")]);
        var heist = Film("Shares heist").With(Dimension.Tag, ["heist", .. Own("b")]);
        var filler = new[] { "source", "a", "b" }.Select(who => Film("Filler " + who).With(Dimension.Tag, Own(who)));
        double ScoreOf(string importance, string name) => Score(
                source,
                filler.Append(spotty).Append(heist),
                SimilarityWeights.FromConfiguration(new PluginConfiguration { IgnoredTags = importance }))
            .SingleOrDefault(r => r.Name == name)?.Score ?? 0;

        var usual = ScoreOf(string.Empty, "Shares spotty");
        Assert.Equal(usual, ScoreOf(string.Empty, "Shares heist"), 6);

        // At 0.3, a shared tag earns about 30% of its usual points.
        Assert.InRange(ScoreOf("Spotty = 0.3", "Shares spotty") / usual, 0.25, 0.35);
        Assert.InRange(ScoreOf("spotty = 0.3", "Shares heist") / usual, 1, 1.05); // a little more, now spotty weighs less
        Assert.Equal(0, ScoreOf("spotty", "Shares spotty"));

        // Two titles whose tags match exactly still earn full points.
        var exact = Film("Exact").With(Dimension.Tag, ["spotty", "heist", .. Own("source")]);
        var both = Score(source, filler.Append(exact), SimilarityWeights.FromConfiguration(new PluginConfiguration { IgnoredTags = "spotty = 0.3" }));
        Assert.Equal(30, both.Single(r => r.Name == "Exact").Score, 6);
    }

    [Fact]
    public void TagPatternsApplyToMatching()
    {
        var source = Film("Source").With(Dimension.Tag, "woman director", "heist");
        var director = Film("Same director tag").With(Dimension.Tag, "Woman Director");
        var heist = Film("Same heist tag").With(Dimension.Tag, "heist");
        var filler = Enumerable.Range(0, 10).Select(i => Film("Filler " + i).With(Dimension.Tag, "filler"));

        var results = Score(source, filler.Append(director).Append(heist), SimilarityWeights.FromConfiguration(new PluginConfiguration { IgnoredTags = "* director" }), new ScoreRequest { Explain = true });

        // With the director tag ignored on both sides, the heist tag is the whole list: an exact match.
        var only = Assert.Single(results);
        Assert.Equal("Same heist tag", only.Name);
        Assert.Equal(30, only.Score, 6);
    }

    [Fact]
    public void TheBreakdownListsTheHeaviestSharedTagsFirst()
    {
        var tags = new[] { "heist", "Ominous", "Tense", "vault", "a1", "a2", "a3", "a4", "a5", "a6" };
        var source = Film("Source").With(Dimension.Tag, tags);
        var match = Film("Match").With(Dimension.Tag, tags);
        var filler = Enumerable.Range(0, 20).Select(i => Film("Filler " + i).With(Dimension.Tag, "filler", i < 3 ? "ominous" : "x"));
        string Line(double mood) => Assert.Single(Score(source, filler.Append(match), SimilarityWeights.FromConfiguration(new PluginConfiguration { MoodImportance = mood }), new ScoreRequest { Explain = true })
            .Single(r => r.Name == "Match").Reasons!).Reason;

        // At half weight, moods sort last; weighted up, they lead.
        Assert.Equal("Tags: 100% alike (shared: a1, a2, a3, a4, a5 and 5 more)", Line(0.5));
        Assert.Equal("Tags: 100% alike (shared: Tense, Ominous, a1, a2, a3 and 5 more)", Line(10000));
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
        var index = FeatureIndex.Build([Film("Indexed").With(Dimension.Tag, "heist"), .. Enumerable.Range(0, 5).Select(i => Film("Other " + i).With(Dimension.Tag, "other"))]);
        var newlyAdded = Film("Just added").With(Dimension.Tag, "Heist");

        var results = index.Score(newlyAdded, new ScoreRequest(), Weights((Dimension.Tag, 6)));

        // "heist" is on just these two titles, and it's all either has, so the match is exact.
        Assert.Equal(6, Assert.Single(results, r => r.Name == "Indexed").Score, 6);
        Assert.Single(results);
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
        weights.MinimumScore = 4; // Three matches exactly (10); Two shares A and B (about 5.5); One only A (about 2.4)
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
            WatchedPenaltyPercent = -10,
            YearRange = 0
        });

        Assert.Equal(0, w.For(Dimension.Genre));
        Assert.Equal(0, w.For(Dimension.Director));
        Assert.Equal(0, w.WatchedPenalty);
        Assert.Equal(1, w.YearRange);
    }

    [Fact]
    public void DefaultsMatchTheDocumentedValues()
    {
        var w = SimilarityWeights.FromConfiguration(new PluginConfiguration());

        Assert.Equal(1, w.For(Dimension.Director));
        Assert.Equal(1, w.For(Dimension.Actor));
        Assert.Equal(30, w.For(Dimension.Tag));
        Assert.Equal(3, w.For(Dimension.Genre));
        Assert.Equal(1, w.For(Dimension.Studio));
        Assert.Equal(2, w.For(Dimension.MyCollection));
        Assert.Equal(1, w.For(Dimension.Language));
        Assert.Equal(1, w.For(Dimension.Country));
        Assert.Equal(5, w.ActorHalfPointBilling);
        Assert.Equal(10, w.SharedPeople);
        Assert.Equal(10, w.Characters);
        Assert.Equal(1, w.For(Dimension.OtherCrew));
        Assert.Equal(40, w.Plot);
        Assert.Equal(40, w.SimilarTags);
        Assert.Equal(30, w.YearRange);
        Assert.Equal(3, w.RatingRange);
        Assert.Equal(6, w.RatingFloor);
        Assert.Equal(0.2, w.WatchedPenalty, 6);
        Assert.Equal(0.9, SimilarityWeights.FromConfiguration(new PluginConfiguration(), suggestions: true).WatchedPenalty, 6);
    }
}
