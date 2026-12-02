using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Matchmaker.Api;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class PreviewLookupTests
{
    [Theory]
    [InlineData("tt0133093", "Imdb", "tt0133093")]
    [InlineData("  IMDB:TT0133093 ", "Imdb", "tt0133093")]
    [InlineData("https://www.imdb.com/title/tt0133093/?ref_=nv_sr_srsg_0", "Imdb", "tt0133093")]
    [InlineData("https://m.imdb.com/de/title/tt0944947/", "Imdb", "tt0944947")]
    public void ReadsImdbIdsForMoviesAndSeries(string text, string provider, string id)
    {
        Assert.True(PreviewLookup.TryParse(text, out var p, out var i, out var kinds));
        Assert.Equal(provider, p);
        Assert.Equal(id, i);
        Assert.Equal([BaseItemKind.Movie, BaseItemKind.Series], kinds);
    }

    [Theory]
    [InlineData("tmdb:603", "603", BaseItemKind.Movie)]
    [InlineData("https://www.themoviedb.org/movie/603-the-matrix", "603", BaseItemKind.Movie)]
    [InlineData("https://www.themoviedb.org/tv/1399-game-of-thrones?language=en", "1399", BaseItemKind.Series)]
    public void ReadsTmdbIdsForTheRightType(string text, string id, BaseItemKind kind)
    {
        Assert.True(PreviewLookup.TryParse(text, out var p, out var i, out var kinds));
        Assert.Equal("Tmdb", p);
        Assert.Equal(id, i);
        Assert.Equal([kind], kinds);
    }

    [Fact]
    public void ReadsTvdbIdsAsSeries()
    {
        Assert.True(PreviewLookup.TryParse("tvdb:121361", out var p, out var i, out var kinds));
        Assert.Equal("Tvdb", p);
        Assert.Equal("121361", i);
        Assert.Equal([BaseItemKind.Series], kinds);
    }

    [Theory]
    [InlineData("The Matrix")]
    [InlineData("1917")]
    [InlineData("https://jellyfin.example/web/#/details?id=0123456789abcdef0123456789abcdef")]
    public void LeavesTitlesAndJellyfinLinksAlone(string text)
    {
        Assert.False(PreviewLookup.TryParse(text, out _, out _, out _));
    }
}
