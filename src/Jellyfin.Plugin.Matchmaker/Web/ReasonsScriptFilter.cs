using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Matchmaker.Web;

/// <summary>
/// Adds the More Like This reasons script to the web client's page as the server sends it. The
/// page on disk isn't touched, so there's nothing to undo when the plugin is removed.
/// </summary>
/// <remarks>
/// Jellyfin has no supported way for a plugin to add to its pages. If a later version changes how
/// the page is served, this stops adding the script and the page works as it did without it.
/// </remarks>
public sealed class ReasonsScriptFilter : IStartupFilter
{
    // Relative to /web/, so it works under any base URL. The build's id makes browsers fetch the
    // script again after an update.
    private static readonly string _tag =
        $"<script defer src=\"../Matchmaker/Reasons/Script?v={typeof(ReasonsScriptFilter).Module.ModuleVersionId:N}\"></script>";

    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.Use((context, following) => InvokeAsync(context, following, Plugin.Instance?.Configuration.ShowReasons == true));
            next(app);
        };

    /// <summary>Adds the script to a response when it's the web client's page.</summary>
    /// <param name="context">The request.</param>
    /// <param name="next">The rest of the server.</param>
    /// <param name="enabled">Whether the reasons are switched on.</param>
    /// <returns>A task.</returns>
    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next, bool enabled)
    {
        if (!enabled || !IsPage(context.Request))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // Ask for the whole page, uncompressed. A browser's saved copy may predate the script.
        foreach (var header in new[] { HeaderNames.AcceptEncoding, HeaderNames.IfNoneMatch, HeaderNames.IfModifiedSince, HeaderNames.Range, HeaderNames.IfRange })
        {
            context.Request.Headers.Remove(header);
        }

        var response = context.Response;
        var original = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            response.Body = original;
        }

        var bytes = buffer.ToArray();
        if (response.StatusCode == StatusCodes.Status200OK
            && response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true
            && !response.Headers.ContainsKey(HeaderNames.ContentEncoding)
            && AddScript(Encoding.UTF8.GetString(bytes)) is { } page)
        {
            bytes = Encoding.UTF8.GetBytes(page);
            response.ContentLength = bytes.Length;

            // These describe the file on disk. Keeping them would let a browser go on using this
            // page after the setting is switched off or the plugin is updated.
            response.Headers.Remove(HeaderNames.ETag);
            response.Headers.Remove(HeaderNames.LastModified);
            response.Headers.Remove(HeaderNames.AcceptRanges);
        }

        if (bytes.Length > 0)
        {
            await original.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>Puts the script tag at the end of a page's head.</summary>
    /// <param name="html">The page.</param>
    /// <returns>The page with the script, or null when it has no head to add to.</returns>
    internal static string? AddScript(string html)
    {
        var end = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? null : html.Insert(end, _tag);
    }

    private static bool IsPage(HttpRequest request)
        => HttpMethods.IsGet(request.Method)
            && request.Path.Value is { } path
            && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));
}
