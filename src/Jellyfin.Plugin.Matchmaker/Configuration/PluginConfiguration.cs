using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Matchmaker.Configuration;

/// <summary>
/// Matchmaker configuration. Weights are points per shared value before the rarity
/// discount; only their sizes relative to each other matter.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets a value indicating whether the provider scores movies.</summary>
    public bool EnableMovies { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the provider scores series.</summary>
    public bool EnableSeries { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Matchmaker also fills the "Because you watched" and
    /// "Because you like" rows of a movie library's Suggestions tab.
    /// </summary>
    public bool EnableSuggestions { get; set; } = true;

    /// <summary>The sets a fresh install starts with.</summary>
    public const string DefaultSets =
        "# Each group: a unique name, then a list of ids that all relate to each other.\n"
        + "# A nested list relates to the rest of the group but not within itself:\n"
        + "#   Name: [A, [B, C]]   ->  A-B and A-C, but not B-C\n"
        + "# Ids: tt... (IMDb), \"tmdb:...\" (TMDb movie) or \"tvdb:...\" (TVDb series);\n"
        + "# quote tmdb: and tvdb: ids inside [ ].\n";

    /// <summary>
    /// Gets or sets a value indicating whether hand-made sets are used.
    /// </summary>
    public bool UseSets { get; set; } = true;

    /// <summary>
    /// Gets or sets the points a title earns for being related to the viewed one by a set. Added
    /// before the watched penalty, so a watched set member loses its share of them.
    /// </summary>
    public double SetBonus { get; set; } = 100;

    /// <summary>
    /// Gets or sets the set definitions, in YAML (see <see cref="Jellyfin.Plugin.Matchmaker.Sets.FilmSetIndex"/>).
    /// </summary>
    public string Sets { get; set; } = DefaultSets;

    /// <summary>Gets or sets a value indicating whether to use shared directors.</summary>
    public bool UseDirectors { get; set; } = true;

    /// <summary>Gets or sets the points per shared director.</summary>
    public double DirectorWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use shared writers.</summary>
    public bool UseWriters { get; set; } = true;

    /// <summary>Gets or sets the points per shared writer.</summary>
    public double WriterWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use shared series creators.</summary>
    public bool UseCreators { get; set; } = true;

    /// <summary>Gets or sets the points per shared series creator.</summary>
    public double CreatorWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use shared producers.</summary>
    public bool UseProducers { get; set; } = true;

    /// <summary>Gets or sets the points per shared producer.</summary>
    public double ProducerWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use shared composers.</summary>
    public bool UseComposers { get; set; } = true;

    /// <summary>Gets or sets the points per shared composer.</summary>
    public double ComposerWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use shared actors.</summary>
    public bool UseActors { get; set; } = true;

    /// <summary>Gets or sets the points per shared actor when both are top-billed.</summary>
    public double ActorWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use weighting actors by billing (off: every actor counts fully).</summary>
    public bool UseBillingCurve { get; set; } = true;

    /// <summary>
    /// Gets or sets the billing position whose actor counts half as much as the top-billed one
    /// (0 = every actor counts fully).
    /// </summary>
    public int ActorHalfPointBilling { get; set; } = 5;

    /// <summary>Gets or sets a value indicating whether to use shared people in other credited roles.</summary>
    public bool UseOtherCrew { get; set; } = true;

    /// <summary>
    /// Gets or sets the points per shared person in any other credited role (editor, narrator…).
    /// </summary>
    public double OtherCrewWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use the people-carried-over bonus.</summary>
    public bool UseSharedPeople { get; set; } = true;

    /// <summary>
    /// Gets or sets the bonus when the people behind one title carry over to the other: the full
    /// amount when everyone does, a quarter at half (by role importance), needing at least 3
    /// shared people.
    /// </summary>
    public double SharedPeopleWeight { get; set; } = 10;

    /// <summary>Gets or sets a value indicating whether to compare character names.</summary>
    public bool UseCharacters { get; set; } = true;

    /// <summary>
    /// Gets or sets the points when one title has every character of the other (by BM25 over
    /// character names, weighted by billing), scaling with the share it has.
    /// </summary>
    public double CharacterWeight { get; set; } = 10;

    /// <summary>
    /// Gets or sets a value indicating whether to compare descriptions through Meilisearch.
    /// Without a Meilisearch connection it simply does nothing.
    /// </summary>
    public bool UsePlot { get; set; } = true;

    /// <summary>Gets or sets the points for the closest plot match, scaling down with distance.</summary>
    public double PlotWeight { get; set; } = 40;

    /// <summary>
    /// Gets or sets a value indicating whether to compare tags by meaning through Meilisearch, so
    /// "heist" matches "bank robbery". Without a Meilisearch connection it simply does nothing.
    /// </summary>
    public bool UseSimilarTags { get; set; } = true;

    /// <summary>Gets or sets the points for near-identical tags, scaling down with distance.</summary>
    public double SimilarTagsWeight { get; set; } = 40;

    /// <summary>
    /// Gets or sets the older "Tags to leave out" setting. Replaced by <see cref="IgnoredTags"/>,
    /// and still honoured, so nothing entered there is lost.
    /// </summary>
    public string ExcludedEmbeddingTags { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets tags that count for nothing: not in exact tag matching, and not in the
    /// Meilisearch tags embedding. Comma- or line-separated. Starts with TMDb keywords about how a
    /// film was made or released (such as "duringcreditsstinger"); add your own, such as "4K".
    /// </summary>
    public string IgnoredTags { get; set; } = Plot.TagText.DefaultIgnored;

    /// <summary>Gets or sets a value indicating whether to reuse the Meilisearch plugin's address and key.</summary>
    public bool PlotUseMeilisearchPlugin { get; set; } = true;

    /// <summary>Gets or sets the Meilisearch address, when not reusing the Meilisearch plugin's.</summary>
    public string PlotMeilisearchUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the Meilisearch API key, when not reusing the Meilisearch plugin's.</summary>
    public string PlotMeilisearchApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the plot index. Kept apart from the Meilisearch plugin's index, which that
    /// plugin rebuilds from scratch after every library scan.
    /// </summary>
    public string PlotIndexName { get; set; } = "jellyfin-similarity-plot";

    /// <summary>Gets or sets the tags index; kept apart from the plot index and the Meilisearch plugin's.</summary>
    public string TagsIndexName { get; set; } = "jellyfin-similarity-tags";

    /// <summary>Gets or sets the Hugging Face model Meilisearch embeds plots with.</summary>
    public string PlotModel { get; set; } = "Alibaba-NLP/gte-modernbert-base";

    /// <summary>
    /// Gets or sets the Hugging Face model Meilisearch embeds tags with. Empty means the plot
    /// model. Tag lists are short, so a small model can do nearly as well and embeds faster.
    /// </summary>
    public string TagsModel { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether to use shared genres.</summary>
    public bool UseGenres { get; set; } = true;

    /// <summary>Gets or sets the points per shared genre.</summary>
    public double GenreWeight { get; set; } = 2;

    /// <summary>Gets or sets a value indicating whether to use shared tags.</summary>
    public bool UseTags { get; set; } = true;

    /// <summary>Gets or sets the points per shared tag: what a tag only two titles have earns.</summary>
    public double TagWeight { get; set; } = 20;

    /// <summary>Gets or sets a value indicating whether to use shared studios and networks.</summary>
    public bool UseStudios { get; set; } = true;

    /// <summary>Gets or sets the points per shared studio or network.</summary>
    public double StudioWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use the same-collection bonus.</summary>
    public bool UseCollection { get; set; } = true;

    /// <summary>Gets or sets the points for being in the same TMDb collection.</summary>
    public double CollectionWeight { get; set; } = 20;

    /// <summary>
    /// Gets or sets a value indicating whether to limit how many other titles from the viewed
    /// title's TMDb collection are shown.
    /// </summary>
    public bool UseCollectionLimit { get; set; } = true;

    /// <summary>
    /// Gets or sets the most titles from the viewed title's TMDb collection to show, from 0 to 3.
    /// In order, they are the next by release date, the first and the previous.
    /// </summary>
    public int CollectionLimit { get; set; } = 1;

    /// <summary>
    /// Gets or sets a value indicating whether to limit how many titles each other TMDb collection
    /// can show, so one franchise can't fill the results.
    /// </summary>
    public bool UseOtherCollectionLimit { get; set; } = true;

    /// <summary>
    /// Gets or sets the most titles from each TMDb collection other than the viewed title's to
    /// show. The best-scoring ones are kept.
    /// </summary>
    public int OtherCollectionLimit { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use collections you made yourself.</summary>
    public bool UseMyCollections { get; set; } = true;

    /// <summary>
    /// Gets or sets the points per shared collection you made yourself (collections Jellyfin
    /// created from TMDb are covered by <see cref="CollectionWeight"/> instead).
    /// </summary>
    public double MyCollectionWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use the same original language.</summary>
    public bool UseLanguage { get; set; } = true;

    /// <summary>
    /// Gets or sets the points for the same original language. Only added to titles that already
    /// share something else.
    /// </summary>
    public double LanguageWeight { get; set; } = 3;

    /// <summary>Gets or sets a value indicating whether to use production countries.</summary>
    public bool UseCountry { get; set; } = true;

    /// <summary>
    /// Gets or sets the points per shared production country. Only added to titles that already
    /// share something else.
    /// </summary>
    public double CountryWeight { get; set; } = 3;

    /// <summary>Gets or sets a value indicating whether to use year proximity.</summary>
    public bool UseYear { get; set; } = true;

    /// <summary>Gets or sets the points for the same production year.</summary>
    public double YearWeight { get; set; } = 1;

    /// <summary>Gets or sets the year gap at which year points reach zero.</summary>
    public int YearRange { get; set; } = 30;

    /// <summary>Gets or sets a value indicating whether to use parental-rating proximity.</summary>
    public bool UseRating { get; set; } = true;

    /// <summary>Gets or sets the points for the same parental rating.</summary>
    public double RatingWeight { get; set; } = 2;

    /// <summary>
    /// Gets or sets the rating gap (in age years: PG-13 = 13, R = 17) at which rating points reach zero.
    /// </summary>
    public int RatingRange { get; set; } = 3;

    /// <summary>
    /// Gets or sets the youngest age used when comparing ratings. A lower rating, such as G (0),
    /// is raised to this age first.
    /// </summary>
    public int RatingFloor { get; set; } = 6;

    /// <summary>Gets or sets a value indicating whether to use discounting common values.</summary>
    public bool UseRarity { get; set; } = true;

    /// <summary>
    /// Gets or sets the old single log strength (0–100). The settings page no longer shows it: a
    /// kind whose own log strength is unset uses this, so a saved value carries over.
    /// </summary>
    public int RarityStrengthPercent { get; set; } = 90;

    /// <summary>Gets or sets the rarity curve for genres: Log, Exponential, PowerLaw, Auto or None.</summary>
    public string GenreRarity { get; set; } = "Log";

    /// <summary>Gets or sets the log strength for genres (0–100); unset uses <see cref="RarityStrengthPercent"/>.</summary>
    public int? GenreLogStrengthPercent { get; set; }

    /// <summary>Gets or sets the exponential half-life for genres, in titles.</summary>
    public double GenreHalfLife { get; set; } = 200;

    /// <summary>Gets or sets the power-law exponent for genres.</summary>
    public double GenrePowerLawExponent { get; set; } = 1;

    /// <summary>Gets or sets the automatic multiplier for genres: the half-life is their typical size times this.</summary>
    public double GenreAutoMultiplier { get; set; } = 1;

    /// <summary>Gets or sets the rarity curve for tags: Log, Exponential, PowerLaw, Auto or None.</summary>
    public string TagRarity { get; set; } = "Auto";

    /// <summary>Gets or sets the log strength for tags (0–100); unset uses <see cref="RarityStrengthPercent"/>.</summary>
    public int? TagLogStrengthPercent { get; set; }

    /// <summary>Gets or sets the exponential half-life for tags, in titles.</summary>
    public double TagHalfLife { get; set; } = 2;

    /// <summary>Gets or sets the power-law exponent for tags.</summary>
    public double TagPowerLawExponent { get; set; } = 1;

    /// <summary>Gets or sets the automatic multiplier for tags: the half-life is their typical size times this.</summary>
    public double TagAutoMultiplier { get; set; } = 1;

    /// <summary>Gets or sets the rarity curve for studios and networks: Log, Exponential, PowerLaw, Auto or None.</summary>
    public string StudioRarity { get; set; } = "Log";

    /// <summary>Gets or sets the log strength for studios and networks (0–100); unset uses <see cref="RarityStrengthPercent"/>.</summary>
    public int? StudioLogStrengthPercent { get; set; }

    /// <summary>Gets or sets the exponential half-life for studios and networks, in titles.</summary>
    public double StudioHalfLife { get; set; } = 20;

    /// <summary>Gets or sets the power-law exponent for studios and networks.</summary>
    public double StudioPowerLawExponent { get; set; } = 1;

    /// <summary>Gets or sets the automatic multiplier for studios and networks: the half-life is their typical size times this.</summary>
    public double StudioAutoMultiplier { get; set; } = 1;

    /// <summary>Gets or sets the rarity curve for TMDb collections: Log, Exponential, PowerLaw, Auto or None.</summary>
    public string CollectionRarity { get; set; } = "Log";

    /// <summary>Gets or sets the log strength for TMDb collections (0–100); unset uses <see cref="RarityStrengthPercent"/>.</summary>
    public int? CollectionLogStrengthPercent { get; set; }

    /// <summary>Gets or sets the exponential half-life for TMDb collections, in titles.</summary>
    public double CollectionHalfLife { get; set; } = 10;

    /// <summary>Gets or sets the power-law exponent for TMDb collections.</summary>
    public double CollectionPowerLawExponent { get; set; } = 1;

    /// <summary>Gets or sets the automatic multiplier for TMDb collections: the half-life is their typical size times this.</summary>
    public double CollectionAutoMultiplier { get; set; } = 1;

    /// <summary>Gets or sets the rarity curve for your own collections: Log, Exponential, PowerLaw, Auto or None.</summary>
    public string MyCollectionRarity { get; set; } = "Auto";

    /// <summary>Gets or sets the log strength for your own collections (0–100); unset uses <see cref="RarityStrengthPercent"/>.</summary>
    public int? MyCollectionLogStrengthPercent { get; set; }

    /// <summary>Gets or sets the exponential half-life for your own collections, in titles.</summary>
    public double MyCollectionHalfLife { get; set; } = 10;

    /// <summary>Gets or sets the power-law exponent for your own collections.</summary>
    public double MyCollectionPowerLawExponent { get; set; } = 1;

    /// <summary>Gets or sets the automatic multiplier for your own collections: the half-life is their typical size times this.</summary>
    public double MyCollectionAutoMultiplier { get; set; } = 1;

    /// <summary>Gets or sets the rarity curve for original languages: Log, Exponential, PowerLaw, Auto or None.</summary>
    public string LanguageRarity { get; set; } = "Log";

    /// <summary>Gets or sets the log strength for original languages (0–100); unset uses <see cref="RarityStrengthPercent"/>.</summary>
    public int? LanguageLogStrengthPercent { get; set; }

    /// <summary>Gets or sets the exponential half-life for original languages, in titles.</summary>
    public double LanguageHalfLife { get; set; } = 500;

    /// <summary>Gets or sets the power-law exponent for original languages.</summary>
    public double LanguagePowerLawExponent { get; set; } = 1;

    /// <summary>Gets or sets the automatic multiplier for original languages: the half-life is their typical size times this.</summary>
    public double LanguageAutoMultiplier { get; set; } = 1;

    /// <summary>Gets or sets the rarity curve for production countries: Log, Exponential, PowerLaw, Auto or None.</summary>
    public string CountryRarity { get; set; } = "Log";

    /// <summary>Gets or sets the log strength for production countries (0–100); unset uses <see cref="RarityStrengthPercent"/>.</summary>
    public int? CountryLogStrengthPercent { get; set; }

    /// <summary>Gets or sets the exponential half-life for production countries, in titles.</summary>
    public double CountryHalfLife { get; set; } = 200;

    /// <summary>Gets or sets the power-law exponent for production countries.</summary>
    public double CountryPowerLawExponent { get; set; } = 1;

    /// <summary>Gets or sets the automatic multiplier for production countries: the half-life is their typical size times this.</summary>
    public double CountryAutoMultiplier { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether genres only one title has lower the score.</summary>
    public bool UseGenreMismatch { get; set; } = true;

    /// <summary>
    /// Gets or sets the percentage of its score a title loses when none of its genres match
    /// (0–100). Partial mismatches lose proportionally less; rare genres count more.
    /// </summary>
    public int GenreMismatchPercent { get; set; } = 40;

    /// <summary>Gets or sets a value indicating whether to use the watched penalty.</summary>
    public bool UseWatchedPenalty { get; set; } = true;

    /// <summary>Gets or sets the percentage of its score a watched title loses (0–100).</summary>
    public int WatchedPenaltyPercent { get; set; } = 20;

    /// <summary>Gets or sets a value indicating whether to use the watched penalty in the Suggestions tab's rows.</summary>
    public bool UseSuggestionsWatchedPenalty { get; set; } = true;

    /// <summary>
    /// Gets or sets the percentage of its score a watched title loses in the Suggestions tab's
    /// rows (0–100). High, so watched titles sink to the end of a row without leaving it empty.
    /// </summary>
    public int SuggestionsWatchedPenaltyPercent { get; set; } = 95;

    /// <summary>
    /// Gets or sets a value indicating whether items with the same IMDb, TMDb or TVDb id count
    /// as one title (never shown for each other, shown once in results).
    /// </summary>
    public bool MergeDuplicates { get; set; } = true;

    /// <summary>Gets or sets the minimum score to be shown; lower-scoring slots go to the next provider.</summary>
    public double MinimumScore { get; set; }
}
