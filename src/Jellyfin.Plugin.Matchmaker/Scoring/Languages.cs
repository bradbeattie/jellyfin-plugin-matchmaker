using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>
/// Puts original languages into one form. TMDb supplies ISO 639-1 codes ("ko"), while OMDb and
/// NFO files can supply English names ("Korean"); both become the code, so they match.
/// </summary>
public static class Languages
{
    // TMDb's codes that aren't ISO 639-1, and its marker for "no language".
    private static readonly Dictionary<string, string> _tmdbOnly = new(StringComparer.Ordinal)
    {
        ["cn"] = "Cantonese"
    };

    private static readonly HashSet<string> _none = new(StringComparer.Ordinal) { "xx", "zxx", "und", "none", "no language" };

    private static readonly ConcurrentDictionary<string, string?> _keys = new(StringComparer.Ordinal);

    private static readonly Lazy<Dictionary<string, string>> _byEnglishName = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in SafeNeutralCultures())
        {
            var code = culture.TwoLetterISOLanguageName;
            if (code.Length == 2 && !string.IsNullOrEmpty(culture.EnglishName))
            {
                map.TryAdd(culture.EnglishName, code);
            }
        }

        foreach (var (code, name) in _tmdbOnly)
        {
            map.TryAdd(name, code);
        }

        return map;
    });

    /// <summary>
    /// The comparable form of a language: a lower-case ISO 639-1 code where one is known, else the
    /// lower-case text. Null for blanks and for "no language".
    /// </summary>
    /// <param name="value">A code or an English name.</param>
    /// <returns>The key, or null.</returns>
    public static string? Key(string? value)
    {
        var text = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return _keys.GetOrAdd(text, static t =>
        {
            if (_none.Contains(t))
            {
                return null;
            }

            if (_tmdbOnly.ContainsKey(t))
            {
                return t;
            }

            if (t.Length is 2 or 3 && Culture(t) is { } culture && culture.TwoLetterISOLanguageName.Length == 2)
            {
                return culture.TwoLetterISOLanguageName;
            }

            return _byEnglishName.Value.TryGetValue(t, out var code) ? code : t;
        });
    }

    /// <summary>The English name for a language key ("ko" → "Korean"), or the key itself.</summary>
    /// <param name="key">A key from <see cref="Key"/>.</param>
    /// <returns>A name to show.</returns>
    public static string DisplayName(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_tmdbOnly.TryGetValue(key, out var name))
        {
            return name;
        }

        return key.Length is 2 or 3 && Culture(key) is { } culture && !string.IsNullOrEmpty(culture.EnglishName)
            ? culture.EnglishName
            : key;
    }

    // Null when the code is unknown, or when the server runs without culture data.
    private static CultureInfo? Culture(string code)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(code);
            return culture.ThreeLetterISOLanguageName == "ivl" ? null : culture;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static IEnumerable<CultureInfo> SafeNeutralCultures()
    {
        try
        {
            return CultureInfo.GetCultures(CultureTypes.NeutralCultures).Where(c => !string.IsNullOrEmpty(c.Name)).ToList();
        }
        catch (CultureNotFoundException)
        {
            return [];
        }
    }
}
