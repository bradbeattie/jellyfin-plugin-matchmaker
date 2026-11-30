using System.Threading.Tasks;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class ProviderSuppressionTests
{
    [Fact]
    public async Task TheFlagReachesTheCallAndNothingElse()
    {
        Assert.False(ProviderSuppression.IsSuppressed);

        var release = new TaskCompletionSource();
        var seenByOtherRequest = true;
        var otherRequest = Task.Run(async () =>
        {
            await release.Task;
            seenByOtherRequest = ProviderSuppression.IsSuppressed; // a request already running elsewhere
        });

        var seenInside = await ProviderSuppression.WithoutThisPluginAsync(async () =>
        {
            await Task.Yield();
            release.SetResult();
            await otherRequest;
            return ProviderSuppression.IsSuppressed; // as the plugin's provider would see it, deep in the call
        });

        Assert.True(seenInside);
        Assert.False(seenByOtherRequest);
        Assert.False(ProviderSuppression.IsSuppressed); // undone for the caller afterwards
    }
}
