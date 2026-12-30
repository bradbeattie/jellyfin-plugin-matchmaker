using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class LeadCharactersTests
{
    [Theory]
    [InlineData("Elizabeth Bennet", "Elizabeth Bennet", true)]
    [InlineData("Ebenezer Scrooge", "Scrooge", true)]
    [InlineData("Danny Ocean", "Daniel Ocean", true)]
    [InlineData("Dr. Ann O'Dell", "Ann Odell (voice)", true)]
    [InlineData("Bruce Wayne / Batman", "Batman", true)]
    [InlineData("Rooster Cogburn", "Reuben J. 'Rooster' Cogburn", true)]
    [InlineData("Marlin (voice)", "Marlin", true)]
    [InlineData("Marlin (voice) (uncredited)", "Marlin [English version]", true)]
    [InlineData("Marlin (voice)", "Dory (voice)", false)]
    [InlineData("Marlin, voice", "Dory, voice", false)]
    [InlineData("Marlin - voice", "Marlin", true)]
    [InlineData("(voice)", "(voice)", false)]
    [InlineData("John Smith", "John Carter", false)]
    [InlineData("Mother", "Mother", false)]
    [InlineData("The Old Man", "Young Man", false)]
    [InlineData("Detective Quill", "Detective Marsh", false)]
    [InlineData("Himself", "Himself", false)]
    [InlineData("", "", false)]
    public void MatchesNamesAsCreditsVary(string a, string b, bool shared)
        => Assert.Equal(shared, LeadCharacters.Shared(LeadCharacters.Names([a]), LeadCharacters.Names([b])));

    [Theory]
    [InlineData("Self", true)]
    [InlineData("Himself (archive footage)", true)]
    [InlineData("self - Host|Announcer", true)]
    [InlineData("Narrator|Self|Self|Herself|Self", true)]
    [InlineData("Nora Vance|Eli Stone|Himself|Kit|Mother", false)]
    [InlineData("Self-Defence Instructor", false)]
    [InlineData("Selfish Man", false)]
    [InlineData("", false)]
    public void RecognisesPeoplePlayingThemselves(string credits, bool themselves)
        => Assert.Equal(themselves, LeadCharacters.AreThemselves(credits.Split('|', System.StringSplitOptions.RemoveEmptyEntries)));

    [Fact]
    public void AnySharedLeadIsEnough()
        => Assert.True(LeadCharacters.Shared(LeadCharacters.Names(["Mary Bell", "Tom Reed"]), LeadCharacters.Names(["Tom Reed", "Sue Park"])));
}
