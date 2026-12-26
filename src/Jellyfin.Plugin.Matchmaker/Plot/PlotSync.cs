using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Matchmaker.Plot;

/// <summary>
/// One kind of text embedded in its own Meilisearch index: plot (the description) or
/// tags. Each index holds only titles that have that text, so a title is never embedded as an
/// empty string (which would make all such titles look alike).
/// </summary>
public sealed class EmbeddingChannel
{
    /// <summary>
    /// Descriptions only. Taglines are marketing lines ("In space no one can hear you scream")
    /// that say more about tone than story, so they're left out.
    /// </summary>
    public static readonly EmbeddingChannel Plot = new(
        "plot",
        "{{ doc.overview }}",
        d => !string.IsNullOrWhiteSpace(d.Overview),
        d => new JsonObject { ["id"] = d.Id, ["type"] = d.Type, ["overview"] = d.Overview },
        d => d.Overview?.Trim() ?? string.Empty);

    /// <summary>Tags (TMDb keywords and your own), as one comma-separated list.</summary>
    public static readonly EmbeddingChannel Tags = new(
        "tags",
        "{{ doc.tags }}",
        d => !string.IsNullOrWhiteSpace(d.TagsText),
        d => new JsonObject { ["id"] = d.Id, ["type"] = d.Type, ["tags"] = d.TagsText },
        d => d.TagsText?.Trim() ?? string.Empty);

    private readonly Func<PlotDocument, bool> _hasText;
    private readonly Func<PlotDocument, JsonObject> _toJson;
    private readonly Func<PlotDocument, string> _text;

    private EmbeddingChannel(string name, string template, Func<PlotDocument, bool> hasText, Func<PlotDocument, JsonObject> toJson, Func<PlotDocument, string> text)
    {
        Name = name;
        Template = template;
        _hasText = hasText;
        _toJson = toJson;
        _text = text;
    }

    /// <summary>Gets the channel name, also used as the embedder name.</summary>
    public string Name { get; }

    /// <summary>Gets the Liquid template Meilisearch renders before embedding.</summary>
    public string Template { get; }

    /// <summary>Whether a title has anything to embed in this channel.</summary>
    /// <param name="document">The title.</param>
    /// <returns>True if it does.</returns>
    public bool HasText(PlotDocument document) => _hasText(document);

    /// <summary>The document as sent to Meilisearch.</summary>
    /// <param name="document">The title.</param>
    /// <returns>The JSON.</returns>
    public JsonObject ToJson(PlotDocument document) => _toJson(document);

    /// <summary>The text this channel embeds, for change detection.</summary>
    /// <param name="document">The title.</param>
    /// <returns>The text.</returns>
    public string Text(PlotDocument document) => _text(document);
}

/// <summary>
/// What the plugin last sent to Meilisearch, so a sync only sends what changed and Meilisearch
/// only re-embeds those titles. Saved as JSON in the plugin's data folder.
/// </summary>
public sealed class PlotSyncState
{
    /// <summary>Gets or sets the server and index this state belongs to; a different one starts over.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>Gets or sets the content hash of every document sent, by id.</summary>
    public Dictionary<string, string> Documents { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets the type ("Movie", "Series") of every document sent, by id.</summary>
    public Dictionary<string, string> Types { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>The changes one sync sends.</summary>
/// <param name="Upsert">New or changed documents.</param>
/// <param name="Delete">Ids of titles removed, or whose text was cleared.</param>
public sealed record PlotSyncPlan(IReadOnlyList<PlotDocument> Upsert, IReadOnlyList<string> Delete);

/// <summary>Works out what to send. Pure, so it can be tested without a server.</summary>
public static class PlotSyncPlanner
{
    /// <summary>
    /// Compares the current titles of one type with what was last sent. Titles without a
    /// description (or tags, for the tags index) have nothing to embed, so they're left out (and removed if they
    /// were sent before).
    /// </summary>
    /// <param name="state">What was last sent.</param>
    /// <param name="type">The type being synced; documents of other types are left alone.</param>
    /// <param name="current">The current titles of that type.</param>
    /// <param name="channel">What's embedded; plot by default.</param>
    /// <returns>The plan.</returns>
    public static PlotSyncPlan Plan(PlotSyncState state, string type, IEnumerable<PlotDocument> current, EmbeddingChannel? channel = null)
    {
        channel ??= EmbeddingChannel.Plot;
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(current);

        var upsert = new List<PlotDocument>();
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var document in current)
        {
            if (!channel.HasText(document) || !present.Add(document.Id))
            {
                continue;
            }

            if (!state.Documents.TryGetValue(document.Id, out var hash) || hash != Hash(document, channel))
            {
                upsert.Add(document);
            }
        }

        var delete = state.Types
            .Where(t => t.Value == type && !present.Contains(t.Key))
            .Select(t => t.Key)
            .ToList();

        return new PlotSyncPlan(upsert, delete);
    }

    /// <summary>Records a plan as sent.</summary>
    /// <param name="state">The state to update.</param>
    /// <param name="plan">The plan that was sent.</param>
    /// <param name="channel">What's embedded; plot by default.</param>
    public static void Apply(PlotSyncState state, PlotSyncPlan plan, EmbeddingChannel? channel = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(plan);

        foreach (var document in plan.Upsert)
        {
            state.Documents[document.Id] = Hash(document, channel);
            state.Types[document.Id] = document.Type;
        }

        foreach (var id in plan.Delete)
        {
            state.Documents.Remove(id);
            state.Types.Remove(id);
        }
    }

    /// <summary>A short fingerprint of what gets embedded.</summary>
    /// <param name="document">The document.</param>
    /// <param name="channel">What's embedded; plot by default.</param>
    /// <returns>The hash.</returns>
    public static string Hash(PlotDocument document, EmbeddingChannel? channel = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var text = document.Type + "\u001f" + (channel ?? EmbeddingChannel.Plot).Text(document);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 12);
    }
}

/// <summary>The sync sequence, independent of Jellyfin so it can be tested against a fake server.</summary>
public static class PlotSyncRunner
{
    /// <summary>
    /// Creates the index and embedder if needed, then sends only new, changed and removed titles
    /// of one type, and records them in <paramref name="state"/>.
    /// </summary>
    /// <param name="client">The Meilisearch client.</param>
    /// <param name="state">What was last sent; updated in place (or replaced, for a new index).</param>
    /// <param name="target">The server and index, to detect a different one.</param>
    /// <param name="model">The Hugging Face model.</param>
    /// <param name="type">"Movie" or "Series".</param>
    /// <param name="documents">The current titles of that type.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="channel">What's embedded; plot by default.</param>
    /// <returns>The plan sent, whether the settings changed, and the state to save.</returns>
    public static async Task<(PlotSyncPlan Plan, bool SettingsChanged, PlotSyncState State)> RunAsync(
        MeiliClient client,
        PlotSyncState state,
        string target,
        string model,
        string type,
        IEnumerable<PlotDocument> documents,
        CancellationToken cancellationToken,
        EmbeddingChannel? channel = null)
    {
        channel ??= EmbeddingChannel.Plot;
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(state);

        if (state.Target != target)
        {
            state = new PlotSyncState { Target = target };
        }

        if (await client.EnsureIndexAsync(cancellationToken).ConfigureAwait(false))
        {
            // A new (or deleted and recreated) index has none of the documents.
            state = new PlotSyncState { Target = target };
        }

        var settingsChanged = await client.EnsureSettingsAsync(model, cancellationToken, channel).ConfigureAwait(false);
        var plan = PlotSyncPlanner.Plan(state, type, documents, channel);
        await client.UpsertAsync(plan.Upsert, cancellationToken, channel).ConfigureAwait(false);
        await client.DeleteAsync(plan.Delete, cancellationToken).ConfigureAwait(false);
        PlotSyncPlanner.Apply(state, plan, channel);
        return (plan, settingsChanged, state);
    }
}

/// <summary>Turns Meilisearch's similarity scores into plot shares.</summary>
public static class PlotScores
{
    /// <summary>How many neighbours to ask for.</summary>
    public const int Neighbours = 100;

    /// <summary>
    /// Meilisearch's similarity scores bunch together (almost any two film descriptions look
    /// fairly alike), so they're rescaled against the neighbourhood: the median of the nearest
    /// <see cref="Neighbours"/> becomes 0 and a perfect match 1. Only the closer half of the
    /// neighbours earns anything, and the closest earn the most. The scale adapts to the
    /// model and the library, so there's nothing to tune.
    /// </summary>
    /// <param name="hits">The neighbours.</param>
    /// <returns>Each neighbour's share, 0 to 1, for those above the median.</returns>
    public static Dictionary<string, double> Rescale(IReadOnlyList<SimilarHit> hits)
    {
        ArgumentNullException.ThrowIfNull(hits);

        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (hits.Count == 0)
        {
            return result;
        }

        var sorted = hits.Select(h => h.Score).Order().ToList();
        var floor = sorted[(sorted.Count - 1) / 2];
        if (floor >= 1)
        {
            return result;
        }

        foreach (var hit in hits)
        {
            var share = (hit.Score - floor) / (1 - floor);
            if (share > 0)
            {
                result[hit.Id] = Math.Min(1, share);
            }
        }

        return result;
    }
}

/// <summary>
/// The "Tag importance" list, and the text the tags channel embeds. A tag at importance 0 is
/// ignored: it counts for nothing in exact tag matching, and it's left out of the tags embedding.
/// </summary>
public static class TagText
{
    /// <summary>The most a tag's importance can be: ten times its usual weight.</summary>
    public const double MaxImportance = 10;

    /// <summary>
    /// The default list: TMDb keywords that describe how a film was made or released rather than
    /// what it's about. Shared, they'd link unrelated films (every film in a big franchise has a stinger).
    /// "based on *" covers source material (novels, comics, games and so on); a true story or a real
    /// person says something about the film itself, so those two stay at their usual weight.
    /// Written as the settings page writes it, so the default never shows as an unsaved change.
    /// </summary>
    public const string DefaultIgnored =
        "*stinger, *credits scene, * director, independent film, short film, "
        + "based on *, based on true story = 1, based on real person = 1, "
        + "sequel, prequel, remake, reboot, spin off, 3d, imax";

    /// <summary>
    /// TMDb's mood keywords, such as "hopeful" or "ominous". They describe a film's tone rather
    /// than what it's about, so a shared mood says less than a shared subject. They count
    /// the "Mood keywords" setting unless the "Tag importance" list names them (or a pattern
    /// there covers them). They aren't part of the list itself, so they don't fill the table.
    /// </summary>
    public static readonly IReadOnlySet<string> Moods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "absurd", "admiring", "adoring", "affectation", "aggressive", "ambiguous", "ambivalent", "amused", "angry", "antagonistic",
        "anxious", "apathetic", "apologetic", "appreciative", "approving", "arrogant", "assertive", "audacious", "authoritarian", "awestruck",
        "baffled", "bewildered", "biting", "bitter", "blunt", "bold", "brisk", "burlesque", "callous", "calm",
        "candid", "casual", "cautionary", "celebratory", "cheerful", "cliché", "clinical", "comforting", "commanding", "compassionate",
        "complex", "complicated", "conceited", "condescending", "critical", "cruel", "curious", "cynical", "defiant", "demeaning",
        "depressed", "depressing", "derisive", "derogatory", "desperate", "detached", "didactic", "dignified", "direct", "disapproving",
        "disdainful", "disgusted", "disheartening", "disrespectful", "distressing", "disturbed", "domineering", "doubtful", "dramatic", "dreary",
        "dubious", "earnest", "egotistical", "embarrassed", "empathetic", "enchant", "enraged", "enthusiastic", "euphoric", "excited",
        "exhilarated", "exuberant", "factual", "familiar", "farcical", "forceful", "foreboding", "frantic", "frightened", "frustrated",
        "furious", "gentle", "ghoulish", "gloomy", "grand", "grave", "grim", "hard", "harsh", "hilarious",
        "hopeful", "hopeless", "horrified", "hostile", "hum", "impartial", "incredulous", "indifferent", "inflammatory", "informative",
        "insecure", "inspirational", "instructive", "intense", "intimate", "introspective", "ironic", "irreverent", "joyful", "joyous",
        "lighthearted", "loving", "lyrical", "macabre", "malicious", "matter of fact", "mean spirited", "meditative", "melancholy", "melodramatic",
        "mischievous", "mocking", "modest", "mourning", "mysterious", "negative", "nervous", "nostalgic", "objective", "ominous",
        "optimistic", "paranoid", "pathetic", "pessimistic", "philosophical", "playful", "powerful", "pretentious", "provocative", "psychotic",
        "questioning", "reflective", "relaxed", "reminiscent", "ridiculous", "romantic", "sarcastic", "sardonic", "satirical", "scathing",
        "sceptical", "sentimental", "serene", "serious", "shocking", "sincere", "sinister", "skeptical", "somber", "speculative",
        "stern", "straightforward", "subjective", "submissive", "suspenseful", "suspicious", "sympathetic", "taunting", "tense", "thoughtful",
        "tragic", "unassuming", "understated", "urgent", "vexed", "vibrant", "vindictive", "whimsical", "wistful", "witty",
        "wonder", "wry", "zealous",
    };

    /// <summary>The default importance of a mood keyword that the "Tag importance" list doesn't name.</summary>
    public const double DefaultMoodImportance = 0.5;


    /// <summary>
    /// The ignored tags from the settings: those at importance 0 on the "Tag importance" list,
    /// plus anything still in the older "Tags to leave out" setting.
    /// </summary>
    /// <param name="config">The settings.</param>
    /// <returns>The tags, case-insensitive.</returns>
    public static IReadOnlySet<string> Ignored(PluginConfiguration? config)
        => Importance(config).Where(t => t.Value == 0).Select(t => t.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The "Tag importance" list from the settings, ready to look tags up in, patterns included.
    /// </summary>
    /// <param name="config">The settings.</param>
    /// <returns>The list.</returns>
    public static TagImportance Lookup(PluginConfiguration? config)
        => new(Importance(config), Moods.ToDictionary(m => m, _ => MoodImportanceOf(config), StringComparer.OrdinalIgnoreCase));

    /// <summary>The "Mood keywords" setting, kept between 0 and <see cref="MaxImportance"/>.</summary>
    /// <param name="config">The settings.</param>
    /// <returns>The importance of a mood keyword the list doesn't name.</returns>
    public static double MoodImportanceOf(PluginConfiguration? config)
    {
        var value = config?.MoodImportance ?? DefaultMoodImportance;
        return double.IsFinite(value) ? Math.Clamp(value, 0, MaxImportance) : DefaultMoodImportance;
    }

    /// <summary>
    /// Each listed tag's importance from the settings: the "Tag importance" list, plus anything
    /// still in the older "Tags to leave out" setting at importance 0.
    /// </summary>
    /// <param name="config">The settings.</param>
    /// <returns>Importance by tag, case-insensitive. Unlisted tags have importance 1.</returns>
    public static IReadOnlyDictionary<string, double> Importance(PluginConfiguration? config)
    {
        var importance = new Dictionary<string, double>(ParseImportance(config?.IgnoredTags ?? DefaultIgnored), StringComparer.OrdinalIgnoreCase);
        foreach (var tag in Parse(config?.ExcludedEmbeddingTags))
        {
            importance[tag] = 0;
        }

        return importance;
    }

    /// <summary>
    /// Parses the "Tag importance" list. Entries are separated by commas or new lines. An entry is
    /// a tag, optionally followed by "=" and a number: "heist = 2" doubles a tag's weight,
    /// "sequel = 0.5" halves it, and a tag with no number is ignored (importance 0). A tag with a
    /// comma or an "=" in it goes in double quotes. An entry whose number doesn't parse is skipped.
    /// </summary>
    /// <param name="setting">The setting.</param>
    /// <returns>Importance by tag, case-insensitive, from 0 to <see cref="MaxImportance"/>.</returns>
    public static IReadOnlyDictionary<string, double> ParseImportance(string? setting)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tag, number) in Entries(setting))
        {
            if (number is null)
            {
                result[tag] = 0;
            }
            else if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
            {
                result[tag] = Math.Clamp(value, 0, MaxImportance);
            }
        }

        return result;
    }

    /// <summary>
    /// Joins a title's tags into one comma-separated list, leaving out ignored tags, duplicates
    /// and blanks. Order is kept, since TMDb lists the most relevant keywords first.
    /// </summary>
    /// <param name="tags">The title's tags.</param>
    /// <param name="ignored">Tags to leave out (case-insensitive).</param>
    /// <returns>The text, or null when nothing is left.</returns>
    public static string? Build(IEnumerable<string>? tags, IReadOnlySet<string>? ignored = null)
        => Build(tags, tag => ignored?.Contains(tag) == true);

    /// <summary>
    /// Joins a title's tags into one comma-separated list, leaving out tags at importance 0
    /// (patterns included), duplicates and blanks.
    /// </summary>
    /// <param name="tags">The title's tags.</param>
    /// <param name="importance">The "Tag importance" list.</param>
    /// <returns>The text, or null when nothing is left.</returns>
    public static string? Build(IEnumerable<string>? tags, TagImportance importance)
    {
        ArgumentNullException.ThrowIfNull(importance);
        return Build(tags, tag => importance.For(tag) == 0);
    }

    private static string? Build(IEnumerable<string>? tags, Func<string, bool> leaveOut)
    {
        if (tags is null)
        {
            return null;
        }

        var kept = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags)
        {
            var tag = raw?.Trim();
            if (string.IsNullOrEmpty(tag) || leaveOut(tag) || !seen.Add(tag))
            {
                continue;
            }

            kept.Add(tag);
        }

        return kept.Count == 0 ? null : string.Join(", ", kept);
    }

    /// <summary>
    /// Parses a tag list: separated by commas or new lines. A tag with a comma in it, such as
    /// "based on song, poem or rhyme", goes in double quotes.
    /// </summary>
    /// <param name="setting">The setting.</param>
    /// <returns>The tags, case-insensitive.</returns>
    public static IReadOnlySet<string> Parse(string? setting)
        => Entries(setting).Select(e => e.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Splits a list into tags, each with the text after an unquoted "=" if it has one.
    private static List<(string Tag, string? Number)> Entries(string? setting)
    {
        var entries = new List<(string Tag, string? Number)>();
        var tag = new StringBuilder();
        StringBuilder? number = null;
        var quoted = false;

        void Flush()
        {
            var name = tag.ToString().Trim();
            if (name.Length > 0)
            {
                entries.Add((name, number?.ToString().Trim()));
            }

            tag.Clear();
            number = null;
        }

        foreach (var c in setting ?? string.Empty)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (c is '\n' or '\r' || (c == ',' && !quoted))
            {
                // A line break also ends a stray open quote, so one typo can't swallow the rest.
                quoted = false;
                Flush();
            }
            else if (c == '=' && !quoted && number is null)
            {
                number = new StringBuilder();
            }
            else
            {
                (number ?? tag).Append(c);
            }
        }

        Flush();
        return entries;
    }
}
