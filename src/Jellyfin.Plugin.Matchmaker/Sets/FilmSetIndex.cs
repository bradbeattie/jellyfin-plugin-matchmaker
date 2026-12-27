using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Jellyfin.Plugin.Matchmaker.Sets;

/// <summary>
/// Identifies a title by an external provider id. Provider names match Jellyfin's
/// <c>MetadataProvider</c> enum names ("Imdb", "Tmdb", "Tvdb"), and <see cref="ToString"/>
/// gives the same "provider:id" form the feature index uses.
/// </summary>
/// <param name="Provider">The provider name.</param>
/// <param name="Id">The normalised provider id.</param>
public readonly record struct FilmKey(string Provider, string Id)
{
    /// <summary>The Jellyfin provider name for IMDb.</summary>
    public const string ImdbProvider = "Imdb";

    /// <summary>The Jellyfin provider name for TMDb.</summary>
    public const string TmdbProvider = "Tmdb";

    /// <summary>The Jellyfin provider name for TVDb.</summary>
    public const string TvdbProvider = "Tvdb";

    /// <summary>Creates an IMDb key.</summary>
    /// <param name="id">An IMDb id such as tt1234567.</param>
    /// <returns>The key.</returns>
    public static FilmKey Imdb(string id) => new(ImdbProvider, id.Trim().ToLowerInvariant());

    /// <summary>Creates a TMDb key.</summary>
    /// <param name="id">A TMDb movie id such as 12345.</param>
    /// <returns>The key.</returns>
    public static FilmKey Tmdb(string id) => new(TmdbProvider, id.Trim());

    /// <summary>Creates a TVDb key.</summary>
    /// <param name="id">A TVDb series id such as 123456.</param>
    /// <returns>The key.</returns>
    public static FilmKey Tvdb(string id) => new(TvdbProvider, id.Trim());

    /// <summary>
    /// Gets a value indicating whether this id can name a series. TMDb ids in sets are movie ids
    /// (TMDb numbers movies and shows separately), so they never match a series.
    /// </summary>
    public bool AppliesToSeries => Provider != TmdbProvider;

    /// <inheritdoc />
    public override string ToString() => Provider.ToLowerInvariant() + ":" + Id;
}

/// <summary>
/// One group: slots of films. Every film relates to every film in the <em>other</em> slots.
/// </summary>
/// <param name="Name">The group's name.</param>
/// <param name="Line">The 1-based line number where the group starts.</param>
/// <param name="Slots">The slots; films sharing a slot don't relate to each other.</param>
public sealed record FilmGroup(string Name, int Line, IReadOnlyList<IReadOnlyList<FilmKey>> Slots);

/// <summary>One relation from a set: the related title and the group that relates it.</summary>
/// <param name="Key">The related title's id.</param>
/// <param name="Group">The group's name.</param>
public readonly record struct SetRelation(FilmKey Key, string Group);

/// <summary>
/// Parses the group definitions and answers "which films relate to this one?".
/// </summary>
/// <remarks>
/// <para>YAML (preferred): group names mapped to lists of ids. A nested list is a slot whose
/// films relate to the rest of the group but not to each other.</para>
/// <code>
/// Same story, told twice: [tt1111111, tt2222222]
/// Lead actor's later role:
///   - [tt3333333, tt4444444]   # Film A, Film B
///   - tt5555555                # Film C
/// </code>
/// <para>The older one-line format (<c>tt1, tt2/tt3  # name</c>) is still accepted; it is
/// detected automatically.</para>
/// </remarks>
public sealed partial class FilmSetIndex
{
    /// <summary>Format name for YAML definitions.</summary>
    public const string YamlFormat = "YAML";

    /// <summary>Format name for the one-line-per-group definitions.</summary>
    public const string LinesFormat = "one-line";

    private readonly Dictionary<FilmKey, List<SetRelation>> _related;

    private FilmSetIndex(IReadOnlyList<FilmGroup> groups, IReadOnlyList<string> warnings, string format, bool failed)
    {
        Groups = groups;
        Warnings = warnings;
        Format = format;
        Failed = failed;
        _related = [];

        foreach (var group in groups)
        {
            for (var i = 0; i < group.Slots.Count; i++)
            {
                for (var j = 0; j < group.Slots.Count; j++)
                {
                    if (i == j)
                    {
                        continue;
                    }

                    foreach (var from in group.Slots[i])
                    {
                        if (!_related.TryGetValue(from, out var list))
                        {
                            list = [];
                            _related[from] = list;
                        }

                        foreach (var to in group.Slots[j])
                        {
                            if (to != from)
                            {
                                list.Add(new SetRelation(to, group.Name));
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>Gets an index with no groups.</summary>
    public static FilmSetIndex Empty { get; } = new([], [], YamlFormat, false);

    /// <summary>Gets the parsed groups, in file order.</summary>
    public IReadOnlyList<FilmGroup> Groups { get; }

    /// <summary>Gets problems found while parsing, each prefixed with its line number where known.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Gets the detected format (<see cref="YamlFormat"/> or <see cref="LinesFormat"/>).</summary>
    public string Format { get; }

    /// <summary>Gets a value indicating whether the text couldn't be read at all (e.g. a YAML syntax error).</summary>
    public bool Failed { get; }

    /// <summary>Gets the number of distinct ids across all groups.</summary>
    public int IdCount => Groups.SelectMany(g => g.Slots).SelectMany(s => s).Distinct().Count();

    /// <summary>
    /// Parses group definitions in either supported format.
    /// </summary>
    /// <param name="text">The definitions text.</param>
    /// <returns>The index.</returns>
    public static FilmSetIndex Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Empty;
        }

        return LooksLikeLinesFormat(text) ? ParseLines(text) : ParseYaml(text);
    }

    /// <summary>
    /// Reads a single id: <c>tt…</c>, <c>imdb:tt…</c>, <c>tmdb:…</c> (movie) or <c>tvdb:…</c> (series).
    /// </summary>
    /// <param name="token">The token.</param>
    /// <param name="key">The parsed key.</param>
    /// <returns>Whether the token was understood.</returns>
    public static bool TryParseId(string token, out FilmKey key)
    {
        var m = ImdbRegex().Match(token);
        if (m.Success)
        {
            key = FilmKey.Imdb(m.Groups["id"].Value);
            return true;
        }

        m = TmdbRegex().Match(token);
        if (m.Success)
        {
            key = FilmKey.Tmdb(m.Groups["id"].Value);
            return true;
        }

        m = TvdbRegex().Match(token);
        if (m.Success)
        {
            key = FilmKey.Tvdb(m.Groups["id"].Value);
            return true;
        }

        key = default;
        return false;
    }

    /// <summary>
    /// Gets every film related to the source film across all groups, excluding the source itself,
    /// in file order and without duplicates.
    /// </summary>
    /// <param name="sourceKeys">All known ids of the source film (e.g. its IMDb and TMDb ids).</param>
    /// <returns>The related films.</returns>
    public IEnumerable<FilmKey> GetRelated(IReadOnlyCollection<FilmKey> sourceKeys)
    {
        // A film can be listed by IMDb id in one group and TMDb id in another; the server
        // de-duplicates resolved items, so we only need to avoid exact repeats here.
        var seen = new HashSet<FilmKey>(sourceKeys);
        foreach (var relation in GetRelations(sourceKeys))
        {
            if (seen.Add(relation.Key))
            {
                yield return relation.Key;
            }
        }
    }

    /// <summary>
    /// Gets every relation of the source title, with the group that makes it, in file order.
    /// A title related through two groups appears once per group.
    /// </summary>
    /// <param name="sourceKeys">All known ids of the source title.</param>
    /// <returns>The relations.</returns>
    public IEnumerable<SetRelation> GetRelations(IReadOnlyCollection<FilmKey> sourceKeys)
    {
        ArgumentNullException.ThrowIfNull(sourceKeys);
        var seen = new HashSet<SetRelation>();
        var lists = sourceKeys
            .Select(k => _related.TryGetValue(k, out var list) ? list : null)
            .OfType<List<SetRelation>>()
            .ToList();

        // Merge in file order: each list is already in file order, and the groups' order is
        // what the user wrote, so walk the groups rather than the source keys.
        foreach (var group in Groups)
        {
            foreach (var list in lists)
            {
                foreach (var relation in list)
                {
                    if (relation.Group == group.Name && !sourceKeys.Contains(relation.Key) && seen.Add(relation))
                    {
                        yield return relation;
                    }
                }
            }
        }
    }

    /// <summary>
    /// The titles the sets relate to a title, as "provider:id" strings in the sets' order, each
    /// with its set's name. TMDb ids in sets are movie ids, so for series they're left out on
    /// both sides.
    /// </summary>
    /// <param name="externalIds">The title's ids, such as "Imdb:tt1234567" or "Tmdb:12345".</param>
    /// <param name="series">Whether the title is a series.</param>
    /// <returns>The related ids with their set names, or null when there are none.</returns>
    public IReadOnlyList<(string ExternalId, string Group)>? MembersFor(IEnumerable<string> externalIds, bool series)
    {
        ArgumentNullException.ThrowIfNull(externalIds);
        if (Groups.Count == 0)
        {
            return null;
        }

        var keys = new List<FilmKey>();
        foreach (var externalId in externalIds)
        {
            if (TryParseId(externalId, out var key) && (!series || key.AppliesToSeries))
            {
                keys.Add(key);
            }
        }

        if (keys.Count == 0)
        {
            return null;
        }

        var members = GetRelations(keys)
            .Where(r => !series || r.Key.AppliesToSeries)
            .Select(r => (r.Key.ToString(), r.Group))
            .ToList();
        return members.Count > 0 ? members : null;
    }

    // The one-line format never has "key:" (a colon followed by space or end of line), and its
    // lines never start with YAML's "-", "[" or "{". Any YAML group mapping does have "key:".
    private static bool LooksLikeLinesFormat(string text)
    {
        var sawContent = false;
        foreach (var rawLine in text.Split('\n'))
        {
            var hash = rawLine.IndexOf('#', StringComparison.Ordinal);
            var body = (hash >= 0 ? rawLine[..hash] : rawLine).Trim();
            if (body.Length == 0)
            {
                continue;
            }

            sawContent = true;
            if (body[0] is '-' or '[' or '{' || YamlKeyRegex().IsMatch(body))
            {
                return false;
            }
        }

        return sawContent;
    }

    private static FilmSetIndex ParseYaml(string text)
    {
        var groups = new List<FilmGroup>();
        var warnings = new List<string>();

        var stream = new YamlStream();
        try
        {
            using var reader = new StringReader(text);
            stream.Load(reader);
        }
        catch (YamlException ex)
        {
            var message = ex.Message.StartsWith("Duplicate key", StringComparison.Ordinal)
                ? $"the group name {ex.Message["Duplicate key".Length..].Trim()} is used twice; names must be unique."
                : ex.Message;
            warnings.Add(ex.Start.Line > 0 ? $"Line {ex.Start.Line}: {message}" : message);
            return new FilmSetIndex(groups, warnings, YamlFormat, true);
        }
        catch (InvalidOperationException)
        {
            // YamlDotNet's own limit on nesting, which keeps such text from overflowing the stack.
            warnings.Add("The lists are nested too deeply.");
            return new FilmSetIndex(groups, warnings, YamlFormat, true);
        }

        if (stream.Documents.Count == 0)
        {
            return new FilmSetIndex(groups, warnings, YamlFormat, false);
        }

        if (stream.Documents.Count > 1)
        {
            warnings.Add("Only the first YAML document is used; everything after the first '---' separator is ignored.");
        }

        var root = stream.Documents[0].RootNode;
        if (root is YamlScalarNode { Value: null or "" })
        {
            return new FilmSetIndex(groups, warnings, YamlFormat, false);
        }

        if (root is not YamlMappingNode map)
        {
            warnings.Add($"Line {LineOf(root)}: expected group names, each followed by a list of ids, like \"My group: [tt0000001, tt0000002]\".");
            return new FilmSetIndex(groups, warnings, YamlFormat, true);
        }

        foreach (var entry in map.Children)
        {
            var line = LineOf(entry.Key);
            var name = entry.Key is YamlScalarNode { Value: { } keyText } && !string.IsNullOrWhiteSpace(keyText)
                ? keyText.Trim()
                : "line " + line;

            if (entry.Value is not YamlSequenceNode list)
            {
                warnings.Add($"Line {line} ({name}): expected a list of ids, like [tt0000001, tt0000002].");
                continue;
            }

            var slots = new List<IReadOnlyList<FilmKey>>();
            foreach (var item in list.Children)
            {
                var films = new List<FilmKey>();
                if (item is YamlSequenceNode nested)
                {
                    foreach (var child in nested.Children)
                    {
                        ReadIds(child, name, films, warnings);
                    }
                }
                else
                {
                    ReadIds(item, name, films, warnings);
                }

                if (films.Count > 0)
                {
                    slots.Add(films.Distinct().ToArray());
                }
            }

            if (slots.Count < 2)
            {
                warnings.Add($"Line {line} ({name}): needs at least two entries in its list to relate anything.");
                continue;
            }

            groups.Add(new FilmGroup(name, line, slots));
        }

        return new FilmSetIndex(groups, warnings, YamlFormat, false);
    }

    // Reads the id(s) in one list entry. Accepts a plain id, "a/b" (the one-line format's join,
    // handy when converting), and {tmdb: 12345} in case a parser splits an unquoted "tmdb: 12345".
    private static void ReadIds(YamlNode node, string groupName, List<FilmKey> films, List<string> warnings)
    {
        switch (node)
        {
            case YamlScalarNode { Value: { } value }:
                foreach (var rawToken in value.Split('/'))
                {
                    var token = rawToken.Trim();
                    if (token.Length == 0)
                    {
                        continue;
                    }

                    if (TryParseId(token, out var key))
                    {
                        films.Add(key);
                    }
                    else
                    {
                        warnings.Add($"Line {LineOf(node)} ({groupName}): couldn't read an IMDb (tt…), TMDb (tmdb:…) or TVDb (tvdb:…) id from \"{token}\"; skipped.");
                    }
                }

                return;

            case YamlMappingNode { Children.Count: 1 } pair
                when pair.Children.First() is { Key: YamlScalarNode { Value: { } k }, Value: YamlScalarNode { Value: { } v } }
                    && TryParseId(k.Trim() + ":" + v.Trim(), out var pairKey):
                films.Add(pairKey);
                return;

            case YamlSequenceNode:
                warnings.Add($"Line {LineOf(node)} ({groupName}): lists can only be nested one level deep; skipped.");
                return;

            default:
                warnings.Add($"Line {LineOf(node)} ({groupName}): expected an id here; skipped.");
                return;
        }
    }

    private static FilmSetIndex ParseLines(string text)
    {
        var groups = new List<FilmGroup>();
        var warnings = new List<string>();

        var lineNumber = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            lineNumber++;
            var body = rawLine;
            var name = string.Empty;
            var hash = rawLine.IndexOf('#', StringComparison.Ordinal);
            if (hash >= 0)
            {
                body = rawLine[..hash];
                name = rawLine[(hash + 1)..].Trim();
            }

            body = body.Trim();
            if (body.Length == 0)
            {
                continue;
            }

            if (name.Length == 0)
            {
                name = "line " + lineNumber;
            }

            var slots = new List<IReadOnlyList<FilmKey>>();
            foreach (var part in body.Split(','))
            {
                var films = new List<FilmKey>();
                foreach (var rawToken in part.Split('/'))
                {
                    var token = rawToken.Trim();
                    if (token.Length == 0)
                    {
                        continue;
                    }

                    if (TryParseId(token, out var key))
                    {
                        films.Add(key);
                    }
                    else
                    {
                        warnings.Add($"Line {lineNumber}: couldn't read an IMDb (tt…), TMDb (tmdb:…) or TVDb (tvdb:…) id from \"{token}\"; skipped.");
                    }
                }

                if (films.Count > 0)
                {
                    slots.Add(films.Distinct().ToArray());
                }
            }

            if (slots.Count < 2)
            {
                warnings.Add($"Line {lineNumber} ({name}): needs ids in at least two comma-separated places to relate anything.");
                continue;
            }

            groups.Add(new FilmGroup(name, lineNumber, slots));
        }

        return new FilmSetIndex(groups, warnings, LinesFormat, false);
    }

    private static int LineOf(YamlNode node) => (int)node.Start.Line;

    [GeneratedRegex(@"^(?:imdb:)?(?<id>tt\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImdbRegex();

    [GeneratedRegex(@"^tmdb:(?<id>\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TmdbRegex();

    [GeneratedRegex(@"^tvdb:(?<id>\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TvdbRegex();

    [GeneratedRegex(@":(\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex YamlKeyRegex();
}
