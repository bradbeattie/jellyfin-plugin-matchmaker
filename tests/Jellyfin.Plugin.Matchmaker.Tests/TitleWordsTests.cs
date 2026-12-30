using System.Linq;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class TitleWordsTests
{
    [Theory]
    [InlineData("The Thing", "The Thing", true)]
    [InlineData("Ocean's 11", "OCEANS 11", true)]
    [InlineData("Spider-Man", "Spiderman", true)]
    [InlineData("Amélie", "Amelie", true)]
    [InlineData("Nosferatu", "Nosferatu the Vampyre", true)]
    [InlineData("Nosferatu: A Symphony of Horror", "Nosferatu the Vampyre", true)]
    [InlineData("The Thing", "The Thing from Another World", true)]
    [InlineData("The Mummy", "Mummy", true)]
    [InlineData("Godzilla vs. Hedorah", "Godzilla vs. Gigan", true)]
    [InlineData("Godzilla vs. Hedorah", "Godzilla Raids Again", true)]
    [InlineData("Batman v Superman: Dawn of Justice", "Batman Returns", true)]
    [InlineData("Harry Potter and the Goblet of Fire", "Harry Potter and the Half-Blood Prince", true)]
    [InlineData("Mothra vs. Godzilla", "The Return of Godzilla", true)]
    [InlineData("Shin Godzilla", "Godzilla's Revenge", true)]
    [InlineData("Aliens", "Alien Resurrection", true)]
    [InlineData("Night of the Living Dead", "Night of the Comet", true)]
    [InlineData("Man of the Year", "Year of the Dog", false)]
    [InlineData("Heat", "In the Heat of the Night", false)]
    [InlineData("The Girl with the Dragon Tattoo", "Girl with a Pearl Earring", false)]
    [InlineData("V for Vendetta", "V for Victory", false)]
    [InlineData("Alien", "Alienated", false)]
    [InlineData("It", "It Happened One Night", false)]
    [InlineData("The Lost City", "The Lost Boys", false)]
    [InlineData("A Simple Plan", "Plan", false)]
    [InlineData("???", "!!!", false)]
    [InlineData("???", "Nosferatu", false)]
    [InlineData(": Nosferatu", "Something Else", false)]
    public void MatchesVersionsOfATitle(string a, string b, bool same)
    {
        Assert.Equal(same, Matches(a, b));
        Assert.Equal(same, Matches(b, a));
    }

    [Fact]
    public void AnotherFilmCanGiveTheSeriesItsName()
    {
        Assert.False(Matches("Jaws Returns", "Jaws 1985"));
        Assert.True(Matches("Jaws Returns", "Jaws 1985", "Jaws"));
        Assert.True(Matches("Jaws Returns", "Jaws 1985", "Jaws vs. Kong"));
        Assert.False(Matches("Jaws Returns", "Jaws 1985", "Kong"));
    }

    private static bool Matches(string a, string b, params string[] others)
        => new TitleWords(a).Matches(new TitleWords(b), others.Append(a).Append(b).Select(t => new TitleWords(t).SeriesName).OfType<string>().ToHashSet());
}
