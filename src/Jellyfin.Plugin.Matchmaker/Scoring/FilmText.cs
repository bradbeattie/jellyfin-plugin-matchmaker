using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>A film's title and description, ready to search for character names.</summary>
internal sealed partial class FilmText
{
    private readonly List<Word> _title;
    private readonly List<Word> _description;

    /// <summary>
    /// Initializes a new instance of the <see cref="FilmText"/> class.
    /// </summary>
    /// <param name="title">The film's title.</param>
    /// <param name="description">Its description, if any.</param>
    public FilmText(string title, string? description)
    {
        _title = Read(title);
        _description = Read(description ?? string.Empty);
    }

    /// <summary>
    /// Whether the title or description has any of these names in full. In the description, a
    /// name needs capital letters, and one of them has to be inside a sentence. That tells Will
    /// the character from "Will they escape?".
    /// </summary>
    /// <param name="names">Names from <see cref="LeadCharacters.Names"/>.</param>
    /// <returns>True if so.</returns>
    public bool MentionsAny(IReadOnlyList<string[]> names)
        => names.Any(name => Has(_title, name, false) || Has(_description, name, true));

    private static bool Has(List<Word> words, string[] name, bool asName)
    {
        for (var start = 0; start + name.Length <= words.Count; start++)
        {
            var matches = true;
            var insideSentence = false;
            for (var i = 0; i < name.Length && matches; i++)
            {
                var word = words[start + i];
                matches = (word.Plain == name[i] || (i == name.Length - 1 && word.Owner == name[i]))
                    && (!asName || word.Capitalised || word.Plain.Length <= 3); // "Vincent van Gogh"
                insideSentence |= word.Capitalised && !word.StartsSentence;
            }

            if (matches && (insideSentence || !asName))
            {
                return true;
            }
        }

        return false;
    }

    private static List<Word> Read(string text)
    {
        var words = new List<Word>();
        var end = 0;
        var startsSentence = true;
        foreach (Match match in WordPattern().Matches(text))
        {
            // After these, a capital letter doesn't have to mean a name.
            startsSentence |= text.AsSpan(end, match.Index - end).IndexOfAny(".!?:…\n\"“«(") >= 0;
            end = match.Index + match.Length;
            if (CharacterIndex.Words(match.Value) is [var plain])
            {
                var owner = PossessivePattern().IsMatch(match.Value) ? plain[..^1] : plain;
                words.Add(new Word(plain, owner, char.IsUpper(match.Value[0]), startsSentence));
                startsSentence = false;
            }
        }

        return words;
    }

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{M}\p{N}]*(['’.][\p{L}\p{N}][\p{L}\p{M}\p{N}]*)*")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"['’]s$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PossessivePattern();

    // Owner is the word without its "'s", so "Batman's" also mentions Batman.
    private readonly record struct Word(string Plain, string Owner, bool Capitalised, bool StartsSentence);
}
