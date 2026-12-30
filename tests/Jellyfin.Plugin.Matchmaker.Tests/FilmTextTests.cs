using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class FilmTextTests
{
    [Theory]
    [InlineData("Bruce Wayne", "Batman: Mask of the Phantasm", "Andrea rekindles an old romance with Bruce Wayne.", true)]
    [InlineData("Batman (voice)", "The Dark Knight Rises", "After Dent's death, Batman assumes responsibility.", true)]
    [InlineData("Batman (voice)", "The Dark Knight Rises", "The city turns on Batman's allies.", true)]
    [InlineData("Bruce Wayne / Batman", "The Dark Knight Rises", "The city blames Batman.", true)]
    [InlineData("Godzilla", "The Return of Godzilla", null, true)]
    [InlineData("Dr. Ann O'Dell", "Some Film", "A thief robs Ann O'Dell.", true)]
    [InlineData("Bruce Wayne", "Some Film", "Bruce Wayne returns.", true)]
    [InlineData("Bruce Wayne", "Some Film", "A cook named Bruce opens a restaurant.", false)]
    [InlineData("Will", "Some Film", "They are trapped. Will they escape?", false)]
    [InlineData("Will", "Some Film", "The will goes missing.", false)]
    [InlineData("Will", "Some Film", "A teacher helps Will.", true)]
    [InlineData("Mother", "Some Film", "A boy looks for Mother.", false)]
    [InlineData("Kit", "Some Film", "They visit Kitty.", false)]
    [InlineData("", "Some Film", "A thief.", false)]
    public void FindsCharacterNames(string lead, string title, string? description, bool found)
        => Assert.Equal(found, new FilmText(title, description).MentionsAny(LeadCharacters.Names([lead])));
}
