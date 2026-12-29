using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Jellyfin.Plugin.Matchmaker.Api;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Plot;
using Jellyfin.Plugin.Matchmaker.Scoring;

namespace Jellyfin.Plugin.Matchmaker;

/// <summary>
/// Remembers what scoring reads from the library and from Meilisearch, so a preview that scores
/// one title several times reads everything once. Use a new instance for each request, and only
/// for one title, type and user.
/// </summary>
public sealed class SimilarityLookups
{
    private readonly object _lock = new();
    private readonly PreviewTimings? _timings;
    private readonly Dictionary<object, Task<IReadOnlyDictionary<Guid, double>?>> _neighbours = [];
    private ItemFeatures? _source;
    private HashSet<Guid>? _allowed;
    private HashSet<Guid>? _played;

    /// <summary>
    /// Initializes a new instance of the <see cref="SimilarityLookups"/> class.
    /// </summary>
    /// <param name="timings">Records how long each read takes, if anyone wants to know.</param>
    public SimilarityLookups(PreviewTimings? timings = null)
    {
        _timings = timings;
    }

    /// <summary>Gets the viewed title's features, reading them on the first call.</summary>
    /// <param name="read">Reads them.</param>
    /// <returns>The features.</returns>
    public ItemFeatures Source(Func<ItemFeatures> read) => Once(ref _source, "credits", read);

    /// <summary>Gets the titles the user may see, reading them on the first call.</summary>
    /// <param name="read">Reads them.</param>
    /// <returns>The ids.</returns>
    public HashSet<Guid> Allowed(Func<HashSet<Guid>> read) => Once(ref _allowed, "access", read);

    /// <summary>Gets the titles the user has watched, reading them on the first call.</summary>
    /// <param name="read">Reads them.</param>
    /// <returns>The ids.</returns>
    public HashSet<Guid> Played(Func<HashSet<Guid>> read) => Once(ref _played, "watched", read);

    /// <summary>
    /// Gets the title's Meilisearch neighbours. Two sets of settings share an answer when they
    /// ask the same index on the same server.
    /// </summary>
    /// <param name="config">The settings.</param>
    /// <param name="channel">Plot or tags.</param>
    /// <param name="ask">Asks Meilisearch.</param>
    /// <returns>The neighbours, or null when there are none to go on.</returns>
    public Task<IReadOnlyDictionary<Guid, double>?> Neighbours(
        PluginConfiguration config,
        EmbeddingChannel channel,
        Func<Task<IReadOnlyDictionary<Guid, double>?>> ask)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(ask);

        // Every setting that decides whether, where and what PlotService.SimilarAsync asks.
        var key = (
            channel.Name,
            PlotService.IsEnabled(config, channel),
            config.PlotUseMeilisearchPlugin,
            config.PlotMeilisearchUrl,
            config.PlotMeilisearchApiKey,
            config.PlotIndexName,
            config.TagsIndexName);
        lock (_lock)
        {
            if (!_neighbours.TryGetValue(key, out var answer))
            {
                answer = _timings is null ? ask() : _timings.TimeAsync("meili-" + channel.Name, ask);
                _neighbours[key] = answer;
            }

            return answer;
        }
    }

    private T Once<T>(ref T? value, string name, Func<T> read)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(read);
        lock (_lock)
        {
            return value ??= _timings is null ? read() : _timings.Time(name, read);
        }
    }
}
