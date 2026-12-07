using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Sets;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Matchmaker;

/// <summary>
/// Matchmaker plugin entry point.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    private readonly ILogger<Plugin> _logger;
    private readonly object _setsLock = new();
    private volatile FilmSetIndex _sets = FilmSetIndex.Empty;
    private string? _setsText;

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Application paths.</param>
    /// <param name="xmlSerializer">XML serializer.</param>
    /// <param name="logger">Logger.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin> logger)
        : base(applicationPaths, xmlSerializer)
    {
        _logger = logger;
        Instance = this;
        LoadSets(Configuration.Sets);
    }

    /// <summary>
    /// Raised after a save that changes what the Meilisearch indexes hold or how they're
    /// embedded (a model, an index name, the connection, the ignored tags), so they can sync.
    /// </summary>
    public static event EventHandler? SyncSettingsChanged;

    /// <summary>Gets the running plugin instance.</summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Matchmaker";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("e6ed036d-11ad-4361-9d81-a65fe447c10a");

    /// <inheritdoc />
    public override string Description
        => "Finds similar movies and series by comparing their cast, crew, characters, plot, tags and more. Titles that you group into sets appear first.";

    /// <summary>Gets the saved sets currently in effect.</summary>
    public FilmSetIndex Sets => _sets;

    /// <inheritdoc />
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        var syncKeyBefore = Plot.PlotService.SyncSettingsKey(Configuration);
        base.UpdateConfiguration(configuration);
        var c = Configuration;
        if (Plot.PlotService.SyncSettingsKey(c) != syncKeyBefore)
        {
            _logger.LogInformation("Matchmaker: Meilisearch settings changed; syncing in the background");
            SyncSettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        LoadSets(c.Sets);
        _logger.LogInformation(
            "Matchmaker: settings saved (movies {Movies}, series {Series}, sets {UseSets}, tags {TagWeight}, genres {GenreWeight}, watched penalty {Watched}% in More Like This and {SuggestionsWatched}% in Suggestions)",
            c.EnableMovies,
            c.EnableSeries,
            c.UseSets,
            c.UseTags ? c.TagWeight : 0,
            c.UseGenres ? c.GenreWeight : 0,
            c.WatchedPenaltyPercent,
            c.SuggestionsWatchedPenaltyPercent);
    }

    /// <summary>
    /// Gets the sets for some definitions text: the saved sets when it's the saved text (the
    /// usual case), otherwise a fresh parse (the preview's unsaved text). Text that can't be read
    /// at all falls back to the saved sets, as saving would.
    /// </summary>
    /// <param name="text">The definitions text.</param>
    /// <returns>The sets.</returns>
    public FilmSetIndex SetsFor(string? text)
    {
        if (string.Equals(text, _setsText, StringComparison.Ordinal))
        {
            return _sets;
        }

        var parsed = FilmSetIndex.Parse(text);
        return parsed.Failed ? _sets : parsed;
    }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", GetType().Namespace)
            }
        ];
    }

    private void LoadSets(string? text)
    {
        lock (_setsLock)
        {
            var index = FilmSetIndex.Parse(text);
            foreach (var warning in index.Warnings)
            {
                if (index.Failed)
                {
                    _logger.LogError("Matchmaker sets: {Warning}", warning);
                }
                else
                {
                    _logger.LogWarning("Matchmaker sets: {Warning}", warning);
                }
            }

            // A syntax error shouldn't wipe out working sets; keep the last good ones until it's fixed.
            if (index.Failed && _sets.Groups.Count > 0)
            {
                _logger.LogError("Matchmaker: couldn't read the sets; keeping the previous {GroupCount} group(s) until they're fixed", _sets.Groups.Count);
                return;
            }

            _sets = index;
            _setsText = text;
            _logger.LogInformation("Matchmaker: loaded {GroupCount} set(s)", index.Groups.Count);
        }
    }
}
