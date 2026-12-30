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
    [InlineData("Alien", "Alienated", false)]
    [InlineData("It", "It Happened One Night", false)]
    [InlineData("The Lost City", "The Lost Boys", false)]
    [InlineData("A Simple Plan", "Plan", false)]
    [InlineData("???", "!!!", false)]
    [InlineData("???", "Nosferatu", false)]
    [InlineData(": Nosferatu", "Something Else", false)]
    public void MatchesVersionsOfATitle(string a, string b, bool same)
    {
        Assert.Equal(same, new TitleWords(a).Matches(new TitleWords(b)));
        Assert.Equal(same, new TitleWords(b).Matches(new TitleWords(a)));
    }
}
