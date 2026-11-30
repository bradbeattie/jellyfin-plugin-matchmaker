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

/// <summary>Matchmaker for movies.</summary>
public sealed class MovieMatchmakerProvider : MatchmakerProvider<Movie>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MovieMatchmakerProvider"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="similarity">The shared scoring service.</param>
    /// <param name="logger">The logger.</param>
    public MovieMatchmakerProvider(ILibraryManager libraryManager, SimilarityService similarity, ILogger<MovieMatchmakerProvider> logger)
        : base(libraryManager, similarity, logger)
    {
    }

    /// <inheritdoc />
    protected override BaseItemKind Kind => BaseItemKind.Movie;

    /// <inheritdoc />
    protected override bool IsEnabled(PluginConfiguration config) => config.EnableMovies;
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
