using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Matchmaker.Plot;

/// <summary>One document in the plot index.</summary>
/// <param name="Id">The Jellyfin item id, without dashes.</param>
/// <param name="Type">"Movie" or "Series".</param>
/// <param name="Tagline">The tagline, if any (not embedded).</param>
/// <param name="Overview">The description, if any.</param>
/// <param name="TagsText">The tags as one comma-separated list, if any.</param>
public sealed record PlotDocument(string Id, string Type, string? Tagline, string? Overview, string? TagsText = null);

/// <summary>A neighbour returned by Meilisearch's similar-documents route.</summary>
/// <param name="Id">The document id.</param>
/// <param name="Score">Meilisearch's ranking score, 0 to 1.</param>
public readonly record struct SimilarHit(string Id, double Score);

/// <summary>Index statistics, for the settings page.</summary>
/// <param name="Documents">Documents in the index.</param>
/// <param name="Embedded">Documents with an embedding, when the server reports it.</param>
/// <param name="IsIndexing">Whether Meilisearch is still processing.</param>
public sealed record PlotIndexStats(long Documents, long? Embedded, bool IsIndexing);

/// <summary>Live progress of the batch Meilisearch is working on.</summary>
/// <param name="Percentage">Overall progress, 0 to 100.</param>
/// <param name="Step">The innermost step, such as "computing embeddings".</param>
/// <param name="Finished">Items done in that step, when reported.</param>
/// <param name="Total">Items in that step, when reported.</param>
public sealed record BatchProgress(double Percentage, string? Step, long? Finished, long? Total);

/// <summary>A Meilisearch error with its code ("index_not_found", "not_found_similar_id"…).</summary>
public sealed class MeiliException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MeiliException"/> class.
    /// </summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="code">The Meilisearch error code, if any.</param>
    /// <param name="message">The message.</param>
    public MeiliException(HttpStatusCode status, string? code, string message)
        : base(message)
    {
        Status = status;
        Code = code;
    }

    /// <summary>Gets the HTTP status.</summary>
    public HttpStatusCode Status { get; }

    /// <summary>Gets the Meilisearch error code.</summary>
    public string? Code { get; }

    /// <summary>Gets a value indicating whether the failure is about the requested data, not the server.</summary>
    public bool IsDataProblem => Status == HttpStatusCode.NotFound
        || Code is "not_found_similar_id" or "invalid_similar_id" or "document_not_found" or "vector_embedding_error";
}

/// <summary>
/// The few Meilisearch calls the plot signal needs, over plain HTTP. Independent of Jellyfin.
/// </summary>
public sealed class MeiliClient
{
    /// <summary>The embedder name used in the plot index.</summary>
    public const string EmbedderName = "plot";

    private const int DocumentBatchSize = 1000;

    private static readonly TimeSpan _taskWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _taskPoll = TimeSpan.FromMilliseconds(250);

    private readonly HttpClient _http;
    private readonly Uri _baseUrl;
    private readonly string? _apiKey;
    private readonly string _index;

    /// <summary>
    /// Initializes a new instance of the <see cref="MeiliClient"/> class.
    /// </summary>
    /// <param name="http">The HTTP client.</param>
    /// <param name="baseUrl">The Meilisearch address.</param>
    /// <param name="apiKey">The API key, if the server needs one.</param>
    /// <param name="index">The plot index uid.</param>
    public MeiliClient(HttpClient http, Uri baseUrl, string? apiKey, string index)
    {
        _http = http;
        _baseUrl = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        _index = index;
    }

    /// <summary>The index settings a channel needs.</summary>
    /// <param name="model">The Hugging Face model.</param>
    /// <param name="channel">What's embedded; plot by default.</param>
    /// <returns>The settings body.</returns>
    public static JsonObject DesiredSettings(string model, EmbeddingChannel? channel = null)
    {
        channel ??= EmbeddingChannel.Plot;
        return new JsonObject
        {
            ["filterableAttributes"] = new JsonArray("type"),
            ["embedders"] = new JsonObject
            {
                [channel.Name] = new JsonObject
                {
                    ["source"] = "huggingFace",
                    ["model"] = model,
                    ["documentTemplate"] = channel.Template
                }
            }
        };
    }

    /// <summary>
    /// Whether the index's current settings already match. Only the fields the plugin sets are
    /// compared, so other settings (and Meilisearch's own defaults) don't cause a needless update.
    /// </summary>
    /// <param name="current">The index's settings as returned by Meilisearch.</param>
    /// <param name="model">The Hugging Face model.</param>
    /// <param name="channel">What's embedded; plot by default.</param>
    /// <returns>True when no update is needed.</returns>
    public static bool SettingsMatch(JsonNode? current, string model, EmbeddingChannel? channel = null)
    {
        channel ??= EmbeddingChannel.Plot;
        var filterable = current?["filterableAttributes"]?.AsArray().Select(a => a?.ToString()).ToList() ?? [];
        var embedder = current?["embedders"]?[channel.Name];
        return filterable.Contains("type")
            && embedder?["source"]?.GetValue<string>() == "huggingFace"
            && embedder["model"]?.GetValue<string>() == model
            && embedder["documentTemplate"]?.GetValue<string>() == channel.Template;
    }

    /// <summary>
    /// Creates the index if it doesn't exist. Meilisearch creates indexes asynchronously (the
    /// request only queues a task), so this waits for the task before returning.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if it was created now.</returns>
    public async Task<bool> EnsureIndexAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(HttpMethod.Get, $"indexes/{Esc(_index)}", null, cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (MeiliException e) when (e.Status == HttpStatusCode.NotFound)
        {
            var task = await SendAsync(HttpMethod.Post, "indexes", new JsonObject { ["uid"] = _index, ["primaryKey"] = "id" }, cancellationToken).ConfigureAwait(false);
            await WaitForTaskAsync(task, cancellationToken, "index_already_exists").ConfigureAwait(false);
            return true;
        }
    }

    /// <summary>The model an embedder of this index currently uses.</summary>
    /// <param name="embedder">The embedder name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The model, or null when there's no such embedder (or it names no model).</returns>
    public async Task<string?> EmbedderModelAsync(string embedder, CancellationToken cancellationToken)
    {
        var settings = await SendAsync(HttpMethod.Get, $"indexes/{Esc(_index)}/settings", null, cancellationToken).ConfigureAwait(false);
        return settings?["embedders"]?[embedder]?["model"]?.GetValue<string>();
    }

    /// <summary>Applies the plot settings unless they're already in place.</summary>
    /// <param name="model">The Hugging Face model.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="channel">What's embedded; plot by default.</param>
    /// <returns>True if an update was sent.</returns>
    public async Task<bool> EnsureSettingsAsync(string model, CancellationToken cancellationToken, EmbeddingChannel? channel = null)
    {
        JsonNode? current = null;
        try
        {
            current = await SendAsync(HttpMethod.Get, $"indexes/{Esc(_index)}/settings", null, cancellationToken).ConfigureAwait(false);
        }
        catch (MeiliException e) when (e.Code == "index_not_found")
        {
            // Still being created: send the settings anyway. Meilisearch runs queued tasks in
            // order, so they apply as soon as the index exists.
        }

        if (SettingsMatch(current, model, channel))
        {
            return false;
        }

        // An update sent earlier may still be waiting in Meilisearch's queue, so the settings
        // read above are the old ones. Don't queue the same update again.
        if (await PendingSettingsUpdatesAsync(cancellationToken).ConfigureAwait(false) > 0)
        {
            return false;
        }

        await SendAsync(HttpMethod.Patch, $"indexes/{Esc(_index)}/settings", DesiredSettings(model, channel), cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Adds or replaces documents, in batches.</summary>
    /// <param name="documents">The documents.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="channel">What's embedded; plot by default.</param>
    /// <returns>A task.</returns>
    public async Task UpsertAsync(IReadOnlyList<PlotDocument> documents, CancellationToken cancellationToken, EmbeddingChannel? channel = null)
    {
        channel ??= EmbeddingChannel.Plot;
        foreach (var batch in documents.Chunk(DocumentBatchSize))
        {
            var body = new JsonArray([.. batch.Select(d => (JsonNode)channel.ToJson(d))]);
            await SendAsync(HttpMethod.Post, $"indexes/{Esc(_index)}/documents?primaryKey=id", body, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Deletes documents by id, in batches.</summary>
    /// <param name="ids">The ids.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task DeleteAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        foreach (var batch in ids.Chunk(DocumentBatchSize))
        {
            var body = new JsonArray([.. batch.Select(id => (JsonNode)JsonValue.Create(id)!)]);
            await SendAsync(HttpMethod.Post, $"indexes/{Esc(_index)}/documents/delete-batch", body, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Asks for the documents nearest to one document, of the same type.</summary>
    /// <param name="id">The document id.</param>
    /// <param name="type">"Movie" or "Series".</param>
    /// <param name="limit">How many neighbours.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="embedder">The embedder; plot by default.</param>
    /// <returns>The neighbours, nearest first.</returns>
    public async Task<IReadOnlyList<SimilarHit>> SimilarAsync(string id, string type, int limit, CancellationToken cancellationToken, string? embedder = null)
    {
        var body = new JsonObject
        {
            ["id"] = id,
            ["embedder"] = embedder ?? EmbedderName,
            ["filter"] = string.Create(CultureInfo.InvariantCulture, $"type = \"{type}\""),
            ["limit"] = limit,
            ["showRankingScore"] = true,
            ["attributesToRetrieve"] = new JsonArray("id")
        };

        var response = await SendAsync(HttpMethod.Post, $"indexes/{Esc(_index)}/similar", body, cancellationToken).ConfigureAwait(false);
        var hits = new List<SimilarHit>();
        foreach (var hit in response?["hits"]?.AsArray() ?? [])
        {
            var hitId = hit?["id"]?.ToString();
            var score = hit?["_rankingScore"] is JsonValue v && v.TryGetValue<double>(out var s) ? s : (double?)null;
            if (!string.IsNullOrEmpty(hitId) && score is { } value)
            {
                hits.Add(new SimilarHit(hitId, value));
            }
        }

        return hits;
    }

    /// <summary>Reads the index statistics.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The statistics.</returns>
    public async Task<PlotIndexStats> StatsAsync(CancellationToken cancellationToken)
    {
        var stats = await SendAsync(HttpMethod.Get, $"indexes/{Esc(_index)}/stats", null, cancellationToken).ConfigureAwait(false);
        static long? Long(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;
        return new PlotIndexStats(
            Long(stats?["numberOfDocuments"]) ?? 0,
            Long(stats?["numberOfEmbeddedDocuments"]),
            stats?["isIndexing"] is JsonValue i && i.TryGetValue<bool>(out var b) && b);
    }

    /// <summary>
    /// Counts tasks still waiting or running. Meilisearch works through one queue for all
    /// indexes, so a long embedding job delays everything queued after it, including creating
    /// another index.
    /// </summary>
    /// <param name="thisIndexOnly">Count only this index's tasks, or all of Meilisearch's.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The count, or null if the server doesn't report one.</returns>
    public async Task<long?> QueuedTasksAsync(bool thisIndexOnly, CancellationToken cancellationToken)
    {
        var path = "tasks?statuses=enqueued,processing&limit=1" + (thisIndexOnly ? "&indexUids=" + Esc(_index) : string.Empty);
        var tasks = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        return tasks?["total"] is JsonValue v && v.TryGetValue<long>(out var total) ? total : null;
    }

    /// <summary>
    /// Reads the live progress of the batch Meilisearch is processing for this index, if any.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The progress, or null when nothing is running for this index.</returns>
    public async Task<BatchProgress?> ProgressAsync(CancellationToken cancellationToken)
    {
        var batches = await SendAsync(HttpMethod.Get, "batches?statuses=processing&limit=1&indexUids=" + Esc(_index), null, cancellationToken).ConfigureAwait(false);
        var progress = batches?["results"]?.AsArray().FirstOrDefault()?["progress"];
        if (progress is null || progress["percentage"] is not JsonValue p || !p.TryGetValue<double>(out var percentage))
        {
            return null;
        }

        static long? Long(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;

        // Most step names are Meilisearch internals ("using stable indexer: 1 of 3" counts phases,
        // not documents). Only an embedding step says something useful, so report just that one.
        var step = progress["steps"]?.AsArray()
            .LastOrDefault(s => s?["currentStep"]?.ToString().Contains("embed", StringComparison.OrdinalIgnoreCase) == true);
        return new BatchProgress(percentage, step?["currentStep"]?.ToString(), Long(step?["finished"]), Long(step?["total"]));
    }

    private async Task<long> PendingSettingsUpdatesAsync(CancellationToken cancellationToken)
    {
        var tasks = await SendAsync(
            HttpMethod.Get,
            "tasks?types=settingsUpdate&statuses=enqueued,processing&limit=1&indexUids=" + Esc(_index),
            null,
            cancellationToken).ConfigureAwait(false);
        return tasks?["total"] is JsonValue v && v.TryGetValue<long>(out var total) ? total : 0;
    }

    private static string Esc(string value) => Uri.EscapeDataString(value);

    /// <summary>
    /// Waits for a queued Meilisearch task to finish. Gives up waiting (without failing) after
    /// 30 seconds: later requests queue behind it and run in order anyway.
    /// </summary>
    private async Task WaitForTaskAsync(JsonNode? enqueued, CancellationToken cancellationToken, params string[] harmlessErrors)
    {
        if (enqueued?["taskUid"] is not JsonValue uidValue || !uidValue.TryGetValue<long>(out var uid))
        {
            return;
        }

        var deadline = DateTime.UtcNow + _taskWait;
        while (DateTime.UtcNow < deadline)
        {
            var task = await SendAsync(HttpMethod.Get, string.Create(CultureInfo.InvariantCulture, $"tasks/{uid}"), null, cancellationToken).ConfigureAwait(false);
            switch (task?["status"]?.ToString())
            {
                case "succeeded":
                    return;
                case "failed":
                case "canceled":
                    var code = task?["error"]?["code"]?.ToString();
                    if (code is not null && harmlessErrors.Contains(code))
                    {
                        return;
                    }

                    throw new MeiliException(
                        HttpStatusCode.OK,
                        code,
                        string.Create(CultureInfo.InvariantCulture, $"Meilisearch task {uid} {task?["status"]}: {task?["error"]?["message"] ?? code}"));
            }

            await Task.Delay(_taskPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUrl, path));
        if (_apiKey is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonNode? json = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                json = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                // Not JSON (a proxy's error page, say); report the status below.
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            var code = json?["code"]?.ToString();
            var message = json?["message"]?.ToString() ?? response.ReasonPhrase ?? "request failed";
            throw new MeiliException(response.StatusCode, code, string.Create(CultureInfo.InvariantCulture, $"Meilisearch {(int)response.StatusCode} {code}: {message}"));
        }

        return json;
    }
}
