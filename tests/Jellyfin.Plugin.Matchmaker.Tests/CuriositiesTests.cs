using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Matchmaker.Api;
using Jellyfin.Plugin.Matchmaker.Plot;
using Jellyfin.Plugin.Matchmaker.Scoring;
using MediaBrowser.Model.Configuration;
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
        => [.. (await Curiosities.SimilarPlotsAsync(client, FeatureIndex.Build(films), null, _ => null, count, CancellationToken.None).LastAsync())
            .Pairs.Select(p => p.First.Name + " + " + p.Second.Name)];

    [Fact]
    public async Task ListsEachPairOnceClosestFirst()
    {
        var (_, client) = await Synced(
            (1, Heist), (2, "lonely robot cleans abandoned planet"), (3, Heist + " again"), (4, "lonely robot explores distant ocean"));

        var pairs = await Pairs(client, 2, Film(1), Film(2), Film(3), Film(4));

        Assert.Equal(["Film 1 + Film 3", "Film 2 + Film 4"], pairs);
    }

    [Fact]
    public async Task CopiesCountAsOneFilm()
    {
        var (_, client) = await Synced((1, Heist), (2, Heist), (3, Heist + " again"));
        ItemFeatures original = Film(1), copy = Film(2);
        original.ExternalIds = copy.ExternalIds = ["imdb:tt1"];

        var pair = Assert.Single(await Pairs(client, 10, original, copy, Film(3)));
        Assert.Contains("Film 3", pair, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LeavesOutPairsFromTheSameCollection()
    {
        var (_, client) = await Synced((1, Heist), (2, Heist), (3, Heist + " again"));

        var pairs = await Pairs(client, 10, Film(1).With(Dimension.Collection, "9"), Film(2).With(Dimension.Collection, "9"), Film(3).With(Dimension.Collection, "8"));

        Assert.Equal(["Film 1 + Film 3", "Film 2 + Film 3"], pairs);
    }

    [Theory]
    [InlineData("The Thing", "The Thing", false)]
    [InlineData("Ocean's 11", "OCEANS 11", false)]
    [InlineData("Nosferatu", "Nosferatu the Vampyre", false)]
    [InlineData("Godzilla vs. Hedorah", "Godzilla vs. Gigan", false)]
    [InlineData("Mothra vs. Godzilla", "The Return of Godzilla", false)]
    [InlineData("The Lost City", "The Lost Boys", true)]
    [InlineData("???", "!!!", true)]
    public async Task LeavesOutFilmsWithTheSameTitle(string first, string second, bool paired)
    {
        var (_, client) = await Synced((1, Heist), (2, Heist));

        Assert.Equal(paired ? 1 : 0, (await Pairs(client, 10, new ItemFeatures(Id(1), first), new ItemFeatures(Id(2), second))).Count);
    }

    [Fact]
    public async Task LeavesOutFilmsWithALeadInCommon()
    {
        var (_, client) = await Synced((1, Heist), (2, Heist), (3, Heist));
        ItemFeatures original = Film(1), remake = Film(2), other = Film(3);
        original.Leads = ["Nora Vance"];
        remake.Leads = ["Eli Stone", "Nora Vance"];
        other.Leads = ["Nora Lind"];

        Assert.Equal(["Film 1 + Film 3", "Film 2 + Film 3"], await Pairs(client, 10, original, remake, other));
    }

    [Fact]
    public async Task LeavesOutFilmsThatNameTheOthersLead()
    {
        var (_, client) = await Synced((1, Heist), (2, Heist), (3, Heist));
        ItemFeatures first = new(Id(1), "Night Falls"), second = new(Id(2), "The Long Way"), other = new(Id(3), "Harbour");
        first.Leads = ["Ed Pike"];
        second.Leads = ["Marrowman (voice)"];
        other.Leads = ["Ada Finch"];
        var plots = new Dictionary<Guid, string> { [Id(1)] = "The city blames Marrowman.", [Id(2)] = "A detective hunts a thief.", [Id(3)] = "A thief hunts." };

        var last = await Curiosities.SimilarPlotsAsync(client, FeatureIndex.Build([first, second, other]), null, id => plots[id], 10, CancellationToken.None).LastAsync();

        Assert.Equal(["Night Falls + Harbour", "The Long Way + Harbour"], last.Pairs.Select(p => p.First.Name + " + " + p.Second.Name));
    }

    [Fact]
    public async Task LeavesOutFilmsWhoseLeadsPlayThemselves()
    {
        var (_, client) = await Synced((1, Heist), (2, Heist), (3, Heist));
        var special = Film(1);
        special.Leads = ["Self"];

        Assert.Equal(["Film 2 + Film 3"], await Pairs(client, 10, special, Film(2), Film(3)));
    }

    [Fact]
    public async Task ALongFranchiseDoesNotHideOtherMatches()
    {
        // Film 31 is further from each franchise film than the other 29 are.
        var (_, client) = await Synced([.. Enumerable.Range(1, 30).Select(n => (n, Heist)), (31, Heist + " again")]);
        var franchise = Enumerable.Range(1, 30).Select(n => Film(n).With(Dimension.Collection, "9"));

        Assert.Equal(10, (await Pairs(client, 10, [.. franchise, Film(31)])).Count);
    }

    [Fact]
    public async Task ReportsTheBestSoFarWhileItWorks()
    {
        var (server, _) = await Synced([.. Enumerable.Range(1, 60).Select(n => (n, Heist + " number" + n))]);
        var client = new MeiliClient(new HttpClient(new Slow(server)), new Uri("http://meili.test"), null, "plots");
        var films = FeatureIndex.Build(Enumerable.Range(1, 60).Select(Film));

        var reports = await Curiosities.SimilarPlotsAsync(client, films, null, _ => null, 3, CancellationToken.None).ToListAsync();

        Assert.True(reports.Count > 1);
        Assert.InRange(reports[0].Checked, 1, 59);
        Assert.All(reports, r => Assert.Equal((60, 3), (r.Total, r.Pairs.Count)));
        Assert.Equal(60, reports[^1].Checked);
    }

    [Fact]
    public async Task StopsAskingWhenNobodyIsReading()
    {
        var (server, _) = await Synced([.. Enumerable.Range(1, 60).Select(n => (n, Heist))]);
        var client = new MeiliClient(new HttpClient(new Slow(server)), new Uri("http://meili.test"), null, "plots");
        var films = FeatureIndex.Build(Enumerable.Range(1, 60).Select(Film));

        await foreach (var _ in Curiosities.SimilarPlotsAsync(client, films, null, _ => null, 3, CancellationToken.None))
        {
            break;
        }

        Assert.InRange(server.Requests.Count(r => r.EndsWith("/similar", StringComparison.Ordinal)), 1, 59);
    }

    [Fact]
    public async Task SkipsFilmsThatAreMissingFromEitherSide()
    {
        // Film 3 has no description, and film 4 has left the library since the last sync.
        var (_, client) = await Synced((1, Heist), (2, Heist), (4, Heist));

        Assert.Equal(["Film 1 + Film 2"], await Pairs(client, 10, Film(1), Film(2), Film(3)));
    }

    [Fact]
    public async Task OnlyLooksAtTheWantedFilms()
    {
        var (server, client) = await Synced((1, Heist), (2, Heist), (3, Heist));
        var films = FeatureIndex.Build([Film(1), Film(2), Film(3)]);

        var last = await Curiosities.SimilarPlotsAsync(client, films, new HashSet<Guid> { Id(1), Id(3) }, _ => null, 10, CancellationToken.None).LastAsync();

        var pair = Assert.Single(last.Pairs);
        Assert.Equal(("Film 1", "Film 3", 2), (pair.First.Name, pair.Second.Name, last.Total));
        Assert.Equal(2, server.Requests.Count(r => r.EndsWith("/similar", StringComparison.Ordinal)));
    }

    [Fact]
    public void ReadsALibrarysTickAsItsSettingsShowIt()
    {
        Assert.True(MatchmakerController.IsTicked(null));
        Assert.True(MatchmakerController.IsTicked(new TypeOptions { SimilarItemProviders = ["TMDb", "Matchmaker"] }));
        Assert.False(MatchmakerController.IsTicked(new TypeOptions { SimilarItemProviders = ["TMDb"], SimilarItemProviderOrder = ["Matchmaker", "TMDb"] }));
        Assert.False(MatchmakerController.IsTicked(new TypeOptions { SimilarItemProviders = [] }));
    }

    [Fact]
    public async Task ReportsAMissingIndex()
    {
        var client = new MeiliClient(new HttpClient(new FakeMeilisearch()), new Uri("http://meili.test"), null, "plots");

        var error = await Assert.ThrowsAsync<MeiliException>(() => Pairs(client, 10, Film(1), Film(2)));
        Assert.Equal("index_not_found", error.Code);
    }

    private sealed class Slow(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(150, cancellationToken);
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
