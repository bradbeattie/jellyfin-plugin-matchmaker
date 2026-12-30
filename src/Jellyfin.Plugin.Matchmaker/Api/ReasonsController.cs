using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Matchmaker.Api;

/// <summary>
/// Tells the web client why titles are in More Like This. Any signed-in user can ask, but only
/// about titles they may see.
/// </summary>
[ApiController]
[Route("Matchmaker/Reasons")]
[Authorize]
public class ReasonsController : ControllerBase
{
    private const string ScriptResource = "Jellyfin.Plugin.Matchmaker.Web.reasons.js";

    /// <summary>The web client asks about 12.</summary>
    private const int MaxTitles = 100;

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly SimilarityService _similarity;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReasonsController"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="similarity">The scoring service.</param>
    public ReasonsController(ILibraryManager libraryManager, IUserManager userManager, SimilarityService similarity)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _similarity = similarity;
    }

    /// <summary>Serves the script that shows the reasons.</summary>
    /// <returns>The script.</returns>
    [HttpGet("Script")]
    [AllowAnonymous] // a script tag can't send the user's token
    [ResponseCache(Duration = 86400)]
    public ActionResult Script()
        => typeof(ReasonsController).Assembly.GetManifestResourceStream(ScriptResource) is { } script
            ? File(script, "text/javascript; charset=utf-8")
            : NotFound();

    /// <summary>Explains why titles are listed as similar to another.</summary>
    /// <param name="itemId">The title being viewed.</param>
    /// <param name="ids">The listed titles, separated by commas.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The reasons, by item id. A title that Matchmaker wouldn't list is left out.</returns>
    [HttpGet("{itemId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Dictionary<string, ReasonSummary>>> Reasons(
        [FromRoute] Guid itemId,
        [FromQuery] string? ids,
        CancellationToken cancellationToken)
    {
        // API keys belong to no user, and what a title may reveal depends on the user.
        var user = Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var userId) && userId != Guid.Empty
            ? _userManager.GetUserById(userId)
            : null;
        if (user is null)
        {
            return Forbid();
        }

        var item = _libraryManager.GetItemById<BaseItem>(itemId, user);
        if (item is null)
        {
            return NotFound();
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var wanted = (ids ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(MaxTitles)
            .Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToHashSet();
        BaseItemKind? kind = item switch
        {
            Movie when config.EnableMovies => BaseItemKind.Movie,
            Series when config.EnableSeries => BaseItemKind.Series,
            _ => null
        };
        if (!config.ShowReasons || kind is null || wanted.Count == 0)
        {
            return new Dictionary<string, ReasonSummary>();
        }

        // Rank everything, as the list itself does, so the collection limits' notes are the same.
        var scored = await _similarity.ScoreAsync(item, kind.Value, user, [], int.MaxValue, config, true, cancellationToken, explainOnly: wanted)
            .ConfigureAwait(false);
        var isAdministrator = User.IsInRole("Administrator");
        return scored
            .Where(s => wanted.Contains(s.Id))
            .ToDictionary(s => s.Id.ToString("N"), s => ReasonSummary.From(s.Reasons ?? [], config.ShowSetNames, isAdministrator, config.ReasonThreshold));
    }
}
