using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Jellyfin.Plugin.Matchmaker.Api;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Plot;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class SimilarityLookupsTests
{
    private static async Task<int> Asked(PluginConfiguration a, PluginConfiguration b, EmbeddingChannel? second = null)
    {
        var lookups = new SimilarityLookups();
        var asked = 0;
        Task<IReadOnlyDictionary<Guid, double>?> Ask()
        {
            asked++;
            return Task.FromResult<IReadOnlyDictionary<Guid, double>?>(null);
        }

        await lookups.Neighbours(a, EmbeddingChannel.Plot, Ask);
        await lookups.Neighbours(b, second ?? EmbeddingChannel.Plot, Ask);
        return asked;
    }

    [Fact]
    public void ReadsTheLibraryOnce()
    {
        var lookups = new SimilarityLookups();
        var reads = 0;
        HashSet<Guid> Read()
        {
            reads++;
            return [];
        }

        Assert.Same(lookups.Allowed(Read), lookups.Allowed(Read));
        Assert.Equal(1, reads);

        // What the user may see and what they've watched are separate.
        lookups.Played(Read);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task SettingsThatOnlyChangeScoringShareAnAnswer()
        => Assert.Equal(1, await Asked(new PluginConfiguration(), new PluginConfiguration { MinimumScore = 99 }));

    [Fact]
    public async Task SettingsThatChangeTheQuestionAskAgain()
    {
        var plain = new PluginConfiguration { UsePlot = true };
        Assert.Equal(2, await Asked(plain, new PluginConfiguration { UsePlot = false }));
        Assert.Equal(2, await Asked(plain, new PluginConfiguration { UsePlot = true, PlotIndexName = "other" }));
        Assert.Equal(2, await Asked(plain, new PluginConfiguration { UsePlot = true, PlotUseMeilisearchPlugin = !plain.PlotUseMeilisearchPlugin }));
        Assert.Equal(2, await Asked(plain, new PluginConfiguration { UsePlot = true, PlotMeilisearchUrl = "http://other" }));
        Assert.Equal(2, await Asked(plain, plain, EmbeddingChannel.Tags));
    }

    [Fact]
    public async Task TimingsFormatAsAServerTimingHeader()
    {
        var timings = new PreviewTimings();
        timings.Mark("find");
        Assert.Equal(7, await timings.TimeAsync("jellyfin", () => Task.FromResult(7)));
        Assert.Matches(@"^find;dur=\d+\.\d, jellyfin;dur=\d+\.\d, total;dur=\d+\.\d$", timings.ToString());
    }
}
