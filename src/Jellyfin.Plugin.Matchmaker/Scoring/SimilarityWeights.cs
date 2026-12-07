using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Matchmaker.Configuration;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>
/// Scoring parameters, already range-checked.
/// </summary>
public sealed class SimilarityWeights
{
    /// <summary>The fewest shared people that earn the shared-people bonus.</summary>
    public const int MinSharedPeople = 3;

    /// <summary>Gets the points per shared value, by dimension.</summary>
    public Dictionary<Dimension, double> PerMatch { get; } = [];

    /// <summary>Gets or sets the points for the same year; falls to zero at <see cref="YearRange"/> years apart.</summary>
    public double Year { get; set; }

    /// <summary>Gets or sets the year difference at which year points reach zero.</summary>
    public int YearRange { get; set; } = 10;

    /// <summary>
    /// Gets or sets the points for the same parental rating; falls to zero at
    /// <see cref="RatingRange"/> rating years apart.
    /// </summary>
    public double Rating { get; set; }

    /// <summary>
    /// Gets or sets the rating gap, in Jellyfin's age scores (PG-13 = 13, R = 17), at which rating
    /// points reach zero.
    /// </summary>
    public int RatingRange { get; set; } = 10;

    /// <summary>
    /// Gets or sets the youngest age used when comparing ratings. A lower rating, such as G (0),
    /// is raised to this age first.
    /// </summary>
    public int RatingFloor { get; set; }

    /// <summary>
    /// Gets or sets the log strength, from 0 (no discount) to 1 (a value every title has is worth
    /// nothing), for a dimension not in <see cref="Curves"/> and for weighting genre mismatches.
    /// </summary>
    public double RarityStrength { get; set; }

    /// <summary>
    /// Gets the rarity curve by dimension, with its setting: the log strength (0 to 1), the
    /// exponential half-life (in titles), the power-law exponent or the automatic multiplier. A dimension that isn't listed
    /// uses the log curve at <see cref="RarityStrength"/>. People are never discounted.
    /// </summary>
    public Dictionary<Dimension, (RarityCurve Curve, double Parameter)> Curves { get; } = [];

    /// <summary>
    /// Gets or sets the billing position that counts half. Top billing counts fully, and later
    /// billings count steadily less without ever reaching zero. 0 counts every actor fully.
    /// </summary>
    public int ActorHalfPointBilling { get; set; }

    /// <summary>
    /// Gets or sets the points when everyone credited on one title is also credited on the other.
    /// People are weighted by role importance (the per-role weights, with actors scaled by
    /// billing). Scales with the square of the shared fraction, and needs at least
    /// <see cref="MinSharedPeople"/> shared people.
    /// </summary>
    public double SharedPeople { get; set; }

    /// <summary>
    /// Gets or sets the points when one title has every character of the other, scaling with the
    /// share it has (BM25 over character names; see <see cref="CharacterIndex"/>).
    /// </summary>
    public double Characters { get; set; }

    /// <summary>Gets or sets tags that count for nothing (lower case).</summary>
    public IReadOnlySet<string> IgnoredTags { get; set; } = new HashSet<string>();

    /// <summary>Gets or sets the points for the closest plot match (from Meilisearch).</summary>
    public double Plot { get; set; }

    /// <summary>Gets or sets the points for the closest tags match by meaning (from Meilisearch).</summary>
    public double SimilarTags { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether items with the same IMDb, TMDb or TVDb id count as one title.
    /// </summary>
    public bool MergeDuplicates { get; set; } = true;

    /// <summary>
    /// Gets or sets the fraction of the score a title loses when none of its genres match
    /// (0.5 = half); partial mismatches lose proportionally less.
    /// </summary>
    public double GenreMismatch { get; set; }

    /// <summary>
    /// Gets or sets the points a title earns for being related to the viewed one by a hand-made
    /// set, added before the watched penalty.
    /// </summary>
    public double SetBonus { get; set; } = 100;

    /// <summary>Gets or sets the fraction of the score a watched title loses (0.5 = half).</summary>
    public double WatchedPenalty { get; set; }

    /// <summary>
    /// Gets or sets the most titles from the source's TMDb collection to return (0 to
    /// <see cref="MaxCollectionLimit"/>), or null for no limit. Those returned are, in order, the
    /// next by release date, the first and the previous. Set members don't count towards it.
    /// </summary>
    public int? CollectionLimit { get; set; }

    /// <summary>
    /// Gets or sets the most titles to return from each TMDb collection other than the source's,
    /// or null for no limit. The best-scoring ones are kept. Set members don't count towards it.
    /// </summary>
    public int? OtherCollectionLimit { get; set; }

    /// <summary>The highest collection limit: the next, the first and the previous title.</summary>
    public const int MaxCollectionLimit = 3;

    /// <summary>Gets or sets the minimum final score for a title to be returned.</summary>
    public double MinimumScore { get; set; }

    /// <summary>Gets the points for one shared value of a dimension.</summary>
    /// <param name="dimension">The dimension.</param>
    /// <returns>The points.</returns>
    public double For(Dimension dimension) => PerMatch.TryGetValue(dimension, out var w) ? w : 0;

    /// <summary>Converts the saved configuration, clamping out-of-range values.</summary>
    /// <param name="c">The configuration.</param>
    /// <param name="suggestions">Whether the weights are for the Suggestions tab, which has its own watched penalty.</param>
    /// <returns>The weights.</returns>
    public static SimilarityWeights FromConfiguration(PluginConfiguration c, bool suggestions = false)
    {
        ArgumentNullException.ThrowIfNull(c);

        var w = new SimilarityWeights
        {
            Year = c.UseYear ? NonNegative(c.YearWeight) : 0,
            YearRange = Math.Max(1, c.YearRange),
            Rating = c.UseRating ? NonNegative(c.RatingWeight) : 0,
            RatingRange = Math.Max(1, c.RatingRange),
            RatingFloor = Math.Max(0, c.RatingFloor),
            SharedPeople = c.UseSharedPeople ? NonNegative(c.SharedPeopleWeight) : 0,
            Characters = c.UseCharacters ? NonNegative(c.CharacterWeight) : 0,
            Plot = c.UsePlot ? NonNegative(c.PlotWeight) : 0,
            SimilarTags = c.UseSimilarTags ? NonNegative(c.SimilarTagsWeight) : 0,
            RarityStrength = c.UseRarity ? Strength(c.GenreLogStrengthPercent ?? c.RarityStrengthPercent) : 0,
            ActorHalfPointBilling = !c.UseBillingCurve || c.ActorHalfPointBilling <= 0 ? 0 : Math.Max(2, c.ActorHalfPointBilling),
            GenreMismatch = c.UseGenreMismatch ? Math.Clamp(c.GenreMismatchPercent, 0, 100) / 100.0 : 0,
            WatchedPenalty = suggestions
                ? (c.UseSuggestionsWatchedPenalty ? Math.Clamp(c.SuggestionsWatchedPenaltyPercent, 0, 100) / 100.0 : 0)
                : (c.UseWatchedPenalty ? Math.Clamp(c.WatchedPenaltyPercent, 0, 100) / 100.0 : 0),
            MinimumScore = NonNegative(c.MinimumScore),
            SetBonus = c.UseSets ? NonNegative(c.SetBonus) : 0,
            MergeDuplicates = c.MergeDuplicates,
            OtherCollectionLimit = c.UseOtherCollectionLimit ? Math.Max(0, c.OtherCollectionLimit) : null,
            CollectionLimit = c.UseCollectionLimit ? Math.Clamp(c.CollectionLimit, 0, MaxCollectionLimit) : null,
            IgnoredTags = Jellyfin.Plugin.Matchmaker.Plot.TagText.Ignored(c).Select(t => t.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal)
        };


        w.Curves[Dimension.Genre] = Curve(c, c.GenreRarity, c.GenreLogStrengthPercent, c.GenreHalfLife, c.GenrePowerLawExponent, c.GenreAutoMultiplier);
        w.Curves[Dimension.Tag] = Curve(c, c.TagRarity, c.TagLogStrengthPercent, c.TagHalfLife, c.TagPowerLawExponent, c.TagAutoMultiplier);
        w.Curves[Dimension.Studio] = Curve(c, c.StudioRarity, c.StudioLogStrengthPercent, c.StudioHalfLife, c.StudioPowerLawExponent, c.StudioAutoMultiplier);
        w.Curves[Dimension.Collection] = Curve(c, c.CollectionRarity, c.CollectionLogStrengthPercent, c.CollectionHalfLife, c.CollectionPowerLawExponent, c.CollectionAutoMultiplier);
        w.Curves[Dimension.MyCollection] = Curve(c, c.MyCollectionRarity, c.MyCollectionLogStrengthPercent, c.MyCollectionHalfLife, c.MyCollectionPowerLawExponent, c.MyCollectionAutoMultiplier);
        w.Curves[Dimension.Language] = Curve(c, c.LanguageRarity, c.LanguageLogStrengthPercent, c.LanguageHalfLife, c.LanguagePowerLawExponent, c.LanguageAutoMultiplier);
        w.Curves[Dimension.Country] = Curve(c, c.CountryRarity, c.CountryLogStrengthPercent, c.CountryHalfLife, c.CountryPowerLawExponent, c.CountryAutoMultiplier);

        w.PerMatch[Dimension.Genre] = c.UseGenres ? NonNegative(c.GenreWeight) : 0;
        w.PerMatch[Dimension.Tag] = c.UseTags ? NonNegative(c.TagWeight) : 0;
        w.PerMatch[Dimension.Studio] = c.UseStudios ? NonNegative(c.StudioWeight) : 0;
        w.PerMatch[Dimension.Collection] = c.UseCollection ? NonNegative(c.CollectionWeight) : 0;
        w.PerMatch[Dimension.MyCollection] = c.UseMyCollections ? NonNegative(c.MyCollectionWeight) : 0;
        w.PerMatch[Dimension.Language] = c.UseLanguage ? NonNegative(c.LanguageWeight) : 0;
        w.PerMatch[Dimension.Country] = c.UseCountry ? NonNegative(c.CountryWeight) : 0;
        w.PerMatch[Dimension.Director] = c.UseDirectors ? NonNegative(c.DirectorWeight) : 0;
        w.PerMatch[Dimension.Writer] = c.UseWriters ? NonNegative(c.WriterWeight) : 0;
        w.PerMatch[Dimension.Producer] = c.UseProducers ? NonNegative(c.ProducerWeight) : 0;
        w.PerMatch[Dimension.Composer] = c.UseComposers ? NonNegative(c.ComposerWeight) : 0;
        w.PerMatch[Dimension.Creator] = c.UseCreators ? NonNegative(c.CreatorWeight) : 0;
        w.PerMatch[Dimension.Actor] = c.UseActors ? NonNegative(c.ActorWeight) : 0;
        w.PerMatch[Dimension.OtherCrew] = c.UseOtherCrew ? NonNegative(c.OtherCrewWeight) : 0;
        return w;
    }

    private static double NonNegative(double value) => double.IsFinite(value) ? Math.Max(0, value) : 0;

    private static double Strength(int percent) => Math.Clamp(percent, 0, 100) / 100.0;

    /// <summary>
    /// Reads one kind's curve setting. "Discount common values" off gives no discount. An unknown
    /// name, or a half-life, exponent or multiplier that isn't positive, falls back to the log curve. The
    /// names "Shared" and "HalfLife" from earlier builds still read as log and exponential.
    /// </summary>
    private static (RarityCurve Curve, double Parameter) Curve(
        PluginConfiguration c,
        string? name,
        int? logStrengthPercent,
        double halfLife,
        double exponent,
        double autoMultiplier)
    {
        var strength = Strength(logStrengthPercent ?? c.RarityStrengthPercent);
        if (!c.UseRarity)
        {
            return (RarityCurve.None, 0);
        }

        RarityCurve curve = name?.Trim().ToLowerInvariant() switch
        {
            "exponential" or "halflife" => RarityCurve.Exponential,
            "powerlaw" => RarityCurve.PowerLaw,
            "auto" => RarityCurve.Auto,
            "none" => RarityCurve.None,
            _ => RarityCurve.Log
        };

        return curve switch
        {
            RarityCurve.None => (RarityCurve.None, 0),
            RarityCurve.Exponential when halfLife > 0 && double.IsFinite(halfLife) => (RarityCurve.Exponential, halfLife),
            RarityCurve.PowerLaw when exponent > 0 && double.IsFinite(exponent) => (RarityCurve.PowerLaw, exponent),
            RarityCurve.Auto when autoMultiplier > 0 && double.IsFinite(autoMultiplier) => (RarityCurve.Auto, autoMultiplier),
            _ => (RarityCurve.Log, strength)
        };
    }
}
