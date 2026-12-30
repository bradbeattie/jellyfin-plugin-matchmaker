using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>A title, ready to compare with others for versions of the same story.</summary>
internal sealed class TitleWords
{
    // A shorter single word starts too many unrelated titles: "It" and "It Happened One Night".
    private const int MinLetters = 4;

    private static readonly string[] _subtitleMarks = [":", " - ", " – ", " — "];

    private readonly string _name;
    private readonly string[] _all;
    private readonly string[] _main;

    /// <summary>
    /// Initializes a new instance of the <see cref="TitleWords"/> class.
    /// </summary>
    /// <param name="name">The title.</param>
    public TitleWords(string name)
    {
        _name = name;
        _all = Split(name);
        _main = Split(name.Split(_subtitleMarks, 2, StringSplitOptions.None)[0]);
    }

    /// <summary>
    /// Whether two titles are the same, or one is the start of the other, as in "Nosferatu" and
    /// "Nosferatu the Vampyre". Case, accents, punctuation, a leading article and a subtitle don't count.
    /// </summary>
    /// <param name="other">The other title.</param>
    /// <returns>True if so.</returns>
    public bool Matches(TitleWords other)
    {
        if (_all.Length == 0 || other._all.Length == 0)
        {
            return string.Equals(_name, other._name, StringComparison.OrdinalIgnoreCase); // "???"
        }

        // Joined up, so "Spider-Man" and "Spiderman" are the same.
        return string.Concat(_all) == string.Concat(other._all)
            || Starts(_all, other._all) || Starts(other._all, _all)
            || Starts(_main, other._all) || Starts(other._main, _all);
    }

    // Whole words only, so "Alien" doesn't start "Alienated".
    private static bool Starts(string[] start, string[] title)
        => (start.Length > 1 || (start.Length == 1 && start[0].Length >= MinLetters))
            && start.Length <= title.Length
            && start.AsSpan().SequenceEqual(title.AsSpan(0, start.Length));

    private static string[] Split(string name)
    {
        var words = CharacterIndex.Words(name);
        return [.. words.Count > 1 && words[0] is ("the" or "a" or "an") ? words.Skip(1) : words];
    }
}
