using System.Linq;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Sets;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class FilmSetIndexTests
{
    private static readonly FilmKey Unrelated = FilmKey.Imdb("tt0000099");
    private static readonly FilmKey Member = FilmKey.Imdb("tt1234567");

    // A typical list, in both formats: they must load identically.
    private const string RealYaml = """
        A: [tt1000001, tt1000002]
        B: [[tt2000001, tt2000002], tt2000003]
        C: [tt3000001, tt3000002]
        D: [tt4000001, tt4000002]
        E: [tt5000001, tt5000002, tt5000003]
        F: [tt6000001, tt6000002]
        G: [tt7000001, tt7000002]
        H: [tt8000001, tt8000002]
        I: [tt9000001, tt9000002]
        J: [tt10000001, tt10000002]
        K: [tt11000001, tt11000002]
        L: [tt12000001, tt12000002]
        M: [tt13000001, tt13000002]
        """;

    private const string RealLines = """
        tt1000001, tt1000002  # A
        tt2000001/tt2000002, tt2000003  # B
        tt3000001, tt3000002  # C
        tt4000001, tt4000002  # D
        tt5000001, tt5000002, tt5000003  # E
        tt6000001, tt6000002  # F
        tt7000001, tt7000002  # G
        tt8000001, tt8000002  # H
        tt9000001, tt9000002  # I
        tt10000001, tt10000002  # J
        tt11000001, tt11000002  # K
        tt12000001, tt12000002  # L
        tt13000001, tt13000002  # M
        """;

    private static string[] Related(FilmSetIndex index, string imdbId)
        => index.GetRelated([FilmKey.Imdb(imdbId)]).Select(k => k.Id).ToArray();

    [Fact]
    public void DefaultConfig_IsYaml_WithInstructionsButNoSets()
    {
        var index = FilmSetIndex.Parse(PluginConfiguration.DefaultSets);

        Assert.False(index.Failed);
        Assert.Empty(index.Warnings);
        Assert.Equal(FilmSetIndex.YamlFormat, index.Format);
        Assert.Empty(index.Groups);
    }

    [Fact]
    public void TypicalList_LoadsTheSameFromYamlAndOneLineFormats()
    {
        var yaml = FilmSetIndex.Parse(RealYaml);
        var lines = FilmSetIndex.Parse(RealLines);

        Assert.Empty(yaml.Warnings);
        Assert.Empty(lines.Warnings);
        Assert.Equal(FilmSetIndex.YamlFormat, yaml.Format);
        Assert.Equal(FilmSetIndex.LinesFormat, lines.Format);
        Assert.Equal(13, yaml.Groups.Count);
        Assert.Equal(lines.Groups.Select(g => g.Name), yaml.Groups.Select(g => g.Name));

        foreach (var id in yaml.Groups.SelectMany(g => g.Slots).SelectMany(s => s).Distinct())
        {
            Assert.Equal(lines.GetRelated([id]), yaml.GetRelated([id]));
        }

        // The two films in B's nested list each relate to the third, not to each other.
        Assert.Equal(new[] { "tt2000003" }, Related(yaml, "tt2000001"));
        Assert.Equal(new[] { "tt2000001", "tt2000002" }, Related(yaml, "tt2000003"));
    }

    [Fact]
    public void BlockStyle_WithTitleComments_MatchesFlowStyle()
    {
        var index = FilmSetIndex.Parse("""
            Nested:
              - [tt2000001, tt2000002]   # Film A, Film B
              - tt2000003                # Film C

            Trio:
              - tt01
              - - tt02     # nested block list
                - tt03
              - tt04
            """);

        Assert.Empty(index.Warnings);
        Assert.Equal(new[] { "tt2000003" }, Related(index, "tt2000001"));
        Assert.Equal(new[] { "tt01", "tt04" }, Related(index, "tt02"));
        Assert.Equal(new[] { "tt02", "tt03", "tt04" }, Related(index, "tt01"));
    }

    [Fact]
    public void FilmInSeveralGroups_GetsUnion_WithoutDuplicates()
    {
        var index = FilmSetIndex.Parse("""
            a: [tt01, tt02]
            b: [tt01, tt02, tt03]
            unrelated: [tt09, tt10]
            """);

        Assert.Equal(new[] { "tt02", "tt03" }, Related(index, "tt01"));
        Assert.Empty(Related(index, "tt99"));
    }

    [Fact]
    public void QuotedTmdbIds_AndSlashInsideYaml_AreAccepted()
    {
        var index = FilmSetIndex.Parse("""
            x: ["tmdb:54321", tt1234567]
            y: [tt01, tt02/tt03]
            z:
              - tmdb:12345
              - tt1234567
            """);

        Assert.Empty(index.Warnings);
        Assert.Equal(new[] { Member }, index.GetRelated([Unrelated, FilmKey.Tmdb("54321")]));
        Assert.Equal(new[] { "tt01" }, Related(index, "tt02"));
        Assert.Equal(new[] { Member }, index.GetRelated([FilmKey.Tmdb("12345")]));
        Assert.Contains(FilmKey.Tmdb("12345"), index.GetRelated([Member]));
    }

    [Fact]
    public void SyntaxError_FailsWithLineNumber()
    {
        var index = FilmSetIndex.Parse("""
            good: [tt01, tt02]
            broken: [tt03, tt04
            """);

        Assert.True(index.Failed);
        Assert.Empty(index.Groups);
        Assert.StartsWith("Line ", Assert.Single(index.Warnings));
    }

    [Fact]
    public void DuplicateGroupName_FailsWithClearMessage()
    {
        var index = FilmSetIndex.Parse("""
            Same name: [tt01, tt02]
            Same name: [tt03, tt04]
            """);

        Assert.True(index.Failed);
        Assert.Contains("used twice", Assert.Single(index.Warnings));
    }

    [Fact]
    public void BadEntries_AreReportedWithLineNumbers_ButDoNotBreakParsing()
    {
        var index = FilmSetIndex.Parse("""
            solo: [tt01]
            not a list: tt02
            bad id: [tt03, Nonsense, tt04]
            too deep: [tt05, [[tt06]], tt07]
            """);

        Assert.False(index.Failed);
        Assert.Equal(new[] { "bad id", "too deep" }, index.Groups.Select(g => g.Name));
        Assert.Equal(4, index.Warnings.Count);
        Assert.Contains(index.Warnings, w => w.StartsWith("Line 3 (bad id)", System.StringComparison.Ordinal) && w.Contains("\"Nonsense\"", System.StringComparison.Ordinal));
        Assert.Equal(new[] { "tt04" }, Related(index, "tt03"));
    }

    [Fact]
    public void TopLevelList_IsRejected()
    {
        var index = FilmSetIndex.Parse("- tt01\n- tt02\n");
        Assert.True(index.Failed);
    }

    [Fact]
    public void EmptyOrCommentOnly_LoadsNothing_WithoutErrors()
    {
        Assert.Empty(FilmSetIndex.Parse("").Groups);
        var index = FilmSetIndex.Parse("# nothing yet\n");
        Assert.False(index.Failed);
        Assert.Empty(index.Groups);
        Assert.Empty(index.Warnings);
    }

    [Fact]
    public void OneLineFormat_StillSupportsSlashAcrossSeveralSlots()
    {
        var index = FilmSetIndex.Parse("tt01, tt02/tt03, tt04  # legacy");

        Assert.Equal(FilmSetIndex.LinesFormat, index.Format);
        Assert.Equal(new[] { "tt01", "tt04" }, Related(index, "tt02"));
        Assert.Equal(new[] { "tt01", "tt02", "tt03" }, Related(index, "tt04"));
    }

    [Theory]
    [InlineData("tt1234567", "Imdb", "tt1234567")]
    [InlineData("TT1234567", "Imdb", "tt1234567")]
    [InlineData("imdb:tt1234567", "Imdb", "tt1234567")]
    [InlineData("tmdb:12345", "Tmdb", "12345")]
    [InlineData("tvdb:123456", "Tvdb", "123456")]
    [InlineData("Tvdb:123456", "Tvdb", "123456")]
    public void TryParseId_AcceptsDocumentedForms(string token, string provider, string id)
    {
        Assert.True(FilmSetIndex.TryParseId(token, out var key));
        Assert.Equal(provider, key.Provider);
        Assert.Equal(id, key.Id);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("Nonsense")]
    [InlineData("https://www.imdb.com/title/tt1234567")]
    public void TryParseId_RejectsEverythingElse(string token)
    {
        Assert.False(FilmSetIndex.TryParseId(token, out _));
    }
}
