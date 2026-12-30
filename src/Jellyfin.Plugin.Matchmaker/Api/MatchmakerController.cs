using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mime;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Plot;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Jellyfin.Plugin.Matchmaker.Sets;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Jellyfin.Plugin.Matchmaker.Api;

/// <summary>
/// Lets the settings page preview scores with unsaved weights.
/// </summary>
[ApiController]
[Route("Matchmaker")]
[Authorize(Policy = Policies.RequiresElevation)]
public partial class MatchmakerController : ControllerBase
{
    private const int SimilarPlotPairs = 25;

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly SimilarityService _similarity;
    private readonly PlotService _plot;
    private readonly LibraryFeatureIndex _index;
    private readonly ISimilarItemsManager _similarItemsManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MatchmakerController"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="similarity">The scoring service.</param>
    /// <param name="plot">The Meilisearch plot service.</param>
    /// <param name="index">The feature index.</param>
    /// <param name="similarItemsManager">Jellyfin's similar-items manager, for the "without this plugin" list.</param>
    public MatchmakerController(
        ILibraryManager libraryManager,
        IUserManager userManager,
        SimilarityService similarity,
        PlotService plot,
        LibraryFeatureIndex index,
        ISimilarItemsManager similarItemsManager)
    {
        _similarItemsManager = similarItemsManager;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _similarity = similarity;
        _plot = plot;
        _index = index;
    }

    /// <summary>Reports the Meilisearch connection and the plot index's progress.</summary>
    /// <param name="request">Optional unsaved settings to check with.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The status.</returns>
    [HttpPost("Plot/Status")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<PlotStatus>> PlotStatus([FromBody] PlotRequest request, CancellationToken cancellationToken)
    {
        var config = request?.Configuration ?? Plugin.Instance?.Configuration ?? new PluginConfiguration();
        return await _plot.StatusAsync(config, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends every movie and series to the plot index now (only what changed is sent).</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was sent, or the problem.</returns>
    [HttpPost("Plot/Sync")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<PlotSyncResult>> PlotSync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.UsePlot && !config.UseSimilarTags)
        {
            return new PlotSyncResult { Message = "Similar plot and Similar tags are both switched off. Tick one and save first." };
        }

        try
        {
            var summary = await _index.SyncPlotAsync(config, cancellationToken).ConfigureAwait(false);
            return new PlotSyncResult { Ok = true, Message = "Sent to Meilisearch (" + summary + "). It embeds them in the background." };
        }
        catch (Exception e) when (e is InvalidOperationException or MeiliException or System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            return new PlotSyncResult { Message = "Sync failed: " + e.Message };
        }
    }

    /// <summary>
    /// Finds curiosities in the library: for now, the films with the most similar descriptions.
    /// Streams one JSON <see cref="CuriositiesResult"/> per line, each replacing the one before,
    /// so the settings page can show the best results so far.
    /// </summary>
    /// <param name="request">Optional unsaved settings to connect with.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    [HttpPost("Curiosities")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task ShowCuriosities([FromBody] PlotRequest request, CancellationToken cancellationToken)
    {
        var json = HttpContext.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        Response.ContentType = "application/x-ndjson";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no"; // nginx would otherwise hold the lines back
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        async Task Send(CuriositiesResult result)
        {
            await Response.WriteAsync(JsonSerializer.Serialize(result, json) + "\n", cancellationToken).ConfigureAwait(false);
            await Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        var config = request?.Configuration ?? Plugin.Instance?.Configuration ?? new PluginConfiguration();
        try
        {
            var films = await _index.GetAsync(BaseItemKind.Movie, cancellationToken).ConfigureAwait(false);
            var (only, leftOut) = FilmsInTickedLibraries();
            await foreach (var progress in _plot.SimilarPlotsAsync(films, only, id => _libraryManager.GetItemById(id)?.Overview, SimilarPlotPairs, config, cancellationToken).ConfigureAwait(false))
            {
                await Send(new CuriositiesResult
                {
                    Checked = progress.Checked,
                    Total = progress.Total,
                    LeftOutLibraries = leftOut,
                    SimilarPlots = [.. progress.Pairs.Select(p => new CuriousPair { First = ToCuriousFilm(p.First), Second = ToCuriousFilm(p.Second), Score = p.Score })]
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The page was closed.
        }
        catch (MeiliException e) when (e.Code == "index_not_found")
        {
            await Send(new CuriositiesResult { Problem = "The plot index doesn't exist yet. Tick Similar plot on the Scoring tab, save, and then press Sync now." }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException or MeiliException or System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            await Send(new CuriositiesResult { Problem = e.Message }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The films in libraries where Matchmaker is ticked, and the names of the other film
    /// libraries. The films are null when no library is left out.
    /// </summary>
    private (IReadOnlySet<Guid>? Films, IReadOnlyList<string> LeftOut) FilmsInTickedLibraries()
    {
        var byTick = _libraryManager.GetUserRootFolder().Children
            .OfType<CollectionFolder>()
            .Where(f => f.CollectionType is null or CollectionType.movies)
            .ToLookup(f => IsTicked(f.GetLibraryOptions().GetTypeOptions(nameof(Movie))));
        if (!byTick[false].Any())
        {
            return (null, []);
        }

        // An empty list of ancestors would mean no filter at all.
        var ancestors = byTick[true].Select(f => f.Id).ToArray();
        IReadOnlySet<Guid> films = ancestors.Length == 0
            ? new HashSet<Guid>()
            : _libraryManager.GetItemIds(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie], AncestorIds = ancestors, IsVirtualItem = false }).ToHashSet();
        return (films, [.. byTick[false].Select(f => f.Name).Order(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>
    /// Whether a library's settings show Matchmaker as ticked. A library without saved options
    /// shows Jellyfin's defaults, which tick it. Jellyfin runs Matchmaker either way.
    /// </summary>
    /// <param name="options">The library's saved options for a type, if any.</param>
    /// <returns>True if ticked.</returns>
    internal static bool IsTicked(TypeOptions? options)
        => options?.SimilarItemProviders is not { } ticked
            || ticked.Contains(MatchmakerProvider<Movie>.ProviderName, StringComparer.OrdinalIgnoreCase);

    private CuriousFilm ToCuriousFilm(ItemFeatures film)
        => new() { Id = film.Id, Name = film.Name, Year = film.Year, Overview = _libraryManager.GetItemById(film.Id)?.Overview?.Trim() };

    /// <summary>
    /// Parses set definitions without saving them, so the settings page can show problems as you type.
    /// </summary>
    /// <param name="request">The text to check.</param>
    /// <returns>What the plugin would load from it.</returns>
    [HttpPost("Sets/Validate")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<SetsValidationResult> ValidateSets([FromBody] SetsValidationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var index = FilmSetIndex.Parse(request.Text);
        return new SetsValidationResult
        {
            Format = index.Format,
            Failed = index.Failed,
            Groups = index.Groups.Count,
            Ids = index.IdCount,
            Warnings = index.Warnings
        };
    }

    /// <summary>
    /// Scores the library against one title with the given settings, without saving them.
    /// </summary>
    /// <param name="request">The title and settings.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The top matches with the reasons for each score.</returns>
    [HttpPost("Preview")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<PreviewResult>> Preview([FromBody] PreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var timings = new PreviewTimings();
        var item = await FindItemAsync(request.Title, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return new PreviewResult { Message = "No movie or series matches that title, link or id." };
        }

        var kind = item is Series ? BaseItemKind.Series : BaseItemKind.Movie;
        var user = request.UserId is { } userId && userId != Guid.Empty ? _userManager.GetUserById(userId) : null;
        var savedConfig = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var config = request.Configuration ?? savedConfig;
        var limit = Math.Clamp(request.Limit ?? 15, 1, 100);

        // With unsaved changes, the preview also scores with the saved settings to show what moved.
        var saved = request.Configuration is not null && PreviewDiff.Differs(config, savedConfig) ? savedConfig : null;

        if (!string.IsNullOrWhiteSpace(request.CompareWith))
        {
            return await Compare(item, kind, request.CompareWith, user, config, saved, cancellationToken).ConfigureAwait(false);
        }

        timings.Mark("find");

        // What More Like This would show if this plugin weren't installed: Jellyfin's own
        // manager, with your library's providers and order, while this plugin stands aside. It
        // needs nothing from the scoring, so it runs at the same time.
        var jellyfinList = Task.Run(
            () => timings.TimeAsync("jellyfin", () => ProviderSuppression.WithoutThisPluginAsync(() => _similarItemsManager.GetSimilarItemsAsync(
                item,
                [],
                user,
                new DtoOptions(false) { EnableImages = false },
                limit,
                _libraryManager.GetLibraryOptions(item),
                cancellationToken))),
            cancellationToken);

        // Every pass below scores the same title for the same user, so they share their lookups.
        var lookups = new SimilarityLookups(timings);

        // Finding the best titles means scoring every related one, so keep them all: the titles
        // that Jellyfin lists and Matchmaker leaves out then have their ranks already. Breakdowns
        // are slow to write, so only the titles on the page get one, in a second pass.
        var current = _similarity.ScoreAsync(item, kind, user, [], int.MaxValue, config, false, cancellationToken, lookups: lookups);

        // Both sides of the comparison cover a wider window than the list, so a title just
        // outside the list reports its rank instead of looking new.
        var window = Math.Max(limit, PreviewDiff.Window);
        var before = saved is null
            ? null
            : _similarity.ScoreAsync(item, kind, user, [], window, saved, false, cancellationToken, lookups: lookups);
        var all = await current.ConfigureAwait(false);
        var diff = before is null ? null : PreviewDiff.Compare(all.Take(window).ToList(), await before.ConfigureAwait(false), limit);
        var scored = await ExplainAsync(item, kind, user, config, all.Take(limit), lookups, cancellationToken).ConfigureAwait(false);
        var found = LoadForPreview(scored.Select(s => s.Id).Concat(diff?.DroppedOut.Select(d => d.Item.Id) ?? []));

        timings.Mark("score");

        var enabled = kind == BaseItemKind.Series ? config.EnableSeries : config.EnableMovies;
        var jellyfinTitles = new HashSet<Guid>();
        IReadOnlyList<PreviewItem> leftOut = [];
        string? jellyfinError = null;
        var index = await _index.GetAsync(kind, cancellationToken).ConfigureAwait(false);
        Guid TitleOf(Guid id) => index.TitleId(id, config.MergeDuplicates);
        try
        {
            var builtIn = await jellyfinList.ConfigureAwait(false);
            timings.Mark("wait");
            leftOut = await ScoreLeftOutAsync(item, kind, user, config, builtIn, all, scored, TitleOf, lookups, cancellationToken).ConfigureAwait(false);
            jellyfinTitles.UnionWith(builtIn.Select(i => TitleOf(i.Id)));
            timings.Mark("leftout");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The comparison is a bonus: never let it break the preview.
            jellyfinError = e.Message;
        }

        // Browsers show these in the Timing tab of their network tools.
        Response.Headers["Server-Timing"] = timings.ToString();

        return new PreviewResult
        {
            Title = item.Name,
            Year = item.ProductionYear,
            SetId = SetId(item),
            Type = kind.ToString(),
            Message = enabled ? null : $"Scoring is switched off for {kind} in these settings, so More Like This uses the next provider instead.",
            Results = scored.Select((s, i) =>
            {
                var preview = ToPreviewItem(s, item, found.GetValueOrDefault(s.Id), config);
                preview.InJellyfinList = jellyfinTitles.Contains(TitleOf(s.Id));
                if (diff?.Shown[i] is { } was)
                {
                    preview.SavedRank = was.Rank;
                    preview.SavedScore = Math.Round(was.Score, 1);
                }

                return preview;
            }).ToList(),
            HasJellyfinList = jellyfinTitles.Count > 0,
            LeftOut = leftOut,
            JellyfinError = jellyfinError,
            ComparedWithSaved = diff is not null,
            DroppedOut = diff?.DroppedOut.Select(d => new PreviewDropped
            {
                Name = d.Item.Name,
                Year = found.GetValueOrDefault(d.Item.Id)?.ProductionYear,
                SavedRank = d.SavedRank,
                SavedScore = Math.Round(d.SavedScore, 1),
                Rank = d.Rank,
                Score = d.Score is { } score ? Math.Round(score, 1) : null
            }).ToList() ?? []
        };
    }

    /// <summary>Adds the breakdowns to some of a full ranking's titles, keeping their order.</summary>
    private async Task<List<ScoredItem>> ExplainAsync(
        BaseItem item,
        BaseItemKind kind,
        Jellyfin.Database.Implementations.Entities.User? user,
        PluginConfiguration config,
        IEnumerable<ScoredItem> ranked,
        SimilarityLookups lookups,
        CancellationToken cancellationToken)
    {
        var titles = ranked.ToList();
        if (titles.Count == 0)
        {
            return titles;
        }

        // Ranking everything again, rather than just these titles, keeps the notes about the TMDb
        // collection limit. An index rebuilt since the ranking can lack a title; it then has no breakdown.
        var ids = titles.Select(s => s.Id).ToHashSet();
        var explained = (await _similarity.ScoreAsync(item, kind, user, [], int.MaxValue, config, true, cancellationToken, lookups: lookups, explainOnly: ids).ConfigureAwait(false))
            .Where(s => ids.Contains(s.Id))
            .ToDictionary(s => s.Id);
        return titles.ConvertAll(s => explained.GetValueOrDefault(s.Id) ?? s);
    }

    /// <summary>
    /// Loads the titles a preview lists: their years, and the plot and tags
    /// behind a strong Meilisearch match.
    /// </summary>
    private Dictionary<Guid, BaseItem> LoadForPreview(IEnumerable<Guid> ids)
    {
        // An empty ItemIds list means "no filter", so only look titles up when there's something to look up.
        var lookupIds = ids.Distinct().ToArray();
        return lookupIds.Length == 0
            ? []
            : _libraryManager.GetItemList(new InternalItemsQuery
                {
                    ItemIds = lookupIds,
                    DtoOptions = new DtoOptions(false) { EnableImages = false, Fields = [ItemFields.Overview, ItemFields.Tags] }
                })
                .ToDictionary(i => i.Id);
    }

    /// <summary>Scores the titles that Jellyfin's own list has and Matchmaker's doesn't, in Jellyfin's order.</summary>
    private async Task<IReadOnlyList<PreviewItem>> ScoreLeftOutAsync(
        BaseItem item,
        BaseItemKind kind,
        Jellyfin.Database.Implementations.Entities.User? user,
        PluginConfiguration config,
        IReadOnlyList<BaseItem> jellyfin,
        IReadOnlyList<ScoredItem> all,
        List<ScoredItem> shown,
        Func<Guid, Guid> titleOf,
        SimilarityLookups lookups,
        CancellationToken cancellationToken)
    {
        var missing = PreviewDiff.LeftOut(jellyfin.Select(i => i.Id).ToList(), shown.Select(s => s.Id), titleOf);
        if (missing.Count == 0)
        {
            return [];
        }

        // Only the others need another pass: a limit or the minimum score removed them, or they share nothing.
        var ranked = all.Select((s, i) => (Score: s, Rank: i + 1)).ToDictionary(r => titleOf(r.Score.Id));
        var self = titleOf(item.Id);
        var unranked = missing.Select(m => m.Id).Where(id => titleOf(id) != self && !ranked.ContainsKey(titleOf(id))).ToHashSet();
        var removed = unranked.Count == 0
            ? []
            : (await _similarity.ScoreAsync(item, kind, user, [], unranked.Count, config, true, cancellationToken, unranked, lookups).ConfigureAwait(false))
                .ToDictionary(s => s.Id);
        var explained = (await ExplainAsync(
                item,
                kind,
                user,
                config,
                missing.Select(m => titleOf(m.Id)).Where(ranked.ContainsKey).Select(title => ranked[title].Score),
                lookups,
                cancellationToken).ConfigureAwait(false))
            .ToDictionary(s => s.Id);
        var found = LoadForPreview(missing.Select(m => m.Id));
        var listed = jellyfin.DistinctBy(i => i.Id).ToDictionary(i => i.Id);

        return missing.Select(m =>
        {
            var candidate = found.GetValueOrDefault(m.Id) ?? listed[m.Id];
            var title = titleOf(m.Id);
            var isRanked = ranked.TryGetValue(title, out var place);
            var score = isRanked ? explained[place.Score.Id] : removed.GetValueOrDefault(m.Id);

            // The ranked copy of a title can have another name than the copy Jellyfin lists.
            var preview = ToPreviewItem(score is null ? new ScoredItem(m.Id, candidate.Name, 0, false, null) : score with { Name = candidate.Name }, item, candidate, config);
            preview.JellyfinRank = m.JellyfinRank;
            preview.InJellyfinList = true;
            if (isRanked)
            {
                preview.Rank = place.Rank;
            }
            else if (title == self)
            {
                preview.LeftOutBecause = "a copy of the title you're viewing";
            }
            else if (score is null)
            {
                preview.LeftOutBecause = "nothing in common that Matchmaker scores";
            }
            else if (score.Sets is null && score.Score < config.MinimumScore)
            {
                preview.LeftOutBecause = "below the minimum score";
            }
            else if (config.UseCollectionLimit || config.UseOtherCollectionLimit)
            {
                // Matchmaker ranks every other title that scores, so only a limit can remove this one.
                preview.LeftOutBecause = "removed by a TMDb collection limit";
            }

            return preview;
        }).ToList();
    }

    /// <summary>Scores one title against another, with the full breakdown.</summary>
    private async Task<PreviewResult> Compare(
        BaseItem item,
        BaseItemKind kind,
        string compareWith,
        Jellyfin.Database.Implementations.Entities.User? user,
        PluginConfiguration config,
        PluginConfiguration? saved,
        CancellationToken cancellationToken)
    {
        var result = new PreviewResult { Title = item.Name, Year = item.ProductionYear, SetId = SetId(item), Type = kind.ToString() };
        var other = await FindItemAsync(compareWith, cancellationToken).ConfigureAwait(false);
        if (other is null)
        {
            result.Message = "No movie or series matches the second title, link or id.";
            return result;
        }

        result.ComparedTo = other.Name;
        result.ComparedToYear = other.ProductionYear;
        result.ComparedToSetId = SetId(other);
        var otherKind = other is Series ? BaseItemKind.Series : BaseItemKind.Movie;
        if (otherKind != kind)
        {
            result.Message = "Only two movies or two series can be compared: Jellyfin never suggests one for the other.";
            return result;
        }

        if (other.Id == item.Id)
        {
            result.Message = "That's the same title twice.";
            return result;
        }

        if (config.MergeDuplicates && SameTitle(item, other))
        {
            result.Message = "These two share an IMDb, TMDb or TVDb id, so they count as copies of one title and never show for each other. Untick \"Treat copies as one title\" to score them.";
            return result;
        }

        var only = new HashSet<Guid> { other.Id };
        var lookups = new SimilarityLookups();
        var current = _similarity.ScoreAsync(item, kind, user, [], 1, config, true, cancellationToken, only, lookups);
        var before = saved is null ? null : _similarity.ScoreAsync(item, kind, user, [], 1, saved, false, cancellationToken, only, lookups);
        var scored = await current.ConfigureAwait(false);
        double? savedScore = before is null ? null : (await before.ConfigureAwait(false)).FirstOrDefault()?.Score ?? 0;
        result.ComparedWithSaved = savedScore is not null;
        if (scored.Count == 0)
        {
            result.Message = "Score 0: these two share nothing this plugin scores with these settings"
                + (user is null ? "." : ", or the second is hidden from you (library access or parental controls).")
                + (savedScore > 0 ? string.Create(CultureInfo.InvariantCulture, $" With your saved settings, the score is {savedScore:F1}.") : string.Empty);
            return result;
        }

        var preview = ToPreviewItem(scored[0], item, other, config);
        preview.SavedScore = savedScore is { } s ? Math.Round(s, 1) : null;
        result.Results = [preview];
        return result;
    }

    private static bool SameTitle(BaseItem a, BaseItem b)
    {
        foreach (var provider in new[] { MediaBrowser.Model.Entities.MetadataProvider.Imdb, MediaBrowser.Model.Entities.MetadataProvider.Tmdb, MediaBrowser.Model.Entities.MetadataProvider.Tvdb })
        {
            if (a.TryGetProviderId(provider, out var x) && b.TryGetProviderId(provider, out var y)
                && string.Equals(x.Trim(), y.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The id to type into a manual set: the IMDb id, or else a TMDb id for a movie or a TVDb id
    /// for a series. Null when the title has none of these.
    /// </summary>
    internal static string? SetId(BaseItem? item)
    {
        if (item is null)
        {
            return null;
        }

        if (item.TryGetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Imdb, out var imdb) && !string.IsNullOrWhiteSpace(imdb))
        {
            return imdb.Trim();
        }

        var (provider, prefix) = item is Series
            ? (MediaBrowser.Model.Entities.MetadataProvider.Tvdb, "tvdb:")
            : (MediaBrowser.Model.Entities.MetadataProvider.Tmdb, "tmdb:");
        return item.TryGetProviderId(provider, out var id) && !string.IsNullOrWhiteSpace(id) ? prefix + id.Trim() : null;
    }

    private static PreviewItem ToPreviewItem(ScoredItem s, BaseItem source, BaseItem? candidate, PluginConfiguration config)
    {
        TagImportance? ignored = null;
        return new PreviewItem
        {
            Name = s.Name,
            Year = candidate?.ProductionYear,
            Score = Math.Round(s.Score, 1),
            Watched = s.Watched,
            Sets = s.Sets ?? [],
            // A line worth less than a twentieth of a point would show as +0.0, so it's left out.
            // Set lines stay even at zero points, because they name the shared set.
            Reasons = (s.Reasons ?? []).Where(r => r.Kind == ReasonKind.Set || Math.Round(r.Points, 1) != 0).Select(r =>
            {
                var reason = new PreviewReason { Reason = r.Reason, Points = Math.Round(r.Points, 1), IsSet = r.Kind == ReasonKind.Set, IsMinor = ReasonSummary.IsMinor(r.Points, config.ReasonThreshold) };

                // A strong Meilisearch match shows the text on both sides, so you can judge it yourself.
                if (r.Points > ComparedTextThreshold && candidate is not null)
                {
                    if (r.Kind == ReasonKind.Plot)
                    {
                        reason.Here = source.Overview?.Trim();
                        reason.There = candidate.Overview?.Trim();
                    }
                    else if (r.Kind == ReasonKind.SimilarTags)
                    {
                        ignored ??= TagText.Lookup(config);
                        reason.Here = TagText.Build(source.Tags, ignored);
                        reason.There = TagText.Build(candidate.Tags, ignored);
                    }
                }

                return reason;
            }).ToList()
        };
    }

    private async Task<BaseItem?> FindItemAsync(string? text, CancellationToken cancellationToken)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        // A pasted details-page link (…#/details?id=…), or a bare id.
        var idMatch = IdPattern().Match(text);
        if (idMatch.Success && Guid.TryParse(idMatch.Value, out var id))
        {
            var byId = _libraryManager.GetItemById(id);
            if (byId is Movie or Series)
            {
                return byId;
            }
        }

        // An IMDb, TMDb or TVDb id, or a link to an IMDb or TMDb page. The plugin's own index
        // maps these ids to items, the same way sets find their members.
        if (PreviewLookup.TryParse(text, out var provider, out var externalId, out var kinds))
        {
            foreach (var kind in kinds)
            {
                var index = await _index.GetAsync(kind, cancellationToken).ConfigureAwait(false);
                foreach (var match in index.FindByExternalId(provider + ":" + externalId))
                {
                    var found = _libraryManager.GetItemById(match);
                    if (found is Movie or Series)
                    {
                        return found;
                    }
                }
            }

            // The index can lag behind a title added moments ago, so ask Jellyfin too.
            return _libraryManager.GetItemList(new InternalItemsQuery
            {
                HasAnyProviderId = new Dictionary<string, string> { [provider] = externalId },
                IncludeItemTypes = kinds,
                IsVirtualItem = false,
                Limit = 1,
                DtoOptions = LibraryFeatureIndex.LeanOptions()
            }).FirstOrDefault();
        }

        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            SearchTerm = text,
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            IsVirtualItem = false,
            Limit = 1,
            DtoOptions = LibraryFeatureIndex.LeanOptions()
        }).FirstOrDefault();
    }

    /// <summary>Meilisearch matches worth more than this many points show the plot or tags on both sides.</summary>
    private const double ComparedTextThreshold = 1.0;

    [GeneratedRegex("[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex IdPattern();
}

/// <summary>Body for <see cref="MatchmakerController.ValidateSets"/>.</summary>
public class SetsValidationRequest
{
    /// <summary>Gets or sets the definitions text.</summary>
    public string? Text { get; set; }
}

/// <summary>Result of <see cref="MatchmakerController.ValidateSets"/>.</summary>
public class SetsValidationResult
{
    /// <summary>Gets or sets the detected format.</summary>
    public string Format { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the text couldn't be read at all.</summary>
    public bool Failed { get; set; }

    /// <summary>Gets or sets the number of groups that relate something.</summary>
    public int Groups { get; set; }

    /// <summary>Gets or sets the number of distinct ids.</summary>
    public int Ids { get; set; }

    /// <summary>Gets or sets the problems found.</summary>
    public IReadOnlyList<string> Warnings { get; set; } = [];
}

/// <summary>Body for the plot status check.</summary>
public class PlotRequest
{
    /// <summary>Gets or sets the settings to check with; null uses the saved ones.</summary>
    public PluginConfiguration? Configuration { get; set; }
}

/// <summary>Result of a plot sync.</summary>
public class PlotSyncResult
{
    /// <summary>Gets or sets a value indicating whether it worked.</summary>
    public bool Ok { get; set; }

    /// <summary>Gets or sets what happened.</summary>
    public string Message { get; set; } = string.Empty;
}

/// <summary>What "Show curiosities" has found so far.</summary>
public class CuriositiesResult
{
    /// <summary>Gets or sets why there are no results, if something went wrong.</summary>
    public string? Problem { get; set; }

    /// <summary>Gets or sets how many films have been looked up so far.</summary>
    public int Checked { get; set; }

    /// <summary>Gets or sets how many films there are.</summary>
    public int Total { get; set; }

    /// <summary>Gets or sets the film libraries that were left out because Matchmaker is unticked there.</summary>
    public IReadOnlyList<string> LeftOutLibraries { get; set; } = [];

    /// <summary>Gets or sets the pairs of films with the most similar descriptions so far, closest first.</summary>
    public IReadOnlyList<CuriousPair> SimilarPlots { get; set; } = [];
}

/// <summary>Two films that resemble each other.</summary>
public class CuriousPair
{
    /// <summary>Gets or sets one film.</summary>
    public CuriousFilm First { get; set; } = new();

    /// <summary>Gets or sets the other film.</summary>
    public CuriousFilm Second { get; set; } = new();

    /// <summary>Gets or sets Meilisearch's similarity score, 0 to 1.</summary>
    public double Score { get; set; }
}

/// <summary>One film of a pair.</summary>
public class CuriousFilm
{
    /// <summary>Gets or sets the item id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the year.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets the description.</summary>
    public string? Overview { get; set; }
}

/// <summary>Body for <see cref="MatchmakerController.Preview"/>.</summary>
public class PreviewRequest
{
    /// <summary>Gets or sets a title, a details-page link, an item id, or an IMDb, TMDb or TVDb id or link.</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the user whose access and watched state to apply.</summary>
    public Guid? UserId { get; set; }

    /// <summary>Gets or sets how many results to show.</summary>
    public int? Limit { get; set; }

    /// <summary>Gets or sets the settings to try; null uses the saved ones.</summary>
    public PluginConfiguration? Configuration { get; set; }

    /// <summary>Gets or sets a second title to score against the first, instead of listing the best matches.</summary>
    public string? CompareWith { get; set; }
}

/// <summary>Result of <see cref="MatchmakerController.Preview"/>.</summary>
public class PreviewResult
{
    /// <summary>Gets or sets the matched title.</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets its year.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets the id that names it in a manual set, such as tt0133093.</summary>
    public string? SetId { get; set; }

    /// <summary>Gets or sets its type (Movie or Series).</summary>
    public string? Type { get; set; }

    /// <summary>Gets or sets the second title, when comparing two.</summary>
    public string? ComparedTo { get; set; }

    /// <summary>Gets or sets the second title's year.</summary>
    public int? ComparedToYear { get; set; }

    /// <summary>Gets or sets the id that names the second title in a manual set.</summary>
    public string? ComparedToSetId { get; set; }

    /// <summary>Gets or sets a note to show instead of, or above, the results.</summary>
    public string? Message { get; set; }

    /// <summary>Gets or sets the scored titles, best first.</summary>
    public IReadOnlyList<PreviewItem> Results { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether Jellyfin's own providers listed anything to compare with.</summary>
    public bool HasJellyfinList { get; set; }

    /// <summary>Gets or sets the titles that Jellyfin's own providers list and Matchmaker leaves out, in Jellyfin's order.</summary>
    public IReadOnlyList<PreviewItem> LeftOut { get; set; } = [];

    /// <summary>Gets or sets why Jellyfin's own providers failed, or null when they worked.</summary>
    public string? JellyfinError { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the settings differ from the saved ones, so each
    /// result carries its saved rank and score.
    /// </summary>
    public bool ComparedWithSaved { get; set; }

    /// <summary>Gets or sets the titles the saved settings show that these settings push out, in their saved order.</summary>
    public IReadOnlyList<PreviewDropped> DroppedOut { get; set; } = [];
}

/// <summary>A title that the saved settings show and the previewed settings don't.</summary>
public class PreviewDropped
{
    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the year.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets its rank under the saved settings (1 = first).</summary>
    public int SavedRank { get; set; }

    /// <summary>Gets or sets its score under the saved settings.</summary>
    public double SavedScore { get; set; }

    /// <summary>Gets or sets its rank now; null when it no longer scores or ranks too low to find.</summary>
    public int? Rank { get; set; }

    /// <summary>Gets or sets its score now; null likewise.</summary>
    public double? Score { get; set; }
}

/// <summary>One previewed title.</summary>
public class PreviewItem
{
    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the year.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets the score.</summary>
    public double Score { get; set; }

    /// <summary>Gets or sets a value indicating whether the user has watched it.</summary>
    public bool Watched { get; set; }

    /// <summary>Gets or sets a value indicating whether Jellyfin's own providers would show it too.</summary>
    public bool InJellyfinList { get; set; }

    /// <summary>Gets or sets its rank in Jellyfin's own list (1 = first); only set for a left-out title.</summary>
    public int? JellyfinRank { get; set; }

    /// <summary>Gets or sets its rank in Matchmaker's full results; only set for a left-out title that has one.</summary>
    public int? Rank { get; set; }

    /// <summary>Gets or sets why a left-out title has no rank.</summary>
    public string? LeftOutBecause { get; set; }

    /// <summary>
    /// Gets or sets its rank under the saved settings (1 = first), when the preview compares with
    /// them; null when they don't rank it at all.
    /// </summary>
    public int? SavedRank { get; set; }

    /// <summary>Gets or sets its score under the saved settings, when the preview compares with them.</summary>
    public double? SavedScore { get; set; }

    /// <summary>Gets or sets the sets that put it first; empty when it earned its place by score.</summary>
    public IReadOnlyList<string> Sets { get; set; } = [];

    /// <summary>Gets or sets the contributions, in alphabetical order.</summary>
    public IReadOnlyList<PreviewReason> Reasons { get; set; } = [];
}

/// <summary>One contribution to a previewed score.</summary>
public class PreviewReason
{
    /// <summary>Gets or sets what matched.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Gets or sets the points.</summary>
    public double Points { get; set; }

    /// <summary>Gets or sets a value indicating whether this line is a set membership rather than points.</summary>
    public bool IsSet { get; set; }

    /// <summary>Gets or sets a value indicating whether the unrounded points don't exceed the reason threshold.</summary>
    public bool IsMinor { get; set; }

    /// <summary>Gets or sets the previewed title's plot or tags, for a strong Meilisearch match; otherwise null.</summary>
    public string? Here { get; set; }

    /// <summary>Gets or sets the matched title's plot or tags, for a strong Meilisearch match; otherwise null.</summary>
    public string? There { get; set; }
}
