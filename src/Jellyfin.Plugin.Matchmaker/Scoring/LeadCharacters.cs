using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>Tells whether two titles have a lead character in common, as remakes and adaptations do.</summary>
internal static partial class LeadCharacters
{
    /// <summary>How many of the top-billed actors play leads.</summary>
    public const int Count = 5;

    // Unnamed characters. Two films that each have a "Mother" or a "Young Man" don't share a character.
    private static readonly HashSet<string> _notNames = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "old", "older", "young", "younger", "little", "man", "woman", "boy", "girl", "kid", "child",
        "mother", "father", "mom", "mum", "dad", "brother", "sister", "son", "daughter", "husband", "wife",
        "grandmother", "grandfather", "grandma", "grandpa", "uncle", "aunt", "friend", "stranger",
        "king", "queen", "prince", "princess", "doctor", "nurse", "teacher", "captain", "detective", "inspector",
        "officer", "policeman", "cop", "sheriff", "soldier", "priest", "killer", "driver",

        // Notes about the credit. In brackets they're already gone; these are for credits without them.
        "voice", "uncredited", "archive", "footage"
    };

    /// <summary>
    /// Whether at least half of the leads play themselves, as in stand-up specials, concerts and
    /// documentaries. One celebrity cameo in a drama isn't enough.
    /// </summary>
    /// <param name="credits">The credited lead characters.</param>
    /// <returns>True if so.</returns>
    public static bool AreThemselves(IReadOnlyList<string> credits)
        => credits.Count > 0 && credits.Count(c => SelfPattern().IsMatch(c)) * 2 >= credits.Count;

    /// <summary>The names among some credits, ready to compare.</summary>
    /// <param name="credits">The credited characters.</param>
    /// <returns>Each name as its words. Unnamed characters are left out.</returns>
    public static IReadOnlyList<string[]> Names(IEnumerable<string> credits)
        => [.. credits
            .SelectMany(CharacterIndex.Parts)
            .Select(p => p.Words.Where(w => !_notNames.Contains(w)).ToArray())
            .Where(words => words.Length > 0)];

    /// <summary>
    /// Whether any name appears on both sides. Credits vary, so "Scrooge" matches "Ebenezer
    /// Scrooge", and "Danny Ocean" matches "Daniel Ocean". A shared first name isn't enough when
    /// both have surnames.
    /// </summary>
    /// <param name="a">One title's names.</param>
    /// <param name="b">The other title's names.</param>
    /// <returns>True if they share one.</returns>
    public static bool Shared(IReadOnlyList<string[]> a, IReadOnlyList<string[]> b)
        => a.Any(x => b.Any(y => Same(x, y)));

    private static bool Same(string[] a, string[] b)
        => a.Length == 1 || b.Length == 1
            ? a.Intersect(b, StringComparer.Ordinal).Any()
            : a[^1] == b[^1] || !a.Except(b, StringComparer.Ordinal).Any() || !b.Except(a, StringComparer.Ordinal).Any();

    // "Self", "Himself (archive footage)" and "Self - Host", but not "Self-Defence Instructor".
    [GeneratedRegex(@"^\s*(self|himself|herself|themself|themselves)\b(?!-\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SelfPattern();
}
