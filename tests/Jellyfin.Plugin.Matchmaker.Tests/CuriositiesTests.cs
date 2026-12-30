using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Matchmaker.Plot;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class CuriositiesTests
{
    private const string Heist = "thieves plan elaborate casino heist";

    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    private static ItemFeatures Film(int n) => new(Id(n), "Film " + n);

    private static async Task<(FakeMeilisearch Server, MeiliClient Client)> Synced(params (int Id, string Overview)[] plots)
    {
        var server = new FakeMeilisearch();
        var client = new MeiliClient(new HttpClient(server), new Uri("http://meili.test"), null, "plots");
        await client.EnsureIndexAsync(CancellationToken.None);
        await client.EnsureSettingsAsync("model", CancellationToken.None);
        await client.UpsertAsync([.. plots.Select(p => new PlotDocument(Id(p.Id).ToString("N"), "Movie", null, p.Overview))], CancellationToken.None);
        return (server, client);
    }

    private static async Task<List<string>> Pairs(MeiliClient client, int count, params ItemFeatures[] films)
        => [.. (await Curiosities.SimilarPlotsAsync(client, FeatureIndex.Build(films), count, CancellationToken.None))
            .Select(p => p.First.Name + " + " + p.Second.Name)];

    [Fact]
    public async Task ListsEachPairOnceClosestFirst()
    {
        var (_, client) = await Synced(
            (1, Heist), (2, "lonely robot cleans abandoned planet"), (3, Heist + " again"), (4, "lonely robot explores distant ocean"));

        var pairs = await Pairs(client, 2, Film(1), Film(2), Film(3), Film(4));

        Assert.Equal(["Film 1 + Film 3", "Film 2 + Film 4"], pairs);
    }

    [Fact]
    public async Task LeavesOutCopiesAndFilmsOfTheSameCollection()
    {
        var (_, client) = await Synced((1, Heist), (2, Heist), (3, Heist), (4, Heist + " again"));
        ItemFeatures original = Film(1).With(Dimension.Collection, "9"), copy = Film(2).With(Dimension.Collection, "9");
        original.ExternalIds = copy.ExternalIds = ["imdb:tt1"];
        var sequel = Film(3).With(Dimension.Collection, "9");

        var pairs = await Pairs(client, 10, original, copy, sequel, Film(4));

        // The two copies count as one film, so film 4 pairs with it once.
        Assert.Equal(2, pairs.Count);
        Assert.All(pairs, p => Assert.Contains("Film 4", p, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SkipsFilmsThatAreMissingFromEitherSide()
    {
        // Film 3 has no description, and film 4 has left the library since the last sync.
        var (_, client) = await Synced((1, Heist), (2, Heist), (4, Heist));

        Assert.Equal(["Film 1 + Film 2"], await Pairs(client, 10, Film(1), Film(2), Film(3)));
    }

    [Fact]
    public async Task ReportsAMissingIndex()
    {
        var client = new MeiliClient(new HttpClient(new FakeMeilisearch()), new Uri("http://meili.test"), null, "plots");

        var error = await Assert.ThrowsAsync<MeiliException>(() => Pairs(client, 10, Film(1), Film(2)));
        Assert.Equal("index_not_found", error.Code);
    }
}
