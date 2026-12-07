using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class CharacterTests
{
    private static readonly CharacterCredit[] DetectiveA =
    [
        new("Silas Quill", 0), new("Dr. Ezra Brook", 1), new("Inspector Varga", 2), new("Mrs. Pell", 3),
        new("Nell Faro", 4), new("Bartender", 10), new("Cabbie", 11)
    ];

    private static readonly CharacterCredit[] DetectiveB =
    [
        new("Silas Quill", 0), new("Dr. Brook", 1), new("Otto Quill", 2), new("Professor Krell", 3),
        new("Lord Thorne", 4), new("Mrs. Pell", 5), new("Waitress", 8)
    ];

    // 300 unrelated films whose casts are mostly unique names, with generic roles sprinkled in.
    private static List<IReadOnlyList<CharacterCredit>> Filler()
    {
        var random = new Random(1);
        string[] generic = ["Bartender", "Police Officer #2", "Waitress", "Nurse", "Self", "Reporter", "Doctor", "Cab Driver", "Guard", "Ezra"];
        var titles = new List<IReadOnlyList<CharacterCredit>>();
        for (var i = 0; i < 300; i++)
        {
            titles.Add(Enumerable.Range(0, 12)
                .Select(b => new CharacterCredit(random.Next(4) == 0 ? generic[random.Next(generic.Length)] : $"First{i}x{b} Last{i}y{b}", b))
                .ToList());
        }

        return titles;
    }

    private static (CharacterIndex Index, int Source, Dictionary<int, double> Shares) ScoreAgainst(
        IReadOnlyList<CharacterCredit> source, params IReadOnlyList<CharacterCredit>[] others)
    {
        var titles = Filler();
        var sourceDocument = titles.Count;
        titles.Add(source);
        titles.AddRange(others);
        var index = CharacterIndex.Build(titles);
        return (index, sourceDocument, index.Score(source, 5, new HashSet<int> { sourceDocument }));
    }

    [Fact]
    public void AnotherDetectiveFilmWithADifferentCastMatches()
    {
        var (index, source, shares) = ScoreAgainst(DetectiveA, DetectiveB);

        Assert.InRange(shares[source + 1], 0.3, 0.7);
        Assert.Equal(new[] { "Silas Quill", "Dr. Ezra Brook", "Mrs. Pell" }, index.Shared(DetectiveA, source + 1));
    }

    [Fact]
    public void ARebootWithTheSameCharactersScoresHigh()
    {
        CharacterCredit[] reboot =
        [
            new("Mrs. Pell", 0), new("Nell Faro", 1), new("Silas Quill", 2), new("Ezra Brook", 3),
            new("Varga", 4), new("Bartender", 10), new("Cabbie", 11)
        ];

        var (_, source, shares) = ScoreAgainst(DetectiveA, reboot);

        Assert.True(shares[source + 1] > 0.7);
    }

    [Fact]
    public void TheSameCharactersAtTheSameBillingShareFully()
    {
        var (_, source, shares) = ScoreAgainst(DetectiveA, DetectiveA.ToArray());

        Assert.Equal(1, shares[source + 1], 6);
    }

    [Fact]
    public void AMinorAppearanceCountsLessThanALeadOne()
    {
        CharacterCredit[] detectiveAsMinor = [new("Silas Quill (voice)", 6), new("Mary Smith", 0), new("Tom Kellerman", 1), new("Ann Lee", 2)];

        var (_, source, shares) = ScoreAgainst(DetectiveA, DetectiveB, detectiveAsMinor);

        Assert.True(shares[source + 2] < shares[source + 1]);
        Assert.True(shares[source + 2] > 0.1);
    }

    [Fact]
    public void GenericRolesCountForAlmostNothing()
    {
        CharacterCredit[] bartenderOnly = [new("Bartender", 9), new("Zed Quux", 0), new("Yan Vor", 1)];

        var (_, source, shares) = ScoreAgainst(DetectiveA, bartenderOnly);

        Assert.True(shares[source + 1] < 0.02);
        Assert.True(shares.Where(s => s.Key < source).All(s => s.Value < 0.05)); // none of the unrelated films
    }

    [Theory]
    [InlineData("Dr. Ezra Brook (voice)", "ezra brook")]
    [InlineData("Inspector Varga [uncredited]", "inspector varga")]
    [InlineData("Police Officer #2", "police officer")]
    [InlineData("Helene Durand", "helene durand")]
    [InlineData("Hélène Durand", "helene durand")]
    [InlineData("Mara O'Dell", "mara odell")]
    [InlineData("J. Arthur Penrose", "arthur penrose")]
    public void NamesAreCleanedBeforeMatching(string credited, string expected)
    {
        var part = Assert.Single(CharacterIndex.Parts(credited));
        Assert.Equal(expected, string.Join(' ', part.Words));
    }

    [Fact]
    public void SlashesSplitCharactersAndNonCharactersAreSkipped()
    {
        Assert.Equal(new[] { "nora vance", "nightjar" }, CharacterIndex.Parts("Nora Vance / Nightjar").Select(p => string.Join(' ', p.Words)));
        Assert.Empty(CharacterIndex.Parts("Himself"));
        Assert.Empty(CharacterIndex.Parts("Self - Host"));
        Assert.Empty(CharacterIndex.Parts("Narrator (voice)"));
        Assert.Empty(CharacterIndex.Parts("Additional Voices"));
        Assert.Empty(CharacterIndex.Parts("  "));
    }

    [Fact]
    public void CharactersScoreInTheFullIndexWithAnExplanation()
    {
        var weights = SimilarityWeights.FromConfiguration(new PluginConfiguration());
        var source = new ItemFeatures(Guid.NewGuid(), "Silas Quill (2009)") { Characters = DetectiveA };
        var other = new ItemFeatures(Guid.NewGuid(), "Some other Quill") { Characters = DetectiveB };
        var unrelated = new ItemFeatures(Guid.NewGuid(), "Unrelated") { Characters = [new("Mary Smith", 0)] };

        var results = FeatureIndex.Build([source, other, unrelated]).Score(source, new ScoreRequest { Explain = true }, weights);

        var match = Assert.Single(results);
        var reason = Assert.Single(match.Reasons!);
        Assert.StartsWith("Characters: Silas Quill, Dr. Ezra Brook, Mrs. Pell (", reason.Reason, StringComparison.Ordinal);
        Assert.InRange(reason.Points, 0.1, 30);
    }

    [Fact]
    public void CharactersCanBeSwitchedOff()
    {
        var weights = SimilarityWeights.FromConfiguration(new PluginConfiguration { UseCharacters = false });
        var source = new ItemFeatures(Guid.NewGuid(), "A") { Characters = DetectiveA };
        var other = new ItemFeatures(Guid.NewGuid(), "B") { Characters = DetectiveB };

        Assert.Empty(FeatureIndex.Build([source, other]).Score(source, new ScoreRequest(), weights));
    }
}

public class SwitchTests
{
    [Fact]
    public void EverySwitchTurnsItsFeatureOff()
    {
        var w = SimilarityWeights.FromConfiguration(new PluginConfiguration
        {
            UseDirectors = false, UseWriters = false, UseCreators = false, UseProducers = false, UseComposers = false,
            UseActors = false, UseOtherCrew = false, UseGenres = false, UseTags = false, UseStudios = false,
            UseCollection = false, UseMyCollections = false, UseLanguage = false, UseCountry = false, UseYear = false, UseRating = false, UseSharedPeople = false, UseCharacters = false, UseTitle = false,
            UseRarity = false, UseGenreMismatch = false, UseWatchedPenalty = false, UseBillingCurve = false, MergeDuplicates = false
        });

        Assert.All(Enum.GetValues<Dimension>(), d => Assert.Equal(0, w.For(d)));
        Assert.Equal(0, w.Year);
        Assert.Equal(0, w.Rating);
        Assert.Equal(0, w.SharedPeople);
        Assert.Equal(0, w.Characters);
        Assert.Equal(0, w.Title);
        Assert.Equal(0, w.RarityStrength);
        Assert.Equal(0, w.GenreMismatch);
        Assert.Equal(0, w.WatchedPenalty);
        Assert.Equal(0, w.ActorHalfPointBilling);
        Assert.False(w.MergeDuplicates);
    }

    [Fact]
    public void EverythingIsOnByDefault()
    {
        var w = SimilarityWeights.FromConfiguration(new PluginConfiguration());

        Assert.All(Enum.GetValues<Dimension>(), d => Assert.True(w.For(d) > 0));
        Assert.True(w.Year > 0 && w.Rating > 0 && w.SharedPeople > 0 && w.Characters > 0 && w.Title > 0);
        Assert.True(w.RarityStrength > 0 && w.WatchedPenalty > 0 && w.ActorHalfPointBilling > 0 && w.GenreMismatch > 0);
        Assert.True(w.MergeDuplicates);
    }

    [Fact]
    public void WithMergingOffDuplicatesShowAgain()
    {
        var weights = SimilarityWeights.FromConfiguration(new PluginConfiguration { MergeDuplicates = false });
        var source = new ItemFeatures(Guid.NewGuid(), "Film") { ExternalIds = ["imdb:tt1"] }.With(Dimension.Director, "D");
        var duplicate = new ItemFeatures(Guid.NewGuid(), "Film (other library)") { ExternalIds = ["imdb:tt1"] }.With(Dimension.Director, "D");

        var results = FeatureIndex.Build([source, duplicate]).Score(source, new ScoreRequest(), weights);

        Assert.Equal("Film (other library)", Assert.Single(results).Name);
    }
}
