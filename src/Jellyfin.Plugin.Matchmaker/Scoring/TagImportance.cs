using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>
/// The "Tag importance" list, ready to look tags up in. An entry is a tag written out in full or a
/// pattern with "*" standing for any run of characters, such as "* director" or "based on *". A
/// tag written out in full beats any pattern. Among patterns, the one with the most characters
/// besides "*" wins, and on a tie the one listed last. Unlisted tags have importance 1.
/// </summary>
public sealed class TagImportance
{
    private readonly Dictionary<string, double> _exact = new(StringComparer.Ordinal);
    private readonly List<(Regex Pattern, double Value)> _patterns = [];

    /// <summary>Initializes a new instance of the <see cref="TagImportance"/> class.</summary>
    /// <param name="entries">Importance by tag or pattern, in the order listed.</param>
    public TagImportance(IEnumerable<KeyValuePair<string, double>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var patterns = new List<(Regex Pattern, double Value, int Literal, int Order)>();
        var order = 0;
        foreach (var (raw, value) in entries)
        {
            var entry = raw.Trim().ToLowerInvariant();
            if (entry.Length == 0)
            {
                continue;
            }

            if (entry.Contains('*', StringComparison.Ordinal))
            {
                var regex = new Regex(
                    "^" + string.Join(".*", entry.Split('*').Select(Regex.Escape)) + "$",
                    RegexOptions.CultureInvariant | RegexOptions.Singleline);
                patterns.Add((regex, value, entry.Count(c => c != '*'), order++));
            }
            else
            {
                _exact[entry] = value;
            }
        }

        _patterns.AddRange(patterns
            .OrderByDescending(p => p.Literal)
            .ThenByDescending(p => p.Order)
            .Select(p => (p.Pattern, p.Value)));
        Signature = string.Join(
            "\n",
            _exact.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + "=" + e.Value)
                .Concat(_patterns.Select(p => p.Pattern + "=" + p.Value)));
    }

    /// <summary>Gets a list with no entries, where every tag has importance 1.</summary>
    public static TagImportance None { get; } = new([]);

    /// <summary>Gets a value indicating whether the list has no entries.</summary>
    public bool IsEmpty => _exact.Count == 0 && _patterns.Count == 0;

    /// <summary>Gets a text that two lists share only when they say the same thing.</summary>
    public string Signature { get; }

    /// <summary>Looks a tag up.</summary>
    /// <param name="tag">The tag, in any case.</param>
    /// <returns>Its importance: 0 ignores it, 1 is usual.</returns>
    public double For(string tag)
    {
        var key = (tag ?? string.Empty).Trim().ToLowerInvariant();
        if (_exact.TryGetValue(key, out var value))
        {
            return value;
        }

        foreach (var (pattern, patternValue) in _patterns)
        {
            if (pattern.IsMatch(key))
            {
                return patternValue;
            }
        }

        return 1;
    }
}
