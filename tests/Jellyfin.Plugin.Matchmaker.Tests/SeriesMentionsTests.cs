using System.Collections.Generic;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class SeriesMentionsTests
{
    private static readonly HashSet<string> _series = ["godzilla", "batman", "heat", "lord of the rings", "oceans eleven", "chicago", "harry potter"];

    [Theory]
    [InlineData("The Dark Knight Rises", "After Dent's death, Batman assumes responsibility.", "Batman: Mask of the Phantasm", "A figure hunts criminals, wrongly implicating Batman in the murders.", true)]
    [InlineData("Mothra vs. Godzilla", "A giant egg washes ashore.", "The Return of Godzilla", "Tokyo learns that Godzilla is back.", true)]
    [InlineData("Mothra vs. Godzilla", "A giant egg washes ashore.", "The Return of Godzilla", "The army fears Godzilla's return.", true)]
    [InlineData("Mothra vs. Godzilla", "A giant egg washes ashore.", "The Return of Godzilla", "A monster is back.", false)]
    [InlineData("Heat", "A thief plans one last job.", "In the Heat of the Night", "A detective solves a murder in the summer heat.", false)]
    [InlineData("Heat", "A thief plans one last job.", "Some Film", "It's summer. Heat fills the town.", false)]
    [InlineData("Film A", "A hobbit joins The Lord of the Rings quest.", "Film B", "Fans of The Lord of the Rings meet.", true)]
    [InlineData("Film A", "Harry Potter goes to school.", "Film B", "A boy meets Harry Potter.", true)]
    [InlineData("Film A", "The crew of Ocean's Eleven returns.", "Oceans Eleven", "A heist.", true)]
    [InlineData("Film A", "A cop leaves Chicago.", "Film B", "A singer moves to Chicago.", false)]
    [InlineData("Film A", "A man meets Batman.", "Film B", "A man meets Robin.", false)]
    [InlineData("Film A", null, "Film B", null, false)]
    public void RecognisesASeriesThatBothMention(string titleA, string? plotA, string titleB, string? plotB, bool shares)
    {
        SeriesMentions a = new(titleA, plotA, _series), b = new(titleB, plotB, _series);

        Assert.Equal(shares, a.Shares(b));
        Assert.Equal(shares, b.Shares(a));
    }
}
