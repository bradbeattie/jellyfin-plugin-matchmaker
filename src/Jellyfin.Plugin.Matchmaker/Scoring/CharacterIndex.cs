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

    // Terms are numbered; everything else is stored per term number, in plain arrays. Each
    // term's postings are in document order, and a document appears once per occurrence.
    private readonly Dictionary<string, int> _termIds;
    private readonly int[][] _postingDocuments;
    private readonly ushort[][] _postingBillings;
    private readonly int[] _documentFrequency;
    private readonly bool[] _isPhrase;
    private readonly ConcurrentDictionary<int, (double[] Lengths, double Average)> _lengthsByHalfAt = new();

    private CharacterIndex(int documentCount, Dictionary<string, int> termIds, int[][] postingDocuments, ushort[][] postingBillings)
    {
        _documentCount = documentCount;
        _termIds = termIds;
        _postingDocuments = postingDocuments;
        _postingBillings = postingBillings;
        _documentFrequency = new int[postingDocuments.Length];
        _isPhrase = new bool[postingDocuments.Length];
        foreach (var (term, id) in termIds)
        {
            _isPhrase[id] = IsPhrase(term);
            var documents = postingDocuments[id];
            for (var i = 0; i < documents.Length; i++)
            {
                if (i == 0 || documents[i] != documents[i - 1])
                {
                    _documentFrequency[id]++;
                }
            }
        }
    }

    /// <summary>Builds the index; document i is title i.</summary>
    /// <param name="titles">Each title's characters.</param>
    /// <returns>The index.</returns>
    public static CharacterIndex Build(IReadOnlyList<IReadOnlyList<CharacterCredit>> titles)
    {
        var termIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var documents = new List<List<int>>();
        var billings = new List<List<ushort>>();
        for (var d = 0; d < titles.Count; d++)
        {
            foreach (var (_, term, billing) in Terms(titles[d]))
            {
                if (!termIds.TryGetValue(term, out var id))
                {
                    id = termIds.Count;
                    termIds[term] = id;
                    documents.Add([]);
                    billings.Add([]);
                }

                documents[id].Add(d);
                billings[id].Add((ushort)Math.Clamp(billing, 0, ushort.MaxValue));
            }
        }

        termIds.TrimExcess();
        return new CharacterIndex(
            titles.Count,
            termIds,
            [.. documents.Select(list => list.ToArray())],
            [.. billings.Select(list => list.ToArray())]);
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
            best += TermScore(DocumentFrequency(term), IsPhrase(term), queryWeight, sourceTf[term], sourceLength, average);
        }

        if (best <= 0)
        {
            return result;
        }

        var raw = new Dictionary<int, double>();
        foreach (var (term, queryWeight) in query)
        {
            if (!_termIds.TryGetValue(term, out var id))
            {
                continue;
            }

            // Postings are in document order, so each title's occurrences are adjacent.
            var documents = _postingDocuments[id];
            var billings = _postingBillings[id];
            var df = _documentFrequency[id];
            var phrase = _isPhrase[id];
            var i = 0;
            while (i < documents.Length)
            {
                var document = documents[i];
                var tf = 0.0;
                for (; i < documents.Length && documents[i] == document; i++)
                {
                    tf += FeatureIndex.Billing(billings[i], halfAt);
                }

                if (!skip.Contains(document))
                {
                    raw[document] = raw.GetValueOrDefault(document) + TermScore(df, phrase, queryWeight, tf, lengths[document], average);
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
        return Terms(source)
            .Where(t => _termIds.TryGetValue(t.Term, out var id) && Array.BinarySearch(_postingDocuments[id], document) >= 0)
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

    /// <summary>Splits text into lowercase words, without accents or the punctuation inside names.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The words.</returns>
    internal static List<string> Words(string text)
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

    private static bool IsPhrase(string term) => term.StartsWith(PhrasePrefix, StringComparison.Ordinal);

    // A term no indexed title has (the source isn't indexed) counts as unique.
    private int DocumentFrequency(string term)
        => _termIds.TryGetValue(term, out var id) ? _documentFrequency[id] : 1;

    private double TermScore(int df, bool phrase, double queryWeight, double tf, double length, double averageLength)
    {
        if (tf <= 0)
        {
            return 0;
        }

        // BM25 idf, kept positive.
        var idf = Math.Log(1 + ((_documentCount - df + 0.5) / (df + 0.5)));
        var norm = averageLength > 0 ? 1 - B + (B * length / averageLength) : 1;
        var boost = phrase ? PhraseBoost : 1;
        return boost * idf * queryWeight * (tf * (K1 + 1) / (tf + (K1 * norm)));
    }

    // Document lengths depend on the billing curve, so they're computed once per setting. A
    // document's length is the billing-weighted count of its words (full names aren't counted).
    private (double[] Lengths, double Average) LengthsFor(int halfAt)
        => _lengthsByHalfAt.GetOrAdd(halfAt, h =>
        {
            var lengths = new double[_documentCount];
            for (var id = 0; id < _postingDocuments.Length; id++)
            {
                if (_isPhrase[id])
                {
                    continue;
                }

                var documents = _postingDocuments[id];
                var billings = _postingBillings[id];
                for (var i = 0; i < documents.Length; i++)
                {
                    lengths[documents[i]] += FeatureIndex.Billing(billings[i], h);
                }
            }

            var withCharacters = lengths.Count(l => l > 0);
            return (lengths, withCharacters > 0 ? lengths.Sum() / withCharacters : 0);
        });
}
