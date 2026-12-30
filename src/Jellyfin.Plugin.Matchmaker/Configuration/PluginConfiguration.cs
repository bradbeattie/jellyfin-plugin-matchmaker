using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Matchmaker.Configuration;

/// <summary>
/// Matchmaker configuration. Weights are points per shared person or TMDb collection, and points
/// for an exact match of genres, tags, studios, your collections, language and country; only their
/// sizes relative to each other matter.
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

    /// <summary>
    /// Gets or sets a value indicating whether Jellyfin's web client shows why each title is in
    /// More Like This.
    /// </summary>
    public bool ShowReasons { get; set; } = true;

    /// <summary>
    /// Gets or sets the points, added or taken away, that a reason must exceed to be listed when
    /// pointing at a title in More Like This. The settings page's preview fades the other lines.
    /// </summary>
    public double ReasonThreshold { get; set; } = 2;

    /// <summary>
    /// Gets or sets a value indicating whether pointing at a manual match in More Like This names
    /// the set. The name is then visible to every user.
    /// </summary>
    public bool ShowSetNames { get; set; }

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
    /// Gets or sets the "Tag importance" list, comma- or line-separated. A tag on its own counts for
    /// nothing: not in exact tag matching, and not in the Meilisearch tags embedding. "tag = 0.3"
    /// scales the tag's weight in exact tag matching instead. Starts with TMDb keywords about how a
    /// film was made or released (such as "*stinger" and "based on *"), all ignored. The name is kept
    /// from when this was the "Tags to ignore" list, so saved lists carry over.
    /// </summary>
    public string IgnoredTags { get; set; } = Plot.TagText.DefaultIgnored;

    /// <summary>
    /// Gets or sets how much TMDb's mood keywords (such as "hopeful" or "ominous") count when the
    /// "Tag importance" list doesn't name them: 1 counts them like any tag, 0 ignores them.
    /// </summary>
    public double MoodImportance { get; set; } = Plot.TagText.DefaultMoodImportance;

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

    /// <summary>
    /// Gets or sets the points for two titles whose genre lists match exactly. A partial match earns a
    /// share that grows with how much of the two lists is shared, rare values counting most.
    /// </summary>
    public double GenreWeight { get; set; } = 3;

    /// <summary>Gets or sets a value indicating whether to use shared tags.</summary>
    public bool UseTags { get; set; } = true;

    /// <summary>
    /// Gets or sets the points for two titles whose tag lists match exactly. A partial match earns a
    /// share that grows with how much of the two lists is shared, rare values counting most.
    /// </summary>
    public double TagWeight { get; set; } = 30;

    /// <summary>Gets or sets a value indicating whether to use shared studios and networks.</summary>
    public bool UseStudios { get; set; } = true;

    /// <summary>
    /// Gets or sets the points for two titles whose studio and network lists match exactly. A partial match earns a
    /// share that grows with how much of the two lists is shared, rare values counting most.
    /// </summary>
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
    /// Gets or sets the points for two titles whose lists of your own collections (collections Jellyfin made from TMDb count as <see cref="CollectionWeight"/> instead) match exactly. A partial match earns a
    /// share that grows with how much of the two lists is shared, rare values counting most.
    /// </summary>
    public double MyCollectionWeight { get; set; } = 2;

    /// <summary>Gets or sets a value indicating whether to use the same original language.</summary>
    public bool UseLanguage { get; set; } = true;

    /// <summary>
    /// Gets or sets the points for two titles whose original languages. Only added to titles that already share something else match exactly. A partial match earns a
    /// share that grows with how much of the two lists is shared, rare values counting most.
    /// </summary>
    public double LanguageWeight { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether to use production countries.</summary>
    public bool UseCountry { get; set; } = true;

    /// <summary>
    /// Gets or sets the points for two titles whose production country lists. Only added to titles that already share something else match exactly. A partial match earns a
    /// share that grows with how much of the two lists is shared, rare values counting most.
    /// </summary>
    public double CountryWeight { get; set; } = 1;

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
    public int SuggestionsWatchedPenaltyPercent { get; set; } = 90;

    /// <summary>
    /// Gets or sets a value indicating whether items with the same IMDb, TMDb or TVDb id count
    /// as one title (never shown for each other, shown once in results).
    /// </summary>
    public bool MergeDuplicates { get; set; } = true;

    /// <summary>Gets or sets the minimum score to be shown; lower-scoring slots go to the next provider.</summary>
    public double MinimumScore { get; set; }
}
