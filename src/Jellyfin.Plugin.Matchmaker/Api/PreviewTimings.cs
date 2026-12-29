using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Matchmaker.Api;

/// <summary>
/// Times the stages of a preview, for the response's Server-Timing header. "wait" is the time
/// spent waiting for Jellyfin's list after the scoring finished; "jellyfin" is the whole time
/// that list took, which overlaps the other stages.
/// </summary>
public sealed class PreviewTimings
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly List<(string Name, TimeSpan Duration)> _stages = [];
    private long _last = Stopwatch.GetTimestamp();

    /// <summary>Records the time since the previous mark.</summary>
    /// <param name="name">The stage that just ended.</param>
    public void Mark(string name)
    {
        var now = Stopwatch.GetTimestamp();
        Add(name, Stopwatch.GetElapsedTime(_last, now));
        _last = now;
    }

    /// <summary>Times a read that is part of another stage.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="name">The read.</param>
    /// <param name="read">The read itself.</param>
    /// <returns>Its result.</returns>
    public T Time<T>(string name, Func<T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var start = Stopwatch.GetTimestamp();
        var result = read();
        Add(name, Stopwatch.GetElapsedTime(start));
        return result;
    }

    /// <summary>Times a call that runs alongside the other stages.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="name">The stage.</param>
    /// <param name="call">The call.</param>
    /// <returns>Its result.</returns>
    public async Task<T> TimeAsync<T>(string name, Func<Task<T>> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var start = Stopwatch.GetTimestamp();
        try
        {
            return await call().ConfigureAwait(false);
        }
        finally
        {
            Add(name, Stopwatch.GetElapsedTime(start));
        }
    }

    /// <summary>Formats the stages and the total as a Server-Timing header value.</summary>
    /// <returns>The value, in milliseconds.</returns>
    public override string ToString()
    {
        lock (_stages)
        {
            return string.Join(", ", _stages
                .Append(("total", Stopwatch.GetElapsedTime(_start)))
                .Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.Item1};dur={s.Item2.TotalMilliseconds:F1}")));
        }
    }

    private void Add(string name, TimeSpan duration)
    {
        lock (_stages)
        {
            _stages.Add((name, duration));
        }
    }
}
