using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Matchmaker.Sets;

namespace Jellyfin.Plugin.Matchmaker.Api;

/// <summary>
/// Reads an external id that the preview box was given, so the preview can find a title by its
/// IMDb, TMDb or TVDb id instead of by name.
/// </summary>
public static partial class PreviewLookup
{
    /// <summary>
    /// Reads an IMDb, TMDb or TVDb id, or a link to an IMDb or TMDb page.
    /// </summary>
    /// <param name="text">What was typed: <c>tt0133093</c>, <c>imdb:tt0133093</c>, <c>tmdb:603</c>,
    /// <c>tvdb:121361</c>, or a link such as <c>https://www.themoviedb.org/tv/1399</c>.</param>
    /// <param name="provider">The Jellyfin provider name, such as "Imdb".</param>
    /// <param name="id">The id for that provider.</param>
    /// <param name="kinds">The item types that the id can name.</param>
    /// <returns>Whether the text was an id or a link that names one.</returns>
    public static bool TryParse(string text, out string provider, out string id, out BaseItemKind[] kinds)
    {
        text = text.Trim();

        // TMDb numbers movies and shows separately, so its links say which one they mean.
        var tmdbLink = TmdbLinkRegex().Match(text);
        if (tmdbLink.Success)
        {
            provider = FilmKey.TmdbProvider;
            id = tmdbLink.Groups["id"].Value;
            kinds = tmdbLink.Groups["kind"].Value == "tv" ? [BaseItemKind.Series] : [BaseItemKind.Movie];
            return true;
        }

        var imdbLink = ImdbLinkRegex().Match(text);
        if (imdbLink.Success)
        {
            provider = FilmKey.ImdbProvider;
            id = imdbLink.Groups["id"].Value.ToLowerInvariant();
            kinds = [BaseItemKind.Movie, BaseItemKind.Series];
            return true;
        }

        if (FilmSetIndex.TryParseId(text, out var key))
        {
            provider = key.Provider;
            id = key.Id;

            // As in sets, a bare tmdb: id is a movie id.
            kinds = key.Provider switch
            {
                FilmKey.TmdbProvider => [BaseItemKind.Movie],
                FilmKey.TvdbProvider => [BaseItemKind.Series],
                _ => [BaseItemKind.Movie, BaseItemKind.Series]
            };
            return true;
        }

        provider = string.Empty;
        id = string.Empty;
        kinds = [];
        return false;
    }

    [GeneratedRegex(@"themoviedb\.org/(?:[a-z-]+/)?(?<kind>movie|tv)/(?<id>\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TmdbLinkRegex();

    [GeneratedRegex(@"imdb\.com/(?:[a-z-]+/)?title/(?<id>tt\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImdbLinkRegex();
}
