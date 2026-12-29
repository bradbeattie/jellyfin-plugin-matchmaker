using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Plot;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Jellyfin.Plugin.Matchmaker.Sets;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Matchmaker;

/// <summary>
/// Scores the library against one item for one user. Shared by the providers and the settings
/// page preview, so the preview shows exactly what More Like This will.
/// </summary>
public sealed class SimilarityService
{
    private readonly ILibraryManager _libraryManager;
    private readonly LibraryFeatureIndex _index;
    private readonly PlotService _plot;

    /// <summary>
    /// Initializes a new instance of the <see cref="SimilarityService"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="index">The feature index.</param>
    /// <param name="plot">The Meilisearch plot service.</param>
    public SimilarityService(ILibraryManager libraryManager, LibraryFeatureIndex index, PlotService plot)
    {
        _libraryManager = libraryManager;
        _index = index;
        _plot = plot;
    }

    /// <summary>Scores the library against one item.</summary>
    /// <param name="item">The item being viewed.</param>
    /// <param name="kind">The item type to compare against (Movie or Series).</param>
    /// <param name="user">The user, for library access and watched state; null for none.</param>
    /// <param name="excludeIds">Ids already shown by earlier providers.</param>
    /// <param name="limit">How many to return.</param>
    /// <param name="config">The settings (the saved ones, or the preview's).</param>
    /// <param name="explain">Whether to record why each title scored.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="only">Score just these titles against the item, for the preview. The minimum score and the TMDb collection limits don't apply.</param>
    /// <param name="lookups">Shares library and Meilisearch reads between several calls for the same item, type and user.</param>
    /// <param name="explainOnly">Records why for just these titles, when <paramref name="explain"/> is on; null means every title.</param>
    /// <returns>The best matches, best first.</returns>
    public async Task<IReadOnlyList<ScoredItem>> ScoreAsync(
        BaseItem item,
        BaseItemKind kind,
        User? user,
        IReadOnlyList<Guid> excludeIds,
        int limit,
        PluginConfiguration config,
        bool explain,
        CancellationToken cancellationToken,
        IReadOnlySet<Guid>? only = null,
        SimilarityLookups? lookups = null,
        IReadOnlySet<Guid>? explainOnly = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(excludeIds);
        ArgumentNullException.ThrowIfNull(config);

        lookups ??= new SimilarityLookups();
        var weights = SimilarityWeights.FromConfiguration(config);
        if (only is not null)
        {
            weights.MinimumScore = 0;
            weights.CollectionLimit = null;
            weights.OtherCollectionLimit = null;
        }

        var index = await _index.GetAsync(kind, cancellationToken).ConfigureAwait(false);

        // Read the viewed item live, so a title added since the last rebuild still gets results.
        var source = lookups.Source(() => _index.GetFeatures(item));

        var request = new ScoreRequest
        {
            Limit = limit,
            Exclude = excludeIds.Count > 0 ? excludeIds.ToHashSet() : null,
            Explain = explain,
            ExplainOnly = explainOnly ?? only
        };

        if (user is not null)
        {
            request.IsAllowed = lookups.Allowed(() => AllowedIds(kind, user)).Contains;
            request.Played = weights.WatchedPenalty > 0 ? lookups.Played(() => PlayedIds(kind, user)) : null;
        }

        if (only is not null)
        {
            var allowedSoFar = request.IsAllowed;
            request.IsAllowed = id => only.Contains(id) && (allowedSoFar is null || allowedSoFar(id));
        }

        await AddSetsAndNeighboursAsync(item, kind, source, request, weights, config, lookups, cancellationToken).ConfigureAwait(false);
        return index.Score(source, request, weights);
    }

    /// <summary>
    /// Scores the library against several items at once for one user, for the Suggestions tab.
    /// The user's library access and watched titles are read once for the whole batch, and
    /// watched titles lose the Suggestions watched penalty instead of the usual one.
    /// </summary>
    /// <param name="items">The items to find matches for.</param>
    /// <param name="kind">The item type to compare against (Movie or Series).</param>
    /// <param name="user">The user, for library access and watched state; null for none.</param>
    /// <param name="excludeIds">Ids never to return.</param>
    /// <param name="limit">How many to return per item.</param>
    /// <param name="config">The settings.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The best matches for each item, best first, keyed by item id.</returns>
    public async Task<Dictionary<Guid, IReadOnlyList<ScoredItem>>> ScoreBatchAsync(
        IReadOnlyList<BaseItem> items,
        BaseItemKind kind,
        User? user,
        IReadOnlyList<Guid> excludeIds,
        int limit,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(excludeIds);
        ArgumentNullException.ThrowIfNull(config);

        var results = new Dictionary<Guid, IReadOnlyList<ScoredItem>>();
        if (items.Count == 0)
        {
            return results;
        }

        var weights = SimilarityWeights.FromConfiguration(config, suggestions: true);
        var index = await _index.GetAsync(kind, cancellationToken).ConfigureAwait(false);
        var allowed = user is null ? null : AllowedIds(kind, user);
        var played = user is not null && weights.WatchedPenalty > 0 ? PlayedIds(kind, user) : null;
        var exclude = excludeIds.Count > 0 ? excludeIds.ToHashSet() : null;

        // Jellyfin loads IMDb, TMDb and TVDb ids only when a request asks for them, and the
        // Suggestions tab doesn't. Without them a source matches no sets, no TMDb collection and
        // none of its own copies, so reload the sources with them.
        var distinct = items.DistinctBy(i => i.Id).ToList();
        var withIds = _libraryManager.GetItemList(new InternalItemsQuery
        {
            ItemIds = [.. distinct.Select(i => i.Id)],
            DtoOptions = LibraryFeatureIndex.LeanOptions()
        }).ToDictionary(i => i.Id);

        // Each source asks Meilisearch its own questions; run them side by side. The index is
        // immutable, so scoring in parallel is safe.
        var scored = await Task.WhenAll(distinct.Select(loaded => withIds.GetValueOrDefault(loaded.Id) ?? loaded).Select(async item =>
        {
            var source = _index.GetFeatures(item);
            var request = new ScoreRequest
            {
                Limit = limit,
                Exclude = exclude,
                IsAllowed = allowed is null ? null : allowed.Contains,
                Played = played
            };

            await AddSetsAndNeighboursAsync(item, kind, source, request, weights, config, new SimilarityLookups(), cancellationToken).ConfigureAwait(false);
            return (item.Id, Results: index.Score(source, request, weights));
        })).ConfigureAwait(false);

        foreach (var (id, matches) in scored)
        {
            results[id] = matches;
        }

        return results;
    }

    /// <summary>
    /// The titles a user may see: allowed libraries, parental rating limit and blocked tags, the
    /// same filtering the library views use.
    /// </summary>
    private HashSet<Guid> AllowedIds(BaseItemKind kind, User user)
        => _libraryManager.GetItemIds(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [kind],
            IsVirtualItem = false
        }).ToHashSet();

    /// <summary>The titles a user has watched. For series, that means every episode has been played.</summary>
    private HashSet<Guid> PlayedIds(BaseItemKind kind, User user)
        => _libraryManager.GetItemIds(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [kind],
            IsVirtualItem = false,
            IsPlayed = true
        }).ToHashSet();

    /// <summary>Adds the item's set members and its Meilisearch plot and tag neighbours to a request.</summary>
    private async Task AddSetsAndNeighboursAsync(
        BaseItem item,
        BaseItemKind kind,
        ItemFeatures source,
        ScoreRequest request,
        SimilarityWeights weights,
        PluginConfiguration config,
        SimilarityLookups lookups,
        CancellationToken cancellationToken)
    {
        if (config.UseSets)
        {
            var sets = Plugin.Instance?.SetsFor(config.Sets) ?? FilmSetIndex.Parse(config.Sets);
            request.SetMembers = sets.MembersFor(source.ExternalIds, kind == BaseItemKind.Series);
        }

        // The two Meilisearch questions run side by side.
        var plot = weights.Plot > 0 ? lookups.Neighbours(config, EmbeddingChannel.Plot, () => _plot.SimilarAsync(item.Id, kind, config, EmbeddingChannel.Plot, cancellationToken)) : null;
        var tags = weights.SimilarTags > 0 ? lookups.Neighbours(config, EmbeddingChannel.Tags, () => _plot.SimilarAsync(item.Id, kind, config, EmbeddingChannel.Tags, cancellationToken)) : null;
        if (plot is not null)
        {
            request.Plot = await plot.ConfigureAwait(false);
        }

        if (tags is not null)
        {
            request.SimilarTags = await tags.ConfigureAwait(false);
        }
    }
}
