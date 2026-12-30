using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Matchmaker.Api;
using Jellyfin.Plugin.Matchmaker.Configuration;
using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class PreviewDiffTests
{
    private static readonly Dictionary<string, Guid> _ids = new();

    private static Guid Id(string name)
    {
        if (!_ids.TryGetValue(name, out var id))
        {
            id = Guid.NewGuid();
            _ids[name] = id;
        }

        return id;
    }

    /// <summary>Results in the given order, scoring 100, 90, 80…</summary>
    private static List<ScoredItem> Ranked(params string[] names)
        => names.Select((n, i) => new ScoredItem(Id(n), n, 100 - (10 * i), false, null)).ToList();

    [Fact]
    public void ReportsEachShownTitlesSavedRankAndScore()
    {
        var saved = Ranked("A", "B", "C");
        var current = Ranked("B", "A", "C");

        var diff = PreviewDiff.Compare(current, saved, 3);

        Assert.Equal(new PreviewDiff.Before(2, 90), diff.Shown[0]);
        Assert.Equal(new PreviewDiff.Before(1, 100), diff.Shown[1]);
        Assert.Equal(new PreviewDiff.Before(3, 80), diff.Shown[2]);
        Assert.Empty(diff.DroppedOut);
    }

    [Fact]
    public void ATitleTheSavedSettingsNeverRankedIsNew()
    {
        var diff = PreviewDiff.Compare(Ranked("New", "A"), Ranked("A", "B"), 2);

        Assert.Null(diff.Shown[0]);
        Assert.Equal(1, diff.Shown[1]!.Rank);
    }

    [Fact]
    public void ATitleJustOutsideTheSavedListKeepsItsRank()
    {
        // Shown limit 2, but the saved side scored a wider window: C was 3rd.
        var diff = PreviewDiff.Compare(Ranked("C", "A"), Ranked("A", "B", "C"), 2);

        Assert.Equal(3, diff.Shown[0]!.Rank);
    }

    [Fact]
    public void ListsDroppedTitlesInSavedOrderWithWhereTheyAreNow()
    {
        var saved = Ranked("A", "B", "C");
        var current = Ranked("A", "X", "Y", "C");

        var diff = PreviewDiff.Compare(current, saved, 3);

        // B no longer scores at all; C still scores but fell to 4th, outside the list of 3.
        Assert.Equal(["B", "C"], diff.DroppedOut.Select(d => d.Item.Name));
        Assert.Equal(new PreviewDiff.Dropped(saved[1], 2, 90, null, null), diff.DroppedOut[0]);
        Assert.Equal(new PreviewDiff.Dropped(saved[2], 3, 80, 4, 70), diff.DroppedOut[1]);
    }

    [Fact]
    public void OnlyTitlesTheSavedSettingsShowedCanDropOut()
    {
        // D was 4th under the saved settings, so with a limit of 3 it was never shown.
        var diff = PreviewDiff.Compare(Ranked("A", "B", "C"), Ranked("A", "B", "C", "D"), 3);

        Assert.Empty(diff.DroppedOut);
    }

    [Fact]
    public void LeftOutListsOnlyWhatThePreviewDoesntShowWithJellyfinsRanks()
    {
        var leftOut = PreviewDiff.LeftOut([Id("A"), Id("B"), Id("C")], [Id("B"), Id("X")], id => id);

        Assert.Equal([new PreviewDiff.LeftOutTitle(Id("A"), 1), new PreviewDiff.LeftOutTitle(Id("C"), 3)], leftOut);
    }

    [Fact]
    public void LeftOutCountsCopiesAsOneTitleWhenTheyMerge()
    {
        ItemFeatures Copy(string name, string imdb) => new(Id(name), name) { PresentationKey = name, ExternalIds = [imdb] };
        var index = FeatureIndex.Build([Copy("A", "Imdb:tt1"), Copy("A 4K", "Imdb:tt1"), Copy("B", "Imdb:tt2"), Copy("B 4K", "Imdb:tt2")]);
        Guid[] jellyfin = [Id("A 4K"), Id("B"), Id("B 4K")];

        // The preview shows A, so its copy isn't missing, and B's two copies count once.
        Assert.Equal([new PreviewDiff.LeftOutTitle(Id("B"), 2)], PreviewDiff.LeftOut(jellyfin, [Id("A")], id => index.TitleId(id, true)));
        Assert.Equal(3, PreviewDiff.LeftOut(jellyfin, [Id("A")], id => index.TitleId(id, false)).Count);
        Assert.Equal(Id("unknown"), index.TitleId(Id("unknown"), true));
    }

    [Fact]
    public void SpotsAnyChangedSetting()
    {
        var a = new PluginConfiguration();
        var b = new PluginConfiguration();
        Assert.False(PreviewDiff.Differs(a, b));

        // These change how reasons are displayed, not any score.
        b.ShowReasons = false;
        b.ReasonThreshold = 5;
        b.ShowSetNames = true;
        Assert.False(PreviewDiff.Differs(a, b));

        b.GenreWeight = 5;
        Assert.True(PreviewDiff.Differs(a, b));

        b.GenreWeight = a.GenreWeight;
        b.Sets = "A: [tt1, tt2]\n";
        Assert.True(PreviewDiff.Differs(a, b));
    }

    [Fact]
    public void TagImportanceComparesTheTagsNotTheText()
    {
        var a = new PluginConfiguration { IgnoredTags = "sequel,Kidnapping=0.3\n\"x, y\"" };
        var b = new PluginConfiguration { IgnoredTags = "kidnapping = 0.3, sequel, \"x, y\"" };
        Assert.False(PreviewDiff.Differs(a, b));

        b.IgnoredTags = "kidnapping = 0.4, sequel, \"x, y\"";
        Assert.True(PreviewDiff.Differs(a, b));

        b.IgnoredTags = "kidnapping = 0.3, sequel";
        Assert.True(PreviewDiff.Differs(a, b));
    }
}
