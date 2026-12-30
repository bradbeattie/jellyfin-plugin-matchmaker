using System.IO;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Matchmaker.Web;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class ReasonsScriptFilterTests
{
    private const string Page = "<html><head><title>Jellyfin</title></head><body>é</body></html>";

    private static async Task<(DefaultHttpContext Context, string Body)> Get(string path, string contentType = "text/html", string body = Page, bool enabled = true, string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Headers.AcceptEncoding = "gzip";
        context.Request.Headers.IfNoneMatch = "\"old\"";
        var sent = new MemoryStream();
        context.Response.Body = sent;
        await ReasonsScriptFilter.InvokeAsync(
            context,
            async c =>
            {
                c.Response.ContentType = contentType;
                c.Response.Headers.ETag = "\"disk\"";
                var bytes = Encoding.UTF8.GetBytes(body);
                c.Response.ContentLength = bytes.Length;
                await c.Response.Body.WriteAsync(bytes);
            },
            enabled);
        return (context, Encoding.UTF8.GetString(sent.ToArray()));
    }

    [Theory]
    [InlineData("/web/")]
    [InlineData("/web/index.html")]
    [InlineData("/base/web/index.html")]
    public async Task AddsTheScriptToThePage(string path)
    {
        var (context, body) = await Get(path);

        Assert.Contains("../Matchmaker/Reasons/Script?v=", body);
        Assert.True(body.IndexOf("<script", System.StringComparison.Ordinal) < body.IndexOf("</head>", System.StringComparison.Ordinal));
        Assert.Equal(Encoding.UTF8.GetByteCount(body), context.Response.ContentLength);
        Assert.False(context.Response.Headers.ContainsKey("ETag"));
        Assert.False(context.Request.Headers.ContainsKey("If-None-Match"));
        Assert.False(context.Request.Headers.ContainsKey("Accept-Encoding"));
    }

    [Fact]
    public async Task LeavesEverythingElseAlone()
    {
        foreach (var (context, body) in new[]
        {
            await Get("/web/main.js"),
            await Get("/Items/1"),
            await Get("/web/", enabled: false),
            await Get("/web/", method: "HEAD"),
            await Get("/web/", contentType: "application/json")
        })
        {
            Assert.Equal(Page, body);
            Assert.Equal("\"disk\"", context.Response.Headers.ETag);
        }

        // A page without a head has nowhere to put the script.
        Assert.Equal("<p>Hi</p>", (await Get("/web/", body: "<p>Hi</p>")).Body);
    }
}
