using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Matchmaker.Plot;

/// <summary>Where the indexes live and how to reach them.</summary>
/// <param name="Url">The Meilisearch address.</param>
/// <param name="ApiKey">The API key.</param>
/// <param name="Index">The plot index uid.</param>
/// <param name="TagsIndex">The tags index uid.</param>
/// <param name="Model">The Hugging Face model for plots.</param>
/// <param name="TagsModel">The Hugging Face model for tags.</param>
/// <param name="Source">Where the address came from, for the settings page.</param>
public sealed record PlotConnection(Uri Url, string? ApiKey, string Index, string TagsIndex, string Model, string TagsModel, string Source)
{
    /// <summary>The index for a channel.</summary>
    /// <param name="channel">The channel.</param>
    /// <returns>The index uid.</returns>
    public string IndexFor(EmbeddingChannel channel)
        => channel == EmbeddingChannel.Tags ? TagsIndex : Index;

    /// <summary>The model for a channel.</summary>
    /// <param name="channel">The channel.</param>
    /// <returns>The Hugging Face model.</returns>
    public string ModelFor(EmbeddingChannel channel)
        => channel == EmbeddingChannel.Tags ? TagsModel : Model;
}

/// <summary>One index's progress, for the settings page.</summary>
public sealed class EmbeddingIndexStatus
{
    /// <summary>Gets or sets what it holds ("plot" or "tags").</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the index uid.</summary>
    public string Index { get; set; } = string.Empty;

    /// <summary>Gets or sets the Hugging Face model this index embeds with, from the saved settings.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the model Meilisearch actually has for this index, or null when it has none
    /// yet. It differs from <see cref="Model"/> until a sync applies a changed model.
    /// </summary>
    public string? MeilisearchModel { get; set; }

    /// <summary>Gets or sets a value indicating whether this signal is switched on.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets documents in the index, or null when it doesn't exist yet.</summary>
    public long? Documents { get; set; }

    /// <summary>Gets or sets documents with an embedding, when Meilisearch reports it.</summary>
    public long? Embedded { get; set; }

    /// <summary>Gets or sets a value indicating whether Meilisearch is still processing.</summary>
    public bool IsIndexing { get; set; }

    /// <summary>Gets or sets the live progress of the batch Meilisearch is working on for this index.</summary>
    public BatchProgress? Progress { get; set; }

    /// <summary>Gets or sets this index's tasks still waiting or running in Meilisearch.</summary>
    public long? QueuedTasks { get; set; }

    /// <summary>Gets or sets what the last sync did.</summary>
    public string? LastSync { get; set; }
}

/// <summary>What the settings page shows about the Meilisearch indexes.</summary>
public sealed class PlotStatus
{
    /// <summary>Gets or sets a value indicating whether plot or tag similarity is switched on.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets where the connection comes from.</summary>
    public string? Source { get; set; }

    /// <summary>Gets or sets the Meilisearch address.</summary>
    public string? Url { get; set; }

    /// <summary>Gets or sets the plot model. Each entry in <see cref="Indexes"/> names its own model.</summary>
    public string? Model { get; set; }

    /// <summary>Gets or sets all tasks still waiting or running in Meilisearch, across every index.</summary>
    public long? QueuedTasks { get; set; }

    /// <summary>Gets or sets each index's progress.</summary>
    public IReadOnlyList<EmbeddingIndexStatus> Indexes { get; set; } = [];

    /// <summary>Gets or sets when the last sync finished.</summary>
    public DateTime? LastSync { get; set; }

    /// <summary>Gets or sets the last problem, if any.</summary>
    public string? Problem { get; set; }
}

/// <summary>
/// Plot and tag similarity through Meilisearch. Each kind of text lives in its own small index
/// with its own embedder; the plugin keeps them in step with the library (sending only what
/// changed) and asks Meilisearch for each title's nearest neighbours. Meilisearch embeds the
/// text itself with a Hugging Face model.
/// </summary>
public sealed class PlotService : IDisposable
{
    /// <summary>The Meilisearch plugin, whose connection settings are reused.</summary>
    public static readonly Guid MeilisearchPluginId = Guid.Parse("974395db-b31d-46a2-bc86-ef9aa5ac04dd");

    private static readonly EmbeddingChannel[] _channels = [EmbeddingChannel.Plot, EmbeddingChannel.Tags];
    private static readonly TimeSpan _queryTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _syncTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _backOff = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions _stateJson = new() { WriteIndented = false };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IPluginManager _pluginManager;
    private readonly ILogger<PlotService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly object _statusLock = new();
    private readonly Dictionary<string, string> _lastSyncSummary = [];

    private DateTime _pausedUntil = DateTime.MinValue;
    private DateTime? _lastSync;
    private string? _lastProblem;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlotService"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="pluginManager">The plugin manager.</param>
    /// <param name="logger">The logger.</param>
    public PlotService(IHttpClientFactory httpClientFactory, IPluginManager pluginManager, ILogger<PlotService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _pluginManager = pluginManager;
        _logger = logger;
    }

    /// <summary>Whether a channel is switched on in the settings.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="channel">The channel.</param>
    /// <returns>True if on.</returns>
    public static bool IsEnabled(PluginConfiguration config, EmbeddingChannel channel)
    {
        ArgumentNullException.ThrowIfNull(config);
        return channel == EmbeddingChannel.Tags ? config.UseSimilarTags : config.UsePlot;
    }

    /// <summary>
    /// The models each index embeds with. An empty plot model means the default, and an empty
    /// tags model means the plot model.
    /// </summary>
    /// <param name="config">The settings.</param>
    /// <returns>The plot and tags models.</returns>
    public static (string Plot, string Tags) Models(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var plot = string.IsNullOrWhiteSpace(config.PlotModel) ? "Alibaba-NLP/gte-modernbert-base" : config.PlotModel.Trim();
        var tags = string.IsNullOrWhiteSpace(config.TagsModel) ? plot : config.TagsModel.Trim();
        return (plot, tags);
    }

    /// <summary>
    /// Everything in the settings that decides what the indexes hold and how they're embedded.
    /// When it changes, a sync is needed to bring Meilisearch in step.
    /// </summary>
    /// <param name="config">The settings.</param>
    /// <returns>A value that changes whenever any of those settings does.</returns>
    public static string SyncSettingsKey(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var (plot, tags) = Models(config);
        return string.Join(
            "\u001f",
            config.UsePlot,
            config.UseSimilarTags,
            config.PlotUseMeilisearchPlugin,
            config.PlotMeilisearchUrl?.Trim(),
            config.PlotMeilisearchApiKey,
            config.PlotIndexName?.Trim(),
            config.TagsIndexName?.Trim(),
            plot,
            tags,
            string.Join(",", TagText.Ignored(config).Order(StringComparer.OrdinalIgnoreCase)),
            TagText.MoodImportanceOf(config) == 0); // at 0, the mood keywords leave the tags text too
    }

    /// <summary>
    /// Finds the Meilisearch connection: the Meilisearch plugin's own settings, or the address
    /// entered on this plugin's settings page.
    /// </summary>
    /// <param name="config">This plugin's settings.</param>
    /// <param name="problem">Why there's no connection, when there isn't.</param>
    /// <returns>The connection, or null.</returns>
    public PlotConnection? ResolveConnection(PluginConfiguration config, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(config);

        string? url;
        string? apiKey;
        string source;
        if (config.PlotUseMeilisearchPlugin)
        {
            source = "Meilisearch plugin";
            var plugin = _pluginManager.GetPlugin(MeilisearchPluginId);
            if (plugin?.Instance is not IHasPluginConfiguration hasConfig)
            {
                problem = "The Meilisearch plugin isn't installed or isn't running.";
                return null;
            }

            // Its settings type lives in that plugin's own assembly, so read the two values by name.
            var settings = hasConfig.Configuration;
            url = settings.GetType().GetProperty("Url")?.GetValue(settings) as string;
            apiKey = settings.GetType().GetProperty("ApiKey")?.GetValue(settings) as string;
        }
        else
        {
            source = "this plugin's settings";
            url = config.PlotMeilisearchUrl;
            apiKey = config.PlotMeilisearchApiKey;
        }

        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            problem = $"No valid Meilisearch address in {source}.";
            return null;
        }

        var index = string.IsNullOrWhiteSpace(config.PlotIndexName) ? "jellyfin-similarity-plot" : config.PlotIndexName.Trim();
        var tagsIndex = string.IsNullOrWhiteSpace(config.TagsIndexName) ? index + "-tags" : config.TagsIndexName.Trim();
        if (string.Equals(index, tagsIndex, StringComparison.Ordinal))
        {
            problem = "The plot and tags indexes need different names: each holds its own embeddings.";
            return null;
        }

        var (model, tagsModel) = Models(config);
        problem = null;
        return new PlotConnection(uri, apiKey, index, tagsIndex, model, tagsModel, source);
    }

    /// <summary>
    /// Asks Meilisearch for the titles whose text (plot or tags) is closest to an item's. Gives
    /// up quickly, and pauses for a minute after a connection failure, so a slow or missing
    /// Meilisearch never holds up More Like This.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="kind">Movie or Series.</param>
    /// <param name="config">The settings to use.</param>
    /// <param name="channel">Plot or tags.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Each neighbour's share (0–1), or null when there's nothing to go on.</returns>
    public async Task<IReadOnlyDictionary<Guid, double>?> SimilarAsync(
        Guid itemId,
        BaseItemKind kind,
        PluginConfiguration config,
        EmbeddingChannel channel,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(channel);
        if (!IsEnabled(config, channel) || DateTime.UtcNow < _pausedUntil)
        {
            return null;
        }

        var connection = ResolveConnection(config, out var problem);
        if (connection is null)
        {
            Note(problem);
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_queryTimeout);
        try
        {
            var hits = await Client(connection, channel)
                .SimilarAsync(itemId.ToString("N"), kind.ToString(), PlotScores.Neighbours, timeout.Token, channel.Name)
                .ConfigureAwait(false);
            var result = new Dictionary<Guid, double>();
            foreach (var (id, share) in PlotScores.Rescale(hits))
            {
                if (Guid.TryParse(id, out var guid))
                {
                    result[guid] = share;
                }
            }

            return result;
        }
        catch (MeiliException e) when (e.IsDataProblem)
        {
            // Not embedded yet, or no text of this kind: just no signal for this title.
            _logger.LogDebug("Matchmaker: no {Channel} neighbours for {Id}: {Message}", channel.Name, itemId, e.Message);
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or MeiliException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Pause(e.Message);
            return null;
        }
    }

    /// <summary>Finds the pairs of films with the closest descriptions, across the whole library.</summary>
    /// <param name="films">The index of every film.</param>
    /// <param name="only">The films to look at, or null for all of them.</param>
    /// <param name="describe">Gets a film's description.</param>
    /// <param name="count">How many pairs to return.</param>
    /// <param name="config">The settings to use.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The best pairs so far, as they're found.</returns>
    /// <exception cref="InvalidOperationException">There's no Meilisearch connection.</exception>
    public IAsyncEnumerable<PlotPairProgress> SimilarPlotsAsync(FeatureIndex films, IReadOnlySet<Guid>? only, Func<Guid, string?> describe, int count, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var connection = ResolveConnection(config, out var problem) ?? throw new InvalidOperationException(problem);
        return Curiosities.SimilarPlotsAsync(Client(connection, EmbeddingChannel.Plot), films, only, describe, count, cancellationToken);
    }

    /// <summary>Starts a background sync of one type's titles, for each channel that's on.</summary>
    /// <param name="kind">Movie or Series.</param>
    /// <param name="documents">The titles.</param>
    public void QueueSync(BaseItemKind kind, IReadOnlyList<PlotDocument> documents)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !_channels.Any(c => IsEnabled(config, c)))
        {
            return;
        }

        // No Meilisearch set up (a server without the Meilisearch plugin, say): nothing to keep
        // in step, and nothing worth a warning on every index rebuild.
        if (ResolveConnection(config, out var problem) is null)
        {
            _logger.LogDebug("Matchmaker: skipping the Meilisearch sync: {Problem}", problem);
            return;
        }

        _ = Task.Run(async () =>
        {
            foreach (var channel in _channels.Where(c => IsEnabled(config, c)))
            {
                try
                {
                    await SyncAsync(kind, documents, config, channel, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger.LogWarning("Matchmaker: {Channel} sync for {Kind} failed: {Message}", channel.Name, kind, e.Message);
                }
            }
        });
    }

    /// <summary>Syncs one type's titles to every channel that's switched on.</summary>
    /// <param name="kind">Movie or Series.</param>
    /// <param name="documents">The titles.</param>
    /// <param name="config">The settings.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A summary per channel.</returns>
    public async Task<IReadOnlyList<string>> SyncEnabledAsync(BaseItemKind kind, IReadOnlyList<PlotDocument> documents, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var summaries = new List<string>();
        foreach (var channel in _channels.Where(c => IsEnabled(config, c)))
        {
            var (plan, settingsChanged) = await SyncAsync(kind, documents, config, channel, cancellationToken).ConfigureAwait(false);
            summaries.Add($"{channel.Name} {kind}: {plan.Upsert.Count} sent, {plan.Delete.Count} removed"
                + (settingsChanged ? $", embedder updated to {ResolveConnection(config, out _)?.ModelFor(channel)}, so Meilisearch embeds every {channel.Name} again" : string.Empty));
        }

        return summaries;
    }

    /// <summary>
    /// Brings one channel's index in step with one type's titles: creates the index and embedder
    /// if needed, then sends only new, changed and removed titles.
    /// </summary>
    /// <param name="kind">Movie or Series.</param>
    /// <param name="documents">The titles.</param>
    /// <param name="config">The settings.</param>
    /// <param name="channel">Plot or tags.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was sent, and whether the embedder settings changed (which makes Meilisearch embed everything again).</returns>
    public async Task<(PlotSyncPlan Plan, bool SettingsChanged)> SyncAsync(
        BaseItemKind kind,
        IReadOnlyList<PlotDocument> documents,
        PluginConfiguration config,
        EmbeddingChannel channel,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(channel);

        var connection = ResolveConnection(config, out var problem)
            ?? throw new InvalidOperationException(problem);

        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_syncTimeout);

            var index = connection.IndexFor(channel);
            var target = connection.Url.AbsoluteUri + "|" + index;
            var (plan, settingsChanged, state) = await PlotSyncRunner.RunAsync(
                Client(connection, channel), LoadState(channel), target, connection.ModelFor(channel), kind.ToString(), documents, timeout.Token, channel).ConfigureAwait(false);
            SaveState(channel, state);

            var summary = $"{kind}: {plan.Upsert.Count} sent, {plan.Delete.Count} removed"
                + (settingsChanged ? ", embedder settings updated" : string.Empty);
            lock (_statusLock)
            {
                _lastSync = DateTime.UtcNow;
                _lastSyncSummary[channel.Name + kind] = summary;
                _lastProblem = null;
            }

            if (plan.Upsert.Count > 0 || plan.Delete.Count > 0 || settingsChanged)
            {
                _logger.LogInformation("Matchmaker: {Channel} index {Index} synced ({Summary})", channel.Name, index, summary);
            }

            return (plan, settingsChanged);
        }
        catch (Exception e)
        {
            Note(e.Message);
            throw;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Reports the connection and each index's progress, for the settings page.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The status.</returns>
    public async Task<PlotStatus> StatusAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);

        var status = new PlotStatus { Enabled = _channels.Any(c => IsEnabled(config, c)) };
        Dictionary<string, string> summaries;
        lock (_statusLock)
        {
            status.LastSync = _lastSync;
            status.Problem = _lastProblem;
            summaries = new Dictionary<string, string>(_lastSyncSummary);
        }

        var connection = ResolveConnection(config, out var problem);
        if (connection is null)
        {
            status.Problem = problem;
            return status;
        }

        status.Source = connection.Source;
        status.Url = connection.Url.AbsoluteUri;
        status.Model = connection.Model;

        var indexes = new List<EmbeddingIndexStatus>();
        foreach (var channel in _channels)
        {
            var entry = new EmbeddingIndexStatus
            {
                Name = channel.Name,
                Index = connection.IndexFor(channel),
                Model = connection.ModelFor(channel),
                Enabled = IsEnabled(config, channel),
                LastSync = string.Join("; ", summaries.Where(s => s.Key.StartsWith(channel.Name, StringComparison.Ordinal)).Select(s => s.Value))
            };

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var client = Client(connection, channel);
                entry.QueuedTasks = await client.QueuedTasksAsync(true, timeout.Token).ConfigureAwait(false);
                if (entry.QueuedTasks > 0)
                {
                    try
                    {
                        entry.Progress = await client.ProgressAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (MeiliException)
                    {
                        // Older Meilisearch without the batches route: no live progress, the rest still works.
                    }
                }

                status.QueuedTasks ??= await client.QueuedTasksAsync(false, timeout.Token).ConfigureAwait(false);
                try
                {
                    var stats = await client.StatsAsync(timeout.Token).ConfigureAwait(false);
                    entry.Documents = stats.Documents;
                    entry.Embedded = stats.Embedded;
                    entry.IsIndexing = stats.IsIndexing;
                    entry.MeilisearchModel = await client.EmbedderModelAsync(channel.Name, timeout.Token).ConfigureAwait(false);
                }
                catch (MeiliException e) when (e.Status == System.Net.HttpStatusCode.NotFound)
                {
                    // Not created yet (perhaps still queued): Documents stays null.
                }
            }
            catch (Exception e) when (e is HttpRequestException or MeiliException or OperationCanceledException)
            {
                status.Problem = "Can't reach Meilisearch: " + e.Message;
                break;
            }

            indexes.Add(entry);
        }

        status.Indexes = indexes;
        return status;
    }

    /// <inheritdoc />
    public void Dispose() => _syncLock.Dispose();

    private MeiliClient Client(PlotConnection connection, EmbeddingChannel channel)
        => new(_httpClientFactory.CreateClient(NamedClient.Default), connection.Url, connection.ApiKey, connection.IndexFor(channel));

    private void Pause(string message)
    {
        var firstFailure = DateTime.UtcNow >= _pausedUntil;
        _pausedUntil = DateTime.UtcNow + _backOff;
        Note(message);
        if (firstFailure)
        {
            _logger.LogWarning("Matchmaker: Meilisearch didn't answer ({Message}); scoring without plot and tag similarity for a minute", message);
        }
    }

    private void Note(string? problem)
    {
        lock (_statusLock)
        {
            _lastProblem = problem;
        }
    }

    private static string? StatePath(EmbeddingChannel channel)
    {
        var folder = Plugin.Instance?.DataFolderPath;
        return string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, channel.Name + "-sync.json");
    }

    private PlotSyncState LoadState(EmbeddingChannel channel)
    {
        var path = StatePath(channel);
        try
        {
            if (path is not null && File.Exists(path))
            {
                var state = JsonSerializer.Deserialize<PlotSyncState>(File.ReadAllText(path), _stateJson);
                if (state is not null)
                {
                    state.Documents = new Dictionary<string, string>(state.Documents ?? [], StringComparer.Ordinal);
                    state.Types = new Dictionary<string, string>(state.Types ?? [], StringComparer.Ordinal);
                    return state;
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Matchmaker: couldn't read the {Channel} sync state, so everything will be sent again: {Message}", channel.Name, e.Message);
        }

        return new PlotSyncState();
    }

    private static void SaveState(EmbeddingChannel channel, PlotSyncState state)
    {
        var path = StatePath(channel);
        if (path is null)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, _stateJson));
        File.Move(temp, path, overwrite: true);
    }
}
