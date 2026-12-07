using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>
/// Compares titles by their words. Each word is weighted by how rare it is in the library, so
/// "Dune" and "Dune: Part Two" match well, while "The Matrix" and "The Mummy" barely match.
/// The similarity is a weighted Dice coefficient: twice the weight of the shared words, divided
/// by the weight of both titles' words.
/// </summary>
internal sealed class TitleIndex
{
    /// <summary>The least similarity that counts. Below it, two titles only share filler words.</summary>
    public const double Threshold = 0.5;

    private static readonly Dictionary<string, string> _numerals = new(StringComparer.Ordinal)
    {
        ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9",
        ["one"] = "1", ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5",
        ["six"] = "6", ["seven"] = "7", ["eight"] = "8", ["nine"] = "9", ["ten"] = "10"
    };

    private readonly int _documentCount;
    private readonly Dictionary<string, int[]> _postings;
    private readonly string[][] _words;

    private TitleIndex(int documentCount, Dictionary<string, int[]> postings, string[][] words)
    {
        _documentCount = documentCount;
        _postings = postings;
        _words = words;
    }

    /// <summary>Builds the index; document i is title i.</summary>
    /// <param name="titles">Each title's name.</param>
    /// <returns>The index.</returns>
    public static TitleIndex Build(IReadOnlyList<string> titles)
    {
        var words = new string[titles.Count][];
        var postings = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var d = 0; d < titles.Count; d++)
        {
            words[d] = Words(titles[d]);
            foreach (var word in words[d])
            {
                if (!postings.TryGetValue(word, out var list))
                {
                    list = [];
                    postings[word] = list;
                }

                list.Add(d);
            }
        }

        return new TitleIndex(
            titles.Count,
            postings.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal),
            words);
    }

    /// <summary>Scores every title whose name is close to the source's.</summary>
    /// <param name="title">The source's name.</param>
    /// <param name="skip">Titles to leave out (the source and its copies).</param>
    /// <returns>For each title at or above <see cref="Threshold"/>, its similarity (0–1).</returns>
    public Dictionary<int, double> Score(string title, IReadOnlySet<int> skip)
    {
        var result = new Dictionary<int, double>();
        var source = Words(title);
        if (source.Length == 0 || _documentCount == 0)
        {
            return result;
        }

        var sourceWeight = source.Sum(Weight);
        var shared = new Dictionary<int, double>();
        foreach (var word in source)
        {
            if (!_postings.TryGetValue(word, out var documents))
            {
                continue;
            }

            var weight = Weight(word);
            foreach (var document in documents)
            {
                if (!skip.Contains(document))
                {
                    shared[document] = shared.GetValueOrDefault(document) + weight;
                }
            }
        }

        foreach (var (document, weight) in shared)
        {
            var total = sourceWeight + _words[document].Sum(Weight);
            var similarity = total > 0 ? Math.Min(1, 2 * weight / total) : 0;
            if (similarity >= Threshold)
            {
                result[document] = similarity;
            }
        }

        return result;
    }

    /// <summary>The words a title shares with the source, in the source's order (for explanations).</summary>
    /// <param name="title">The source's name.</param>
    /// <param name="document">The title.</param>
    /// <returns>The shared words, normalised.</returns>
    public IReadOnlyList<string> Shared(string title, int document)
        => [.. Words(title).Where(w => Array.IndexOf(_words[document], w) >= 0)];

    /// <summary>
    /// Reduces a title to its distinct words: lower case, without accents or apostrophes, with
    /// Roman numerals (II to IX, but not the ambiguous I, V and X) and number words up to ten as
    /// digits, and with a plural "s" dropped from longer words. So "Rocky II" and "Rocky Two" both
    /// give "rocky", "2", and "Aliens" gives "alien".
    /// </summary>
    /// <param name="title">The title.</param>
    /// <returns>The distinct words, in order.</returns>
    internal static string[] Words(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return [];
        }

        var decomposed = title.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’')
            {
                continue;
            }

            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return sb.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(Canonical)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static string Canonical(string word)
    {
        if (_numerals.TryGetValue(word, out var digits))
        {
            return digits;
        }

        // "Aliens" → "alien", but "Glass" and "Bus" stay as they are.
        return word.Length >= 4 && word[^1] == 's' && word[^2] != 's' && !char.IsDigit(word[^2])
            ? word[..^1]
            : word;
    }

    // BM25's idf, kept positive. A word no indexed title has (the source isn't indexed) counts as unique.
    private double Weight(string word)
    {
        var df = _postings.TryGetValue(word, out var documents) ? documents.Length : 1;
        return Math.Log(1 + ((_documentCount - df + 0.5) / (df + 0.5)));
    }
}
