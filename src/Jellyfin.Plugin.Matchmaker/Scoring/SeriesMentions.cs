using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>
/// The series that a film's title and description mention, so that films of one series can be
/// recognised when their titles differ.
/// </summary>
internal sealed partial class SeriesMentions
{
    // Names that are also film titles, but that say nothing about a series.
    private static readonly HashSet<string> _notSeries = new(StringComparer.Ordinal)
    {
        // Nationalities
        "american", "british", "english", "irish", "scottish", "french", "german", "italian", "spanish", "russian",
        "chinese", "japanese", "korean", "indian", "mexican", "canadian", "australian", "african", "european", "asian",

        // Countries and continents
        "america", "england", "ireland", "scotland", "france", "germany", "italy", "spain", "russia", "china", "japan",
        "korea", "india", "mexico", "canada", "australia", "africa", "europe", "asia", "brazil",

        // Cities
        "new york", "new york city", "manhattan", "brooklyn", "los angeles", "hollywood", "las vegas", "vegas", "chicago", "boston",
        "philadelphia", "miami", "san francisco", "washington", "detroit", "london", "paris", "berlin", "munich",
        "rome", "venice", "madrid", "barcelona", "vienna", "moscow", "tokyo", "hong kong", "shanghai", "sydney",

        // Holidays, days and months
        "christmas", "christmas eve", "halloween", "thanksgiving", "easter", "new years eve", "valentines day",
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday",
        "january", "february", "april", "june", "july", "august", "september", "october", "november", "december"
    };

    private readonly HashSet<string> _all = new(StringComparer.Ordinal);
    private readonly HashSet<string> _asNames = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="SeriesMentions"/> class.
    /// </summary>
    /// <param name="title">The film's title.</param>
    /// <param name="description">Its description, if any.</param>
    /// <param name="seriesNames">Every <see cref="TitleWords.SeriesName"/> in the library.</param>
    public SeriesMentions(string title, string? description, IReadOnlySet<string> seriesNames)
    {
        Find(title, seriesNames, null);
        Find(description ?? string.Empty, seriesNames, _asNames);
    }

    /// <summary>
    /// Whether both films mention the same series, and at least one description uses it as a
    /// name. That tells "Heat" the film from the heat of the night.
    /// </summary>
    /// <param name="other">The other film's mentions.</param>
    /// <returns>True if so.</returns>
    public bool Shares(SeriesMentions other)
        => _asNames.Overlaps(other._all) || other._asNames.Overlaps(_all);

    private void Find(string text, IReadOnlySet<string> seriesNames, HashSet<string>? asNames)
    {
        var words = Read(text);
        for (var start = 0; start < words.Count; start++)
        {
            var before = string.Empty;
            var capitalised = true;
            var insideSentence = false;
            for (var end = start; end < words.Count && end - start < 6; end++)
            {
                var word = words[end];
                capitalised &= word.Capitalised || word.Plain.Length <= 3; // "Lord of the Rings"
                insideSentence |= word.Capitalised && !word.StartsSentence;
                foreach (var name in new[] { before + word.Plain, before + word.Owner }.Distinct())
                {
                    if (seriesNames.Contains(name) && !_notSeries.Contains(name))
                    {
                        _all.Add(name);
                        if (capitalised && insideSentence)
                        {
                            asNames?.Add(name);
                        }
                    }
                }

                before += word.Plain + " ";
            }
        }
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

    // Owner is the word without its "'s", so "Godzilla's" also mentions Godzilla.
    private readonly record struct Word(string Plain, string Owner, bool Capitalised, bool StartsSentence);
}
