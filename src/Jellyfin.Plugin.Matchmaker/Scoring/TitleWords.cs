using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>A title, ready to compare with others for versions of one story or parts of one series.</summary>
internal sealed class TitleWords
{
    // A shorter single word starts too many unrelated titles: "It" and "It Happened One Night".
    private const int MinLetters = 4;

    private static readonly string[] _subtitleMarks = [":", " - ", " – ", " — "];

    private static readonly HashSet<string> _versus = new(StringComparer.Ordinal) { "vs", "versus", "v" };

    // Skipped when comparing opening words, so "Night of the …" isn't an opening that means anything.
    private static readonly HashSet<string> _smallWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "and", "or", "in", "on", "at", "to", "for", "from", "with", "by", "is", "vs", "versus", "v"
    };

    private readonly string _name;
    private readonly string[] _all;
    private readonly string[] _opening;

    /// <summary>
    /// Initializes a new instance of the <see cref="TitleWords"/> class.
    /// </summary>
    /// <param name="name">The title.</param>
    public TitleWords(string name)
    {
        _name = name;
        _all = Split(name);
        _opening = [.. _all.Where(w => !_smallWords.Contains(w)).Take(2)];

        // The title up to its subtitle or its "vs."
        var main = Split(name.Split(_subtitleMarks, 2, StringSplitOptions.None)[0]);
        var versus = Array.FindIndex(main, _versus.Contains);
        main = versus > 0 ? main[..versus] : main;
        SeriesName = main.Length > 1 || (main.Length == 1 && main[0].Length >= MinLetters) ? string.Join(' ', main) : null;
    }

    /// <summary>
    /// Gets what the series would be called if this title belongs to one: the title without its
    /// subtitle or "vs." part. Null when that's too short to tell anything.
    /// </summary>
    public string? SeriesName { get; }

    /// <summary>
    /// Whether two titles look like versions of one story or parts of one series: they're the
    /// same, they start with the same series name, or their first two main words are the same.
    /// Case, accents, punctuation and a leading article don't count.
    /// </summary>
    /// <param name="other">The other title.</param>
    /// <param name="seriesNames">Every <see cref="SeriesName"/> in the library. One film called
    /// "Godzilla" is enough to tell that all titles starting with that word belong together.</param>
    /// <returns>True if so.</returns>
    public bool Matches(TitleWords other, IReadOnlySet<string> seriesNames)
    {
        if (_all.Length == 0 || other._all.Length == 0)
        {
            return string.Equals(_name, other._name, StringComparison.OrdinalIgnoreCase); // "???"
        }

        // Joined up, so "Spider-Man" and "Spiderman" are the same.
        if (string.Concat(_all) == string.Concat(other._all)
            || (_opening.Length == 2 && _opening.AsSpan().SequenceEqual(other._opening)))
        {
            return true;
        }

        // Whole words only, so "Alien" doesn't start "Alienated".
        var shared = _all.Zip(other._all).TakeWhile(w => w.First == w.Second).Count();
        return Enumerable.Range(1, shared).Any(n => seriesNames.Contains(string.Join(' ', _all[..n])));
    }

    private static string[] Split(string name)
    {
        var words = CharacterIndex.Words(name);
        return [.. words.Count > 1 && words[0] is ("the" or "a" or "an") ? words.Skip(1) : words];
    }
}
