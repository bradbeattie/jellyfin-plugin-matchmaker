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
    /// <param name="only">Score just this one title against the item (the preview's comparison); the minimum score doesn't apply.</param>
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
        Guid? only = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(excludeIds);
        ArgumentNullException.ThrowIfNull(config);

        var weights = SimilarityWeights.FromConfiguration(config);
        if (only is not null)
        {
            weights.MinimumScore = 0;
        }

        var index = await _index.GetAsync(kind, cancellationToken).ConfigureAwait(false);

        // Read the viewed item live, so a title added since the last rebuild still gets results.
        var source = _index.GetFeatures(item);

        var request = new ScoreRequest
        {
            Limit = limit,
            Exclude = excludeIds.Count > 0 ? excludeIds.ToHashSet() : null,
            Explain = explain
        };

        if (user is not null)
        {
            // The same per-user filtering the library views use: allowed libraries, parental
            // rating limit and blocked tags.
            var allowed = _libraryManager.GetItemIds(new InternalItemsQuery(user)
            {
                IncludeItemTypes = [kind],
                IsVirtualItem = false
            }).ToHashSet();
            request.IsAllowed = allowed.Contains;

            if (weights.WatchedPenalty > 0)
            {
                // For series, "played" means every episode has been watched.
                request.Played = _libraryManager.GetItemIds(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = [kind],
                    IsVirtualItem = false,
                    IsPlayed = true
                }).ToHashSet();
            }
        }

        if (config.UseSets)
        {
            var sets = Plugin.Instance?.SetsFor(config.Sets) ?? FilmSetIndex.Parse(config.Sets);
            request.SetMembers = sets.MembersFor(source.ExternalIds, kind == BaseItemKind.Series);
        }

        if (only is { } onlyId)
        {
            var allowedSoFar = request.IsAllowed;
            request.IsAllowed = id => id == onlyId && (allowedSoFar is null || allowedSoFar(id));
        }

        // The two Meilisearch questions run side by side.
        var plot = weights.Plot > 0 ? _plot.SimilarAsync(item.Id, kind, config, EmbeddingChannel.Plot, cancellationToken) : null;
        var tags = weights.SimilarTags > 0 ? _plot.SimilarAsync(item.Id, kind, config, EmbeddingChannel.Tags, cancellationToken) : null;
        if (plot is not null)
        {
            request.Plot = await plot.ConfigureAwait(false);
        }

        if (tags is not null)
        {
            request.SimilarTags = await tags.ConfigureAwait(false);
        }

        return index.Score(source, request, weights);
    }
}
