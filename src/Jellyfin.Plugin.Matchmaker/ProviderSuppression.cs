using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Matchmaker;

/// <summary>
/// Lets the preview ask Jellyfin's own similar-items manager what it would return without this
/// plugin: while the flag is set, this plugin's providers return nothing. The flag travels with
/// one asynchronous call only, so other requests running at the same time are unaffected.
/// </summary>
public static class ProviderSuppression
{
    private static readonly AsyncLocal<bool> _suppressed = new();

    /// <summary>Gets a value indicating whether this plugin should stand aside for the current call.</summary>
    public static bool IsSuppressed => _suppressed.Value;

    /// <summary>Runs an asynchronous call with this plugin standing aside.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="call">The call.</param>
    /// <returns>Its result.</returns>
    public static async Task<T> WithoutThisPluginAsync<T>(Func<Task<T>> call)
    {
        ArgumentNullException.ThrowIfNull(call);

        // Set inside this async method: the change flows into the call and is undone
        // automatically when this method returns, so it never leaks to the caller.
        _suppressed.Value = true;
        return await call().ConfigureAwait(false);
    }
}
