using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>One named character, with the billing position of the actor who plays it.</summary>
/// <param name="Name">The character name as credited ("Dr. Ann Example (voice)").</param>
/// <param name="Billing">The zero-based billing position of the actor.</param>
public readonly record struct CharacterCredit(string Name, int Billing);

/// <summary>
/// BM25 over character names. Each title's characters form a small document of words, plus
/// each full name as a phrase. Term frequencies are weighted by billing (BM25F style), so a
/// lead character counts more than a bit part. Scores are divided by the source's score against
/// itself, giving the share of its character set that the other title has, from 0 to 1.
/// </summary>
internal sealed class CharacterIndex
{
    /// <summary>BM25 term-frequency saturation.</summary>
    public const double K1 = 1.2;

    /// <summary>BM25 length normalisation.</summary>
    public const double B = 0.75;

    /// <summary>How much more a full-name match counts than a single word.</summary>
    public const double PhraseBoost = 2.0;

    private const string PhrasePrefix = "\"";

    // Abbreviated titles vary between credits ("Dr. Example" / "Ann Example"), so they're dropped.
    // Whole-word titles ("Inspector", "Captain") are kept; rarity decides what they're worth.
    private static readonly HashSet<string> _honorifics = new(StringComparer.Ordinal)
    {
        "dr", "mr", "mrs", "ms", "mx", "miss", "sir", "dame", "prof", "capt", "lt", "sgt", "det", "insp", "jr", "sr"
    };

    // Credits that aren't characters.
    private static readonly string[] _notCharacters =
    [
        "self", "himself", "herself", "themselves", "themself", "narrator", "voice", "voices",
        "additional voices", "various", "uncredited", "cameo", "extra", "extras", "host", "guest"
    ];

    private readonly int _documentCount;
    private readonly Dictionary<string, List<Occurrence>> _postings;
    private readonly Dictionary<string, int> _documentFrequency;
    private readonly List<Occurrence>[] _documents;
    private readonly ConcurrentDictionary<int, (double[] Lengths, double Average)> _lengthsByHalfAt = new();

    private CharacterIndex(int documentCount, Dictionary<string, List<Occurrence>> postings, List<Occurrence>[] documents)
    {
        _documentCount = documentCount;
        _postings = postings;
        _documents = documents;
        _documentFrequency = postings.ToDictionary(p => p.Key, p => p.Value.Select(o => o.Document).Distinct().Count(), StringComparer.Ordinal);
    }

    /// <summary>Builds the index; document i is title i.</summary>
    /// <param name="titles">Each title's characters.</param>
    /// <returns>The index.</returns>
    public static CharacterIndex Build(IReadOnlyList<IReadOnlyList<CharacterCredit>> titles)
    {
        var postings = new Dictionary<string, List<Occurrence>>(StringComparer.Ordinal);
        var documents = new List<Occurrence>[titles.Count];
        for (var d = 0; d < titles.Count; d++)
        {
            documents[d] = [];
            foreach (var (_, word, billing) in Terms(titles[d]))
            {
                // Every occurrence points at the one copy of its term held as the key, rather
                // than keeping its own; most of the index's memory is occurrences.
                if (!postings.TryGetValue(word, out var list))
                {
                    list = [];
                    postings[word] = list;
                }

                var term = list.Count > 0 ? list[0].Term : word;
                var occurrence = new Occurrence(d, term, billing);
                documents[d].Add(occurrence);
                list.Add(occurrence);
            }
        }

        return new CharacterIndex(titles.Count, postings, documents);
    }

    /// <summary>
    /// Scores every title against the source's characters.
    /// </summary>
    /// <param name="source">The source's characters.</param>
    /// <param name="halfAt">The billing that counts half (see <see cref="FeatureIndex.Billing"/>).</param>
    /// <param name="skip">Titles to leave out (the source and its copies).</param>
    /// <returns>For each matching title, the share (0–1) of the source's character set it has.</returns>
    public Dictionary<int, double> Score(IReadOnlyList<CharacterCredit> source, int halfAt, IReadOnlySet<int> skip)
    {
        var result = new Dictionary<int, double>();
        var query = QueryWeights(source, halfAt);
        if (query.Count == 0 || _documentCount == 0)
        {
            return result;
        }

        var (lengths, average) = LengthsFor(halfAt);

        // The source scored against itself is the most any title can get.
        var sourceTf = new Dictionary<string, double>(StringComparer.Ordinal);
        var sourceLength = 0.0;
        foreach (var (_, term, billing) in Terms(source))
        {
            var weight = FeatureIndex.Billing(billing, halfAt);
            sourceTf[term] = sourceTf.GetValueOrDefault(term) + weight;
            if (!term.StartsWith(PhrasePrefix, StringComparison.Ordinal))
            {
                sourceLength += weight;
            }
        }

        var best = 0.0;
        foreach (var (term, queryWeight) in query)
        {
            best += TermScore(term, queryWeight, sourceTf[term], sourceLength, average);
        }

        if (best <= 0)
        {
            return result;
        }

        var raw = new Dictionary<int, double>();
        foreach (var (term, queryWeight) in query)
        {
            if (!_postings.TryGetValue(term, out var list))
            {
                continue;
            }

            // Postings are in document order, so each title's occurrences are adjacent.
            var i = 0;
            while (i < list.Count)
            {
                var document = list[i].Document;
                var tf = 0.0;
                for (; i < list.Count && list[i].Document == document; i++)
                {
                    tf += FeatureIndex.Billing(list[i].Billing, halfAt);
                }

                if (!skip.Contains(document))
                {
                    raw[document] = raw.GetValueOrDefault(document) + TermScore(term, queryWeight, tf, lengths[document], average);
                }
            }
        }

        foreach (var (document, score) in raw)
        {
            if (score > 0)
            {
                result[document] = Math.Min(1, score / best);
            }
        }

        return result;
    }

    /// <summary>The source characters that also appear in a title, in billing order (for explanations).</summary>
    /// <param name="source">The source's characters.</param>
    /// <param name="document">The title.</param>
    /// <returns>Display names.</returns>
    public IReadOnlyList<string> Shared(IReadOnlyList<CharacterCredit> source, int document)
    {
        var terms = _documents[document].Select(o => o.Term).ToHashSet(StringComparer.Ordinal);
        return Terms(source)
            .Where(t => terms.Contains(t.Term))
            .Select(t => t.Display)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Splits a credited character into display parts and their terms.</summary>
    /// <param name="credits">The characters.</param>
    /// <returns>(display name, term, billing) for every word and every full name.</returns>
    internal static IEnumerable<(string Display, string Term, int Billing)> Terms(IEnumerable<CharacterCredit> credits)
    {
        foreach (var credit in credits)
        {
            foreach (var (display, words) in Parts(credit.Name))
            {
                foreach (var word in words)
                {
                    yield return (display, word, credit.Billing);
                }

                if (words.Count >= 2)
                {
                    yield return (display, PhrasePrefix + string.Join(' ', words), credit.Billing);
                }
            }
        }
    }

    /// <summary>
    /// Cleans one credit: drops notes in brackets, splits "Name / Alias" into two
    /// characters, skips non-characters ("Himself", "Narrator"), and reduces each to lowercase
    /// words without accents, abbreviated titles, initials or numbers.
    /// </summary>
    /// <param name="name">The credited character.</param>
    /// <returns>Each character's display name and words.</returns>
    internal static IEnumerable<(string Display, List<string> Words)> Parts(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            yield break;
        }

        var withoutNotes = StripBrackets(name);
        foreach (var rawPart in withoutNotes.Split(['/', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var words = Words(rawPart);
            if (words.Count == 0)
            {
                continue;
            }

            var joined = string.Join(' ', words);
            if (_notCharacters.Any(n => joined == n || joined.StartsWith(n + " ", StringComparison.Ordinal)))
            {
                continue;
            }

            words.RemoveAll(w => _honorifics.Contains(w) || w.Length < 2 || w.All(char.IsDigit));
            if (words.Count > 0)
            {
                yield return (rawPart, words);
            }
        }
    }

    private static string StripBrackets(string text)
    {
        var sb = new StringBuilder(text.Length);
        var depth = 0;
        foreach (var c in text)
        {
            if (c is '(' or '[')
            {
                depth++;
            }
            else if (c is ')' or ']')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static List<string> Words(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’' or '.')
            {
                continue; // accents, and joiners inside names: O'Dell → odell, Dr. → dr
            }

            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return [.. sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)];
    }

    // Each query term counts at its best billing in the source (at most 1).
    private Dictionary<string, double> QueryWeights(IReadOnlyList<CharacterCredit> source, int halfAt)
    {
        var query = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (_, term, billing) in Terms(source))
        {
            var weight = FeatureIndex.Billing(billing, halfAt);
            if (weight > query.GetValueOrDefault(term))
            {
                query[term] = weight;
            }
        }

        return query;
    }

    private double TermScore(string term, double queryWeight, double tf, double length, double averageLength)
    {
        if (tf <= 0)
        {
            return 0;
        }

        // BM25 idf, kept positive; a term no indexed title has (the source isn't indexed) counts as unique.
        var df = _documentFrequency.GetValueOrDefault(term, 1);
        var idf = Math.Log(1 + ((_documentCount - df + 0.5) / (df + 0.5)));
        var norm = averageLength > 0 ? 1 - B + (B * length / averageLength) : 1;
        var boost = term.StartsWith(PhrasePrefix, StringComparison.Ordinal) ? PhraseBoost : 1;
        return boost * idf * queryWeight * (tf * (K1 + 1) / (tf + (K1 * norm)));
    }

    // Document lengths depend on the billing curve, so they're computed once per setting.
    private (double[] Lengths, double Average) LengthsFor(int halfAt)
        => _lengthsByHalfAt.GetOrAdd(halfAt, h =>
        {
            var lengths = new double[_documents.Length];
            var withCharacters = 0;
            for (var d = 0; d < _documents.Length; d++)
            {
                foreach (var occurrence in _documents[d])
                {
                    if (!occurrence.Term.StartsWith(PhrasePrefix, StringComparison.Ordinal))
                    {
                        lengths[d] += FeatureIndex.Billing(occurrence.Billing, h);
                    }
                }

                if (lengths[d] > 0)
                {
                    withCharacters++;
                }
            }

            return (lengths, withCharacters > 0 ? lengths.Sum() / withCharacters : 0);
        });

    private readonly record struct Occurrence(int Document, string Term, int Billing);
}
