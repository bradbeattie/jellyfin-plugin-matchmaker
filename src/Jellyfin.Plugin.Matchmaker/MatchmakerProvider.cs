using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Matchmaker;

/// <summary>
/// Shared logic for the movie and series providers.
/// </summary>
/// <remarks>
/// A local provider: it returns library items itself, so it can score on anything the library
/// knows (people, tags, year, rating) rather than only on external ids. Local providers can't be
/// switched off in library settings; only their order matters. Use the plugin settings to turn
/// scoring off per type, which hands the slots to the next provider.
/// </remarks>
/// <typeparam name="T">Movie or Series.</typeparam>
public abstract class MatchmakerProvider<T> : ILocalSimilarItemsProvider<T>
    where T : BaseItem
{
    /// <summary>The name shown in library settings.</summary>
    public const string ProviderName = "Matchmaker";

    private readonly ILibraryManager _libraryManager;
    private readonly SimilarityService _similarity;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MatchmakerProvider{T}"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="similarity">The shared scoring service.</param>
    /// <param name="logger">The logger.</param>
    protected MatchmakerProvider(ILibraryManager libraryManager, SimilarityService similarity, ILogger logger)
    {
        _libraryManager = libraryManager;
        _similarity = similarity;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => ProviderName;

    /// <inheritdoc />
    public MetadataPluginType Type => MetadataPluginType.LocalSimilarityProvider;

    /// <summary>Gets the item kind this provider indexes.</summary>
    protected abstract BaseItemKind Kind { get; }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BaseItem>> GetSimilarItemsAsync(T item, SimilarItemsQuery query, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (ProviderSuppression.IsSuppressed || !IsEnabled(config))
        {
            return [];
        }

        var limit = query.Limit ?? 50;
        var scored = await _similarity.ScoreAsync(item, Kind, query.User, query.ExcludeItemIds, limit, config, false, cancellationToken)
            .ConfigureAwait(false);
        if (scored.Count == 0)
        {
            _logger.LogDebug("Matchmaker: nothing similar to \"{Name}\" ({Id})", item.Name, item.Id);
            return [];
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery(query.User)
        {
            ItemIds = [.. scored.Select(s => s.Id)],
            DtoOptions = query.DtoOptions ?? new DtoOptions()
        }).ToDictionary(i => i.Id);

        var ordered = scored
            .Where(s => items.ContainsKey(s.Id))
            .Select(s => items[s.Id])
            .ToList();

        _logger.LogDebug(
            "Matchmaker: {Count} result(s) for \"{Name}\" ({Id}), {Sets} from sets; top score {Top:F1}",
            ordered.Count,
            item.Name,
            item.Id,
            scored.Count(s => s.Sets is not null),
            scored[0].Score);
        return ordered;
    }

    /// <summary>Gets a value indicating whether scoring is switched on for this type.</summary>
    /// <param name="config">The configuration.</param>
    /// <returns>True when enabled.</returns>
    protected abstract bool IsEnabled(PluginConfiguration config);
}

/// <summary>
/// Matchmaker for movies. Also answers Jellyfin's batch requests, which fill the "Because you
/// watched" and "Because you like" rows of a movie library's Suggestions tab.
/// </summary>
/// <remarks>
/// Jellyfin uses only the first batch provider it finds, and plugins are found before the
/// server's own providers, so this one is asked first. Whatever it can't answer (trailers, titles
/// with no matches, or everything when switched off) goes to the next batch provider, normally
/// Jellyfin's own "Local Genre/Tag", so no row goes missing.
/// </remarks>
public sealed class MovieMatchmakerProvider : MatchmakerProvider<Movie>, IBatchLocalSimilarItemsProvider
{
    /// <summary>The most source titles scored in one batch; Jellyfin asks for far fewer.</summary>
    private const int MaxBatchSources = 50;

    private readonly ILibraryManager _libraryManager;
    private readonly SimilarityService _similarity;
    private readonly ISimilarItemsManager _similarItemsManager;
    private readonly ILogger<MovieMatchmakerProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MovieMatchmakerProvider"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="similarity">The shared scoring service.</param>
    /// <param name="similarItemsManager">Jellyfin's similar-items manager, to find the batch provider to hand over to.</param>
    /// <param name="logger">The logger.</param>
    public MovieMatchmakerProvider(
        ILibraryManager libraryManager,
        SimilarityService similarity,
        ISimilarItemsManager similarItemsManager,
        ILogger<MovieMatchmakerProvider> logger)
        : base(libraryManager, similarity, logger)
    {
        _libraryManager = libraryManager;
        _similarity = similarity;
        _similarItemsManager = similarItemsManager;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override BaseItemKind Kind => BaseItemKind.Movie;

    /// <inheritdoc />
    public async Task<Dictionary<Guid, IReadOnlyList<BaseItem>>> GetBatchSimilarItemsAsync(
        IReadOnlyList<BaseItem> sourceItems,
        SimilarItemsQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceItems);
        ArgumentNullException.ThrowIfNull(query);

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var active = !ProviderSuppression.IsSuppressed && config.EnableMovies && config.EnableSuggestions;
        var mine = active
            ? sourceItems.OfType<Movie>().DistinctBy(m => m.Id).Take(MaxBatchSources).ToList()
            : [];

        var result = new Dictionary<Guid, IReadOnlyList<BaseItem>>();
        if (mine.Count > 0)
        {
            var limit = query.Limit ?? 50;
            var scored = await _similarity.ScoreBatchAsync(mine, BaseItemKind.Movie, query.User, query.ExcludeItemIds, limit, config, cancellationToken)
                .ConfigureAwait(false);

            // One load for every title in every row.
            var ids = scored.Values.SelectMany(list => list.Select(s => s.Id)).Distinct().ToArray();
            var items = ids.Length == 0
                ? new Dictionary<Guid, BaseItem>()
                : _libraryManager.GetItemList(new InternalItemsQuery(query.User)
                {
                    ItemIds = ids,
                    DtoOptions = query.DtoOptions ?? new DtoOptions()
                }).ToDictionary(i => i.Id);

            foreach (var (sourceId, list) in scored)
            {
                var row = list.Where(s => items.ContainsKey(s.Id)).Select(s => items[s.Id]).ToList();
                if (row.Count > 0)
                {
                    result[sourceId] = row;
                }
            }
        }

        // Hand everything else to the next batch provider.
        var rest = sourceItems.Where(i => !result.ContainsKey(i.Id)).ToList();
        if (rest.Count > 0 && Fallback() is { } fallback)
        {
            var handedOver = await fallback.GetBatchSimilarItemsAsync(rest, query, cancellationToken).ConfigureAwait(false);
            foreach (var (sourceId, row) in handedOver)
            {
                result.TryAdd(sourceId, row);
            }
        }

        // Once per Suggestions tab load, so it's logged where people will see it.
        _logger.LogInformation(
            "Matchmaker: Suggestions for {Sources} title(s). From Matchmaker: {Mine}. Handed to Jellyfin's own provider: {Rest}",
            sourceItems.Count,
            sourceItems.Count - rest.Count == 0 ? "none" : string.Join(", ", sourceItems.Where(i => !rest.Contains(i)).Select(i => i.Name)),
            rest.Count == 0 ? "none" : string.Join(", ", rest.Select(i => i.Name)));
        return result;
    }

    /// <inheritdoc />
    protected override bool IsEnabled(PluginConfiguration config) => config.EnableMovies;

    /// <summary>The batch provider Jellyfin would use without this plugin, if any.</summary>
    private IBatchLocalSimilarItemsProvider? Fallback()
        => _similarItemsManager.GetSimilarItemsProviders<Movie>()
            .Concat(_similarItemsManager.GetSimilarItemsProviders<Trailer>())
            .OfType<IBatchLocalSimilarItemsProvider>()
            .FirstOrDefault(p => p is not MovieMatchmakerProvider);
}

/// <summary>Matchmaker for series.</summary>
public sealed class SeriesMatchmakerProvider : MatchmakerProvider<Series>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SeriesMatchmakerProvider"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="similarity">The shared scoring service.</param>
    /// <param name="logger">The logger.</param>
    public SeriesMatchmakerProvider(ILibraryManager libraryManager, SimilarityService similarity, ILogger<SeriesMatchmakerProvider> logger)
        : base(libraryManager, similarity, logger)
    {
    }

    /// <inheritdoc />
    protected override BaseItemKind Kind => BaseItemKind.Series;

    /// <inheritdoc />
    protected override bool IsEnabled(PluginConfiguration config) => config.EnableSeries;
}
