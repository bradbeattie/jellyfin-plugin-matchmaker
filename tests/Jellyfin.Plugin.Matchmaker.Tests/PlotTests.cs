using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Matchmaker.Plot;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

/// <summary>
/// An in-process stand-in for the parts of Meilisearch's HTTP API the plugin uses. Embeddings
/// are faked with word overlap of the rendered template text, which is enough to check that the
/// right documents, filters and settings go back and forth. Like Meilisearch, creating an index
/// only queues a task: the index can't be read until the task has run, which happens when the
/// task is polled or when a later write is processed after it.
/// </summary>
internal sealed class FakeMeilisearch : HttpMessageHandler
{
    private readonly string? _key;

    public FakeMeilisearch(string? key = null) => _key = key;

    public Dictionary<string, Dictionary<string, JsonObject>> Indexes { get; } = [];

    public Dictionary<string, JsonObject> Settings { get; } = [];

    public int SettingsUpdates { get; private set; }

    /// <summary>Gets or sets the progress object the batches route reports, or null when idle.</summary>
    public JsonObject? Progress { get; set; }

    /// <summary>Gets or sets a value indicating whether settings updates stay queued (like a long embedding job) until <see cref="RunSettings"/>.</summary>
    public bool HoldSettings { get; set; }

    private readonly List<(string Index, JsonObject Body)> _pendingSettings = [];

    /// <summary>Applies held settings updates, as Meilisearch would once it gets to them.</summary>
    public void RunSettings()
    {
        foreach (var (index, body) in _pendingSettings)
        {
            foreach (var (key, value) in body)
            {
                Settings[index][key] = value?.DeepClone();
            }
        }

        _pendingSettings.Clear();
    }

    /// <summary>Gets or sets a value indicating whether queued index creations wait to be polled (true) or run at once.</summary>
    public bool Asynchronous { get; set; } = true;

    private readonly Dictionary<long, string> _pendingCreates = [];

    private long _nextTask = 1;

    public int DocumentsReceived { get; private set; }

    public List<string> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath.Trim('/');
        lock (Requests)
        {
            Requests.Add(request.Method + " " + path);
        }

        if (_key is not null && request.Headers.Authorization?.ToString() != "Bearer " + _key)
        {
            return Error(HttpStatusCode.Forbidden, "invalid_api_key", "The provided API key is invalid.");
        }

        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        var parts = path.Split('/');

        if (request.Method == HttpMethod.Post && path == "indexes")
        {
            var uid = body!["uid"]!.ToString();
            var task = _nextTask++;
            _pendingCreates[task] = uid;
            if (!Asynchronous)
            {
                RunPending();
            }

            return Accepted(task);
        }

        if (request.Method == HttpMethod.Get && path == "batches")
        {
            var results = Progress is null
                ? new JsonArray()
                : new JsonArray(new JsonObject { ["uid"] = 7, ["progress"] = Progress.DeepClone() });
            return Json(new JsonObject { ["results"] = results, ["total"] = results.Count });
        }

        if (request.Method == HttpMethod.Get && path == "tasks")
        {
            // The task list: only pending index creations are ever queued here.
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var forIndex = query["indexUids"];
            var count = query["types"] == "settingsUpdate"
                ? _pendingSettings.Count(p => forIndex is null || p.Index == forIndex)
                : _pendingCreates.Values.Count(uid => forIndex is null || uid == forIndex);
            return Json(new JsonObject { ["results"] = new JsonArray(), ["total"] = count });
        }

        if (request.Method == HttpMethod.Get && parts[0] == "tasks")
        {
            var task = long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            var wasPending = _pendingCreates.TryGetValue(task, out var creating);
            RunPending();
            return Json(new JsonObject { ["uid"] = task, ["status"] = "succeeded", ["indexUid"] = creating });
        }

        var index = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        var rest = string.Join('/', parts.Skip(2));

        // A write runs after everything queued before it, as in Meilisearch.
        if (request.Method != HttpMethod.Get)
        {
            RunPending();
        }

        // Adding documents creates the index, as Meilisearch does.
        if (request.Method == HttpMethod.Post && rest == "documents")
        {
            Indexes.TryAdd(index, []);
            Settings.TryAdd(index, new JsonObject { ["filterableAttributes"] = new JsonArray(), ["embedders"] = new JsonObject() });
            foreach (var document in body!.AsArray())
            {
                Indexes[index][document!["id"]!.ToString()] = document.AsObject().DeepClone().AsObject();
                DocumentsReceived++;
            }

            return Accepted();
        }

        if (!Indexes.TryGetValue(index, out var documents))
        {
            return Error(HttpStatusCode.NotFound, "index_not_found", $"Index `{index}` not found.");
        }

        switch (request.Method.Method, rest)
        {
            case ("GET", ""):
                return Json(new JsonObject { ["uid"] = index, ["primaryKey"] = "id" });
            case ("GET", "settings"):
                return Json(Settings[index].DeepClone());
            case ("PATCH", "settings") when HoldSettings:
                SettingsUpdates++;
                _pendingSettings.Add((index, body!.AsObject().DeepClone().AsObject()));
                return Accepted();
            case ("PATCH", "settings"):
                SettingsUpdates++;
                foreach (var (key, value) in body!.AsObject())
                {
                    Settings[index][key] = value?.DeepClone();
                }

                return Accepted();
            case ("POST", "documents/delete-batch"):
                foreach (var id in body!.AsArray())
                {
                    documents.Remove(id!.ToString());
                }

                return Accepted();
            case ("GET", "stats"):
                return Json(new JsonObject { ["numberOfDocuments"] = documents.Count, ["numberOfEmbeddedDocuments"] = documents.Count, ["isIndexing"] = false });
            case ("POST", "similar"):
                return Similar(index, documents, body!);
            default:
                return Error(HttpStatusCode.NotFound, "not_found", "Unknown route " + path);
        }
    }

    private void RunPending()
    {
        foreach (var uid in _pendingCreates.Values)
        {
            Indexes.TryAdd(uid, []);
            Settings.TryAdd(uid, new JsonObject { ["filterableAttributes"] = new JsonArray(), ["embedders"] = new JsonObject() });
        }

        _pendingCreates.Clear();
    }

    private HttpResponseMessage Similar(string index, Dictionary<string, JsonObject> documents, JsonNode body)
    {
        var embedder = body["embedder"]?.ToString();
        if (Settings[index]["embedders"]?[embedder ?? string.Empty] is null)
        {
            return Error(HttpStatusCode.BadRequest, "invalid_similar_embedder", $"Cannot find embedder with name `{embedder}`.");
        }

        var id = body["id"]!.ToString();
        if (!documents.TryGetValue(id, out var reference))
        {
            return Error(HttpStatusCode.NotFound, "not_found_similar_id", $"Document `{id}` not found.");
        }

        // Only the filter the plugin sends: type = "X".
        var filter = body["filter"]?.ToString() ?? string.Empty;
        var wantedType = filter.Split('"', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);

        var referenceWords = Words(reference);
        var hits = documents.Values
            .Where(d => d["id"]!.ToString() != id && (wantedType is null || d["type"]?.ToString() == wantedType))
            .Select(d => (Document: d, Score: Jaccard(referenceWords, Words(d))))
            .OrderByDescending(h => h.Score)
            .Take(body["limit"]?.GetValue<int>() ?? 20)
            .Select(h =>
            {
                var hit = new JsonObject { ["id"] = h.Document["id"]!.ToString() };
                if (body["showRankingScore"]?.GetValue<bool>() == true)
                {
                    hit["_rankingScore"] = 0.5 + (h.Score / 2); // squeezed into the upper half, like real scores
                }

                return (JsonNode)hit;
            })
            .ToArray();

        return Json(new JsonObject { ["hits"] = new JsonArray(hits), ["id"] = id });
    }

    private static HashSet<string> Words(JsonObject document)
        => (document["tagline"] + " " + document["overview"] + " " + document["tags"])
            .ToLowerInvariant()
            .Split([' ', '.', ','], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 3)
            .ToHashSet();

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
        => a.Count + b.Count == 0 ? 0 : (double)a.Intersect(b).Count() / a.Union(b).Count();

    private static HttpResponseMessage Json(JsonNode node)
        => new(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private HttpResponseMessage Accepted(long? task = null)
        => new(HttpStatusCode.Accepted) { Content = new StringContent(new JsonObject { ["taskUid"] = task ?? _nextTask++, ["status"] = "enqueued" }.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(HttpStatusCode status, string code, string message)
        => new(status) { Content = new StringContent(new JsonObject { ["message"] = message, ["code"] = code }.ToJsonString(), Encoding.UTF8, "application/json") };
}

public class PlotTests
{
    private const string Model = "BAAI/bge-small-en-v1.5";
    private const string Target = "http://meili.test/|jellyfin-similarity";

    private static (FakeMeilisearch Server, MeiliClient Client) Connect(string? key = null, string? clientKey = null)
    {
        var server = new FakeMeilisearch(key);
        return (server, new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), clientKey ?? key, "jellyfin-similarity"));
    }

    private static PlotDocument Movie(string id, string overview, string? tagline = null) => new(id, "Movie", tagline, overview);

    private static readonly PlotDocument[] Movies =
    [
        Movie("a1", "A crew of thieves plans an elaborate casino heist in Port Ellis", "One last job."),
        Movie("a2", "Thieves reunite for one last casino heist in Port Ellis"),
        Movie("a3", "A lonely robot cleans up an abandoned planet"),
        Movie("a4", "Two strangers fall in love on a train across Europe"),
        Movie("a5", "No description here", null) with { Overview = "  " },
    ];

    [Fact]
    public async Task FirstSyncCreatesTheIndexAndEmbedderAndSendsEveryDescribedTitle()
    {
        var (server, client) = Connect();

        var (plan, settingsChanged, _) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        Assert.True(settingsChanged);
        Assert.Equal(4, plan.Upsert.Count); // the one without text is skipped
        Assert.Equal(4, server.Indexes["jellyfin-similarity"].Count);
        Assert.True(MeiliClient.SettingsMatch(server.Settings["jellyfin-similarity"], Model));
        Assert.Equal("huggingFace", server.Settings["jellyfin-similarity"]["embedders"]!["plot"]!["source"]!.ToString());
    }

    [Fact]
    public async Task TheFirstSyncWaitsForMeilisearchToCreateTheIndex()
    {
        var (server, client) = Connect(); // index creation is queued, as in real Meilisearch

        var (plan, _, _) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        Assert.Equal(4, plan.Upsert.Count);
        Assert.Contains(server.Requests, r => r.StartsWith("GET tasks/", StringComparison.Ordinal));
        Assert.True(MeiliClient.SettingsMatch(server.Settings["jellyfin-similarity"], Model));
    }

    [Fact]
    public async Task SettingsAreSentEvenIfTheIndexIsStillBeingCreated()
    {
        var server = new FakeMeilisearch();
        var client = new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), null, "jellyfin-similarity");
        await new HttpClient(server).PostAsync(new Uri("http://meili.test/indexes"), new StringContent("{\"uid\":\"jellyfin-similarity\"}", Encoding.UTF8, "application/json"));

        var changed = await client.EnsureSettingsAsync(Model, default); // the creation task hasn't run yet

        Assert.True(changed);
        Assert.True(MeiliClient.SettingsMatch(server.Settings["jellyfin-similarity"], Model));
    }

    [Fact]
    public async Task QueuedTasksAreCountedPerIndexAndOverall()
    {
        var server = new FakeMeilisearch();
        var http = new HttpClient(server);
        await http.PostAsync(new Uri("http://meili.test/indexes"), new StringContent("{\"uid\":\"jellyfin-similarity-tags\"}", Encoding.UTF8, "application/json"));
        await http.PostAsync(new Uri("http://meili.test/indexes"), new StringContent("{\"uid\":\"other\"}", Encoding.UTF8, "application/json"));
        var tags = new MeiliClient(http, new Uri("http://meili.test"), null, "jellyfin-similarity-tags");

        Assert.Equal(1, await tags.QueuedTasksAsync(true, default));
        Assert.Equal(2, await tags.QueuedTasksAsync(false, default));
    }

    [Fact]
    public async Task LiveProgressIsReadFromTheInnermostStep()
    {
        var (server, client) = Connect();
        Assert.Null(await client.ProgressAsync(default));

        server.Progress = new JsonObject
        {
            ["steps"] = new JsonArray(
                new JsonObject { ["currentStep"] = "processing tasks", ["finished"] = 0, ["total"] = 1 },
                new JsonObject { ["currentStep"] = "computing embeddings", ["finished"] = 812, ["total"] = 2137 }),
            ["percentage"] = 38.0
        };
        var progress = await client.ProgressAsync(default);

        Assert.NotNull(progress);
        Assert.Equal(38.0, progress!.Percentage, 6);
        Assert.Equal("computing embeddings", progress.Step);
        Assert.Equal(812, progress.Finished);
        Assert.Equal(2137, progress.Total);
        Assert.Contains(server.Requests, r => r == "GET batches");
    }

    [Fact]
    public async Task InternalStepNamesAreNotReported()
    {
        var (server, client) = Connect();
        server.Progress = new JsonObject
        {
            ["steps"] = new JsonArray(
                new JsonObject { ["currentStep"] = "processing tasks", ["finished"] = 0, ["total"] = 1 },
                new JsonObject { ["currentStep"] = "using stable indexer", ["finished"] = 1, ["total"] = 3 }),
            ["percentage"] = 33.3
        };

        var progress = await client.ProgressAsync(default);

        Assert.Equal(33.3, progress!.Percentage, 6);
        Assert.Null(progress.Step);
        Assert.Null(progress.Total);
    }

    [Fact]
    public async Task ASettingsUpdateStillQueuedIsNotSentAgain()
    {
        var (server, client) = Connect();
        server.HoldSettings = true; // Meilisearch busy: the update waits in the queue
        var (_, firstChanged, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        var (_, secondChanged, _) = await PlotSyncRunner.RunAsync(client, state, Target, Model, "Series", [], default);

        Assert.True(firstChanged);
        Assert.False(secondChanged);
        Assert.Equal(1, server.SettingsUpdates);

        server.RunSettings();
        var (_, thirdChanged, _) = await PlotSyncRunner.RunAsync(client, state, Target, Model, "Movie", Movies, default);
        Assert.False(thirdChanged); // applied now, and it matches
        Assert.Equal(1, server.SettingsUpdates);
    }

    [Fact]
    public async Task ThePlotIndexEmbedsDescriptionsOnly()
    {
        var (server, client) = Connect();
        PlotDocument[] documents =
        [
            Movie("d1", "A crew plans a casino heist", "One last job."),
            new("d2", "Movie", "A tagline and nothing else", null),
        ];

        var (plan, _, _) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", documents, default);

        Assert.Equal(new[] { "d1" }, plan.Upsert.Select(d => d.Id)); // nothing to embed without a description
        Assert.Null(server.Indexes["jellyfin-similarity"]["d1"]["tagline"]);
        Assert.Equal("{{ doc.overview }}", server.Settings["jellyfin-similarity"]["embedders"]!["plot"]!["documentTemplate"]!.ToString());
    }

    [Fact]
    public async Task ChangingOnlyATaglineSendsNothing()
    {
        var (_, client) = Connect();
        var (_, _, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        var retagged = Movies.Select(m => m with { Tagline = "A brand new tagline" }).ToList();
        var (plan, _, _) = await PlotSyncRunner.RunAsync(client, state, Target, Model, "Movie", retagged, default);

        Assert.Empty(plan.Upsert);
    }

    [Fact]
    public async Task ASecondSyncSendsNothingAndLeavesTheSettingsAlone()
    {
        var (server, client) = Connect();
        var (_, _, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);
        var received = server.DocumentsReceived;

        var (plan, settingsChanged, _) = await PlotSyncRunner.RunAsync(client, state, Target, Model, "Movie", Movies, default);

        Assert.False(settingsChanged);
        Assert.Empty(plan.Upsert);
        Assert.Empty(plan.Delete);
        Assert.Equal(received, server.DocumentsReceived);
        Assert.Equal(1, server.SettingsUpdates);
    }

    [Fact]
    public async Task OnlyChangedAndRemovedTitlesAreSent()
    {
        var (server, client) = Connect();
        var (_, _, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        var edited = Movies.Take(4).Select(m => m.Id == "a3" ? m with { Overview = "A robot finds a plant" } : m)
            .Where(m => m.Id != "a4")
            .ToList();
        var (plan, _, _) = await PlotSyncRunner.RunAsync(client, state, Target, Model, "Movie", edited, default);

        Assert.Equal(new[] { "a3" }, plan.Upsert.Select(d => d.Id));
        Assert.Equal(new[] { "a4" }, plan.Delete);
        Assert.False(server.Indexes["jellyfin-similarity"].ContainsKey("a4"));
        Assert.Equal("A robot finds a plant", server.Indexes["jellyfin-similarity"]["a3"]["overview"]!.ToString());
    }

    [Fact]
    public async Task ClearingADescriptionRemovesTheTitle()
    {
        var (server, client) = Connect();
        var (_, _, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        var cleared = Movies.Select(m => m.Id == "a2" ? m with { Overview = null } : m).ToList();
        var (plan, _, _) = await PlotSyncRunner.RunAsync(client, state, Target, Model, "Movie", cleared, default);

        Assert.Equal(new[] { "a2" }, plan.Delete);
        Assert.False(server.Indexes["jellyfin-similarity"].ContainsKey("a2"));
    }

    [Fact]
    public async Task MoviesAndSeriesSyncWithoutRemovingEachOther()
    {
        var (server, client) = Connect();
        var (_, _, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        var series = new[] { new PlotDocument("s1", "Series", null, "Detectives work cases in Riverton") };
        var (plan, _, _) = await PlotSyncRunner.RunAsync(client, state, Target, Model, "Series", series, default);

        Assert.Empty(plan.Delete);
        Assert.Equal(5, server.Indexes["jellyfin-similarity"].Count);
    }

    [Fact]
    public async Task ADeletedIndexIsRebuiltFromScratch()
    {
        var (server, client) = Connect();
        var (_, _, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);
        server.Indexes.Clear();
        server.Settings.Clear();

        var (plan, settingsChanged, _) = await PlotSyncRunner.RunAsync(client, state, Target, Model, "Movie", Movies, default);

        Assert.True(settingsChanged);
        Assert.Equal(4, plan.Upsert.Count);
        Assert.Equal(4, server.Indexes["jellyfin-similarity"].Count);
    }

    [Fact]
    public async Task ADifferentServerOrIndexStartsOver()
    {
        var (_, client) = Connect();
        var (_, _, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        var (other, otherClient) = Connect();
        var (plan, _, _) = await PlotSyncRunner.RunAsync(otherClient, state, "http://elsewhere/|jellyfin-similarity", Model, "Movie", Movies, default);

        Assert.Equal(4, plan.Upsert.Count);
        Assert.Equal(4, other.Indexes["jellyfin-similarity"].Count);
    }

    [Fact]
    public async Task ChangingTheModelUpdatesTheEmbedder()
    {
        var (server, client) = Connect();
        var (_, _, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        var (plan, settingsChanged, _) = await PlotSyncRunner.RunAsync(client, state, Target, "sentence-transformers/all-MiniLM-L6-v2", "Movie", Movies, default);

        Assert.True(settingsChanged);
        Assert.Empty(plan.Upsert); // Meilisearch re-embeds by itself; nothing to resend
        Assert.Equal("sentence-transformers/all-MiniLM-L6-v2", server.Settings["jellyfin-similarity"]["embedders"]!["plot"]!["model"]!.ToString());
    }

    [Fact]
    public async Task SimilarFindsTheClosestPlotOfTheSameType()
    {
        var (_, client) = Connect();
        var documents = Movies.Append(new PlotDocument("s1", "Series", null, "Thieves plan a casino heist in Port Ellis every week")).ToList();
        var (_, _, state) = await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", documents.Where(d => d.Type == "Movie"), default);
        await PlotSyncRunner.RunAsync(client, state, Target, Model, "Series", documents.Where(d => d.Type == "Series"), default);

        var hits = await client.SimilarAsync("a1", "Movie", PlotScores.Neighbours, default);

        Assert.Equal("a2", hits[0].Id);
        Assert.DoesNotContain(hits, h => h.Id == "s1" || h.Id == "a1");
        Assert.All(hits, h => Assert.InRange(h.Score, 0, 1));
    }

    [Fact]
    public async Task ATitleWithoutAnEmbeddingIsADataProblemNotAnOutage()
    {
        var (_, client) = Connect();
        await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        var e = await Assert.ThrowsAsync<MeiliException>(() => client.SimilarAsync("missing", "Movie", 10, default));

        Assert.True(e.IsDataProblem);
        Assert.Equal("not_found_similar_id", e.Code);
    }

    [Fact]
    public async Task TheApiKeyIsSentAndAWrongOneIsAnOutage()
    {
        var (server, client) = Connect(key: "secret");
        await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);
        Assert.Equal(4, server.Indexes["jellyfin-similarity"].Count);

        var wrong = new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), "wrong", "jellyfin-similarity");
        var e = await Assert.ThrowsAsync<MeiliException>(() => wrong.SimilarAsync("a1", "Movie", 10, default));

        Assert.False(e.IsDataProblem);
        Assert.Equal("invalid_api_key", e.Code);
    }

    [Fact]
    public async Task StatsReportDocuments()
    {
        var (_, client) = Connect();
        await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        var stats = await client.StatsAsync(default);

        Assert.Equal(4, stats.Documents);
        Assert.Equal(4, stats.Embedded);
        Assert.False(stats.IsIndexing);
    }

    private static readonly PlotDocument[] Tagged =
    [
        new("t1", "Movie", null, "A crew robs a casino", "heist, casino, port ellis, duringcreditsstinger"),
        new("t2", "Movie", null, "Old friends reunite", "heist, bank robbery, port ellis"),
        new("t3", "Movie", null, "A robot alone on Earth", "robot, dystopia, space"),
        new("t4", "Movie", null, "No keywords at all", null),
    ];

    [Fact]
    public async Task TagsGoToTheirOwnIndexWithTheirOwnEmbedder()
    {
        var server = new FakeMeilisearch();
        var tags = new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), null, "jellyfin-similarity-tags");

        var (plan, _, _) = await PlotSyncRunner.RunAsync(tags, new PlotSyncState(), Target + "-tags", Model, "Movie", Tagged, default, EmbeddingChannel.Tags);

        Assert.Equal(3, plan.Upsert.Count); // the title without tags isn't embedded as an empty string
        var settings = server.Settings["jellyfin-similarity-tags"]["embedders"]!.AsObject();
        Assert.Equal(new[] { "tags" }, settings.Select(e => e.Key));
        Assert.Equal("{{ doc.tags }}", settings["tags"]!["documentTemplate"]!.ToString());
        var sent = server.Indexes["jellyfin-similarity-tags"]["t1"];
        Assert.Equal("heist, casino, port ellis, duringcreditsstinger", sent["tags"]!.ToString());
        Assert.Null(sent["overview"]);
    }

    [Fact]
    public async Task ThePlotIndexNeverSeesTags()
    {
        var (server, client) = Connect();

        await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Tagged, default);

        Assert.Equal(4, server.Indexes["jellyfin-similarity"].Count);
        Assert.All(server.Indexes["jellyfin-similarity"].Values, d => Assert.Null(d["tags"]));
        Assert.Equal(new[] { "plot" }, server.Settings["jellyfin-similarity"]["embedders"]!.AsObject().Select(e => e.Key));
    }

    [Fact]
    public async Task ChangingTagsResendsOnlyToTheTagsIndex()
    {
        var server = new FakeMeilisearch();
        var plot = new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), null, "jellyfin-similarity");
        var tags = new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), null, "jellyfin-similarity-tags");
        var (_, _, plotState) = await PlotSyncRunner.RunAsync(plot, new PlotSyncState(), Target, Model, "Movie", Tagged, default);
        var (_, _, tagState) = await PlotSyncRunner.RunAsync(tags, new PlotSyncState(), Target + "-tags", Model, "Movie", Tagged, default, EmbeddingChannel.Tags);

        var retagged = Tagged.Select(d => d.Id == "t3" ? d with { TagsText = "robot, love" } : d).ToList();
        var (plotPlan, _, _) = await PlotSyncRunner.RunAsync(plot, plotState, Target, Model, "Movie", retagged, default);
        var (tagPlan, _, _) = await PlotSyncRunner.RunAsync(tags, tagState, Target + "-tags", Model, "Movie", retagged, default, EmbeddingChannel.Tags);

        Assert.Empty(plotPlan.Upsert);
        Assert.Equal(new[] { "t3" }, tagPlan.Upsert.Select(d => d.Id));
    }

    [Fact]
    public async Task EachIndexKeepsItsOwnModel()
    {
        const string tagsModel = "sentence-transformers/all-MiniLM-L6-v2";
        var server = new FakeMeilisearch();
        var plot = new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), null, "jellyfin-similarity");
        var tags = new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), null, "jellyfin-similarity-tags");
        var (_, _, plotState) = await PlotSyncRunner.RunAsync(plot, new PlotSyncState(), Target, Model, "Movie", Tagged, default);
        await PlotSyncRunner.RunAsync(tags, new PlotSyncState(), Target + "-tags", tagsModel, "Movie", Tagged, default, EmbeddingChannel.Tags);

        Assert.Equal(Model, server.Settings["jellyfin-similarity"]["embedders"]!["plot"]!["model"]!.ToString());
        Assert.Equal(tagsModel, server.Settings["jellyfin-similarity-tags"]["embedders"]!["tags"]!["model"]!.ToString());

        var (_, plotChanged, _) = await PlotSyncRunner.RunAsync(plot, plotState, Target, Model, "Movie", Tagged, default);
        Assert.False(plotChanged); // a different tags model doesn't touch the plot index
    }

    [Theory]
    [InlineData("", "", "Alibaba-NLP/gte-modernbert-base", "Alibaba-NLP/gte-modernbert-base")]
    [InlineData(" BAAI/bge-base-en-v1.5 ", "", "BAAI/bge-base-en-v1.5", "BAAI/bge-base-en-v1.5")]
    [InlineData("", " BAAI/bge-small-en-v1.5 ", "Alibaba-NLP/gte-modernbert-base", "BAAI/bge-small-en-v1.5")]
    public void AnEmptyTagsModelFallsBackToThePlotModel(string plotModel, string tagsModel, string expectedPlot, string expectedTags)
    {
        var models = PlotService.Models(new Configuration.PluginConfiguration { PlotModel = plotModel, TagsModel = tagsModel });

        Assert.Equal((expectedPlot, expectedTags), models);
    }

    [Fact]
    public void TheConnectionPicksEachChannelsModel()
    {
        var connection = new PlotConnection(new Uri("http://meili.test"), null, "plot", "tags", "plot-model", "tags-model", "test");

        Assert.Equal("plot-model", connection.ModelFor(EmbeddingChannel.Plot));
        Assert.Equal("tags-model", connection.ModelFor(EmbeddingChannel.Tags));
    }

    [Fact]
    public async Task TheClientReadsTheModelMeilisearchHas()
    {
        var (_, client) = Connect();
        await PlotSyncRunner.RunAsync(client, new PlotSyncState(), Target, Model, "Movie", Movies, default);

        Assert.Equal(Model, await client.EmbedderModelAsync("plot", default));
        Assert.Null(await client.EmbedderModelAsync("tags", default)); // no such embedder in this index
    }

    [Fact]
    public void SavingADifferentModelOrIndexCallsForASync()
    {
        var before = PlotService.SyncSettingsKey(new Configuration.PluginConfiguration());

        Assert.NotEqual(before, PlotService.SyncSettingsKey(new Configuration.PluginConfiguration { PlotModel = "BAAI/bge-base-en-v1.5" }));
        Assert.NotEqual(before, PlotService.SyncSettingsKey(new Configuration.PluginConfiguration { TagsModel = "BAAI/bge-small-en-v1.5" }));
        Assert.NotEqual(before, PlotService.SyncSettingsKey(new Configuration.PluginConfiguration { TagsIndexName = "other-tags" }));
        Assert.NotEqual(before, PlotService.SyncSettingsKey(new Configuration.PluginConfiguration { IgnoredTags = "sequel" }));
    }

    [Fact]
    public void SavingOtherSettingsDoesNotCallForASync()
    {
        var before = PlotService.SyncSettingsKey(new Configuration.PluginConfiguration());

        Assert.Equal(before, PlotService.SyncSettingsKey(new Configuration.PluginConfiguration { GenreWeight = 7, PlotWeight = 5 }));
        Assert.Equal(before, PlotService.SyncSettingsKey(new Configuration.PluginConfiguration { PlotModel = "  Alibaba-NLP/gte-modernbert-base " }));
        Assert.Equal(before, PlotService.SyncSettingsKey(new Configuration.PluginConfiguration { TagsModel = "Alibaba-NLP/gte-modernbert-base" })); // the same as leaving it empty
    }

    [Fact]
    public async Task SimilarTagsAskTheTagsEmbedder()
    {
        var server = new FakeMeilisearch();
        var tags = new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), null, "jellyfin-similarity-tags");
        await PlotSyncRunner.RunAsync(tags, new PlotSyncState(), Target + "-tags", Model, "Movie", Tagged, default, EmbeddingChannel.Tags);

        var hits = await tags.SimilarAsync("t1", "Movie", 10, default, EmbeddingChannel.Tags.Name);

        Assert.Equal("t2", hits[0].Id);
        await Assert.ThrowsAsync<MeiliException>(() => tags.SimilarAsync("t1", "Movie", 10, default)); // no "plot" embedder there
    }

    [Fact]
    public void TagTextDropsIgnoredTagsAndRepeats()
    {
        var ignored = TagText.Lookup(new Configuration.PluginConfiguration { IgnoredTags = TagText.DefaultIgnored + ",\n 4K \n Watched with Dad,," });

        var text = TagText.Build(["heist", "duringcreditsstinger", "Based On Novel Or Book", "4k", "Port Ellis", "HEIST", " ", "watched with dad", "casino"], ignored);

        Assert.Equal("heist, Port Ellis, casino", text);
        Assert.Null(TagText.Build(["aftercreditsstinger", "sequel"], ignored));
        Assert.Null(TagText.Build(null, ignored));
        Assert.Equal("aftercreditsstinger, sequel", TagText.Build(["aftercreditsstinger", "sequel"])); // nothing ignored unless listed
    }

    [Fact]
    public void TheOldLeaveOutSettingIsStillHonoured()
    {
        var ignored = TagText.Ignored(new Configuration.PluginConfiguration { ExcludedEmbeddingTags = "4K" });

        Assert.Contains("4k", ignored);
        Assert.Contains("*stinger", ignored); // defaults still there
    }

    [Fact]
    public void AnEmptyListIgnoresNothing()
    {
        Assert.Empty(TagText.Ignored(new Configuration.PluginConfiguration { IgnoredTags = string.Empty }));
    }

    [Fact]
    public void SimilarTagsScoreInTheIndexWithAnExplanation()
    {
        var source = new ItemFeatures(Guid.NewGuid(), "Ember");
        var other = new ItemFeatures(Guid.NewGuid(), "Thief");
        var index = FeatureIndex.Build([source, other]);
        var weights = new SimilarityWeights { SimilarTags = 10, Plot = 20 };

        var result = Assert.Single(index.Score(source, new ScoreRequest
        {
            Explain = true,
            SimilarTags = new Dictionary<Guid, double> { [other.Id] = 0.5 },
            Plot = new Dictionary<Guid, double> { [other.Id] = 0.25 }
        }, weights));

        Assert.Equal(5 + 5, result.Score, 6);
        Assert.Contains(result.Reasons!, r => r.Reason == "Meilisearch tag similarity (50% of the way to identical)" && r.Points == 5);
        Assert.Contains(result.Reasons!, r => r.Reason.StartsWith("Meilisearch plot similarity", StringComparison.Ordinal) && r.Points == 5);
        Assert.Equal(0, SimilarityWeights.FromConfiguration(new Configuration.PluginConfiguration { UseSimilarTags = false }).SimilarTags);
    }

    [Fact]
    public void ScoresAreRescaledAgainstTheMedianNeighbour()
    {
        var hits = Enumerable.Range(0, 100).Select(i => new SimilarHit("d" + i, 0.80 + (i * 0.001))).ToList();
        hits.Add(new SimilarHit("near-identical", 0.98));

        var shares = PlotScores.Rescale(hits);

        var median = 0.85;
        Assert.Equal((0.98 - median) / (1 - median), shares["near-identical"], 6);
        Assert.Equal(50, shares.Count); // 49 above the median, plus the near-identical one
        Assert.DoesNotContain("d0", shares.Keys);
        Assert.All(shares.Values, v => Assert.InRange(v, 0, 1));
    }

    [Fact]
    public void RescalingHandlesTinyAndDegenerateLists()
    {
        Assert.Empty(PlotScores.Rescale([]));
        Assert.Empty(PlotScores.Rescale([new SimilarHit("only", 0.9)]));
        Assert.Empty(PlotScores.Rescale([new SimilarHit("a", 1), new SimilarHit("b", 1)]));
        Assert.Equal(new[] { "b" }, PlotScores.Rescale([new SimilarHit("a", 0.8), new SimilarHit("b", 0.9)]).Keys);
    }

    [Fact]
    public void TheSettingsCheckIgnoresUnrelatedSettings()
    {
        var current = MeiliClient.DesiredSettings(Model);
        current["filterableAttributes"] = new JsonArray("genre", "type");
        current["rankingRules"] = new JsonArray("words");

        Assert.True(MeiliClient.SettingsMatch(current, Model));
        Assert.False(MeiliClient.SettingsMatch(current, "other/model"));
        Assert.False(MeiliClient.SettingsMatch(new JsonObject(), Model));
        Assert.False(MeiliClient.SettingsMatch(null, Model));
    }

    [Fact]
    public void PlotNeighboursScoreInTheIndexWithAnExplanation()
    {
        var source = new ItemFeatures(Guid.NewGuid(), "The Vault Job");
        var heist = new ItemFeatures(Guid.NewGuid(), "The Vault Job Again");
        var other = new ItemFeatures(Guid.NewGuid(), "Rust Bucket");
        var index = FeatureIndex.Build([source, heist, other]);
        var weights = new SimilarityWeights { Plot = 20 };
        var plot = new Dictionary<Guid, double> { [heist.Id] = 0.5, [source.Id] = 1, [Guid.NewGuid()] = 0.9 };

        var result = Assert.Single(index.Score(source, new ScoreRequest { Plot = plot, Explain = true }, weights));

        Assert.Equal("The Vault Job Again", result.Name);
        Assert.Equal(10, result.Score, 6);
        Assert.Equal("Meilisearch plot similarity (50% of the way to identical)", Assert.Single(result.Reasons!).Reason);
    }

    [Fact]
    public void PlotIsIgnoredWhenSwitchedOff()
    {
        var source = new ItemFeatures(Guid.NewGuid(), "A");
        var other = new ItemFeatures(Guid.NewGuid(), "B");
        var index = FeatureIndex.Build([source, other]);

        Assert.Empty(index.Score(source, new ScoreRequest { Plot = new Dictionary<Guid, double> { [other.Id] = 1 } }, new SimilarityWeights()));
        Assert.Equal(0, SimilarityWeights.FromConfiguration(new Configuration.PluginConfiguration { UsePlot = false }).Plot);
    }

    [Fact]
    public void TagListsKeepQuotedCommas()
    {
        var tags = TagText.Parse("heist, \"based on song, poem or rhyme\",casino\n\"unclosed, quote\nlast");
        Assert.Equal(["based on song, poem or rhyme", "casino", "heist", "last", "unclosed, quote"], tags.Order(StringComparer.Ordinal));

        var ignored = TagText.Ignored(new Configuration.PluginConfiguration { IgnoredTags = "\"based on song, poem or rhyme\"" });
        Assert.Contains("Based on song, poem or rhyme", ignored);
        Assert.DoesNotContain("based on song", ignored);
        Assert.DoesNotContain("poem or rhyme", ignored);
    }

    [Fact]
    public void TagImportanceReadsANumberAfterAnEqualsSign()
    {
        var importance = TagText.ParseImportance("sequel, kidnapping = 0.3\nHeist=2, \"a = b\" = 1.5, huge = 50, negative = -1, broken = lots, \"x, y\"");

        Assert.Equal(0, importance["Sequel"]);
        Assert.Equal(0.3, importance["kidnapping"]);
        Assert.Equal(2, importance["heist"]);
        Assert.Equal(1.5, importance["a = b"]);        // quoted, so the first "=" is part of the tag
        Assert.Equal(50, importance["huge"]);          // no upper limit
        Assert.Equal(0, importance["negative"]);       // floored
        Assert.False(importance.ContainsKey("broken")); // a number that doesn't parse skips the entry
        Assert.Equal(0, importance["x, y"]);
    }

    [Fact]
    public void TagPatternsUseAStarForAnyText()
    {
        var importance = new Scoring.TagImportance(TagText.ParseImportance(
            "* director, *stinger, based on * = 0.5, based on novel* = 0.2, based on novel or book = 3, (film)*. = 2, a* = 4, *b = 5"));

        Assert.Equal(0, importance.For("Woman Director"));
        Assert.Equal(0, importance.For("duringcreditsstinger"));
        Assert.Equal(0, importance.For("stinger"));                 // "*" can stand for nothing
        Assert.Equal(1, importance.For("director"));                // "* director" needs the space
        Assert.Equal(0.5, importance.For("based on manga"));
        Assert.Equal(0.2, importance.For("based on novel"));        // the longer pattern wins
        Assert.Equal(3, importance.For("Based on novel or book"));  // a tag written out in full beats any pattern
        Assert.Equal(2, importance.For("(film)x."));               // other characters are taken literally
        Assert.Equal(1, importance.For("(film)xy"));
        Assert.Equal(5, importance.For("ab"));                      // equal length: the one listed last
        Assert.Equal(1, importance.For("heist"));
    }

    [Fact]
    public void TheDefaultsIgnoreHowAFilmWasMadeButNotWhatItsAbout()
    {
        var defaults = TagText.Lookup(new Configuration.PluginConfiguration());

        foreach (var tag in new[]
        {
            "duringcreditsstinger", "aftercreditsstinger", "post-credits scene", "mid-credits scene", "woman director", "female director",
            "based on novel or book", "based on comic", "based on song, poem or rhyme", "based on manga", "based on video game", "sequel", "imax"
        })
        {
            Assert.Equal(0, defaults.For(tag));
        }

        foreach (var tag in new[] { "based on true story", "based on real person", "director", "heist", "time travel" })
        {
            Assert.Equal(1, defaults.For(tag));
        }

        // TMDb's mood keywords count half, without being on the list itself.
        foreach (var tag in new[] { "absurd", "Hopeful", "matter of fact", "mean spirited", "cliché", "zealous" })
        {
            Assert.Equal(0.5, defaults.For(tag));
        }

        Assert.Equal(193, TagText.Moods.Count);
        Assert.DoesNotContain("absurd", TagText.DefaultIgnored, StringComparison.Ordinal);
    }

    [Fact]
    public void TheListOverridesAMoodsDefault()
    {
        var importance = TagText.Lookup(new Configuration.PluginConfiguration { IgnoredTags = "absurd = 2, hope* = 1, sinister" });

        Assert.Equal(2, importance.For("absurd"));
        Assert.Equal(1, importance.For("hopeful"));   // a pattern counts too
        Assert.Equal(0, importance.For("sinister"));
        Assert.Equal(0.5, importance.For("ominous")); // not on the list: the mood default
        Assert.Equal(1, importance.For("heist"));
    }

    [Fact]
    public void TheMoodSettingSetsTheDefault()
    {
        Assert.Equal(1, TagText.Lookup(new Configuration.PluginConfiguration { MoodImportance = 1 }).For("ominous"));
        Assert.Equal(1000, TagText.Lookup(new Configuration.PluginConfiguration { MoodImportance = 1000 }).For("ominous"));
        Assert.Equal(0.5, TagText.Lookup(new Configuration.PluginConfiguration { MoodImportance = double.NaN }).For("ominous"));

        // At 0 the moods are ignored, which also takes them out of the Meilisearch tags text.
        var off = new Configuration.PluginConfiguration { MoodImportance = 0 };
        Assert.Equal(0, TagText.Lookup(off).For("ominous"));
        Assert.Equal("heist", TagText.Build(["heist", "Ominous"], TagText.Lookup(off)));
        Assert.Equal("heist, Ominous", TagText.Build(["heist", "Ominous"], TagText.Lookup(new Configuration.PluginConfiguration())));
        Assert.NotEqual(PlotService.SyncSettingsKey(new Configuration.PluginConfiguration()), PlotService.SyncSettingsKey(off));
        Assert.Equal(PlotService.SyncSettingsKey(new Configuration.PluginConfiguration()), PlotService.SyncSettingsKey(new Configuration.PluginConfiguration { MoodImportance = 2 }));
    }

    [Fact]
    public void TagPatternsLeaveTagsOutOfTheEmbedding()
    {
        var config = new Configuration.PluginConfiguration { IgnoredTags = "*stinger, based on *, kidnapping = 0.3" };

        Assert.Equal("heist, kidnapping", TagText.Build(["heist", "aftercreditsstinger", "Based on manga", "kidnapping"], TagText.Lookup(config)));
    }

    [Fact]
    public void OnlyTagsAtImportanceZeroLeaveTheEmbedding()
    {
        var config = new Configuration.PluginConfiguration { IgnoredTags = "sequel, kidnapping = 0.3", ExcludedEmbeddingTags = "4K" };

        Assert.Equal(["4K", "sequel"], TagText.Ignored(config).Order(StringComparer.Ordinal));
        Assert.Equal("heist, kidnapping", TagText.Build(["heist", "sequel", "kidnapping", "4k"], TagText.Ignored(config)));
    }
}
