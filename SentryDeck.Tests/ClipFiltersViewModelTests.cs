namespace SentryDeck.Tests;

public sealed class ClipFiltersViewModelTests
{
    private static readonly DateTime Day = new(2026, 12, 6);
    private const string Drive = @"D:\TeslaCam";
    private const string Backup = @"D:\TeslaCam2";

    private static CamClip Clip(string folder, DateTime when, string reason = null, string city = "Austin") =>
        new($@"{folder}\{when:yyyy-MM-dd_HH-mm-ss}", "Recording", when, [],
            reason is null ? null : new CamEvent { Reason = reason, City = city });

    [Fact]
    public void Matches_MultipleEventsAndFolders_UnionsWithinEachGroup()
    {
        var filters = new ClipFiltersViewModel();
        var honk = Clip(Drive + @"\SavedClips", Day, "user_interaction_honk");
        var sentry = Clip(Drive + @"\SentryClips", Day);
        var manual = Clip(Drive + @"\SavedClips", Day);
        var copied = Clip(Backup, Day, "user_interaction_honk");

        filters.Events.Single(item => item.Label == "Honk").IsSelected = true;
        filters.Events.Single(item => item.Label == "Sentry").IsSelected = true;
        filters.Folders.Single(item => item.Label == "SavedClips").IsSelected = true;
        filters.Folders.Single(item => item.Label == "SentryClips").IsSelected = true;

        filters.Matches(honk).ShouldBeTrue();
        filters.Matches(sentry).ShouldBeTrue();
        filters.Matches(manual).ShouldBeFalse();
        filters.Matches(copied).ShouldBeFalse();
    }

    [Fact]
    public void Matches_DateBounds_IncludeTheEntireDayAndAllowOpenEnds()
    {
        var filters = new ClipFiltersViewModel { From = Day };
        filters.Matches(Clip(Drive, Day.AddTicks(-1))).ShouldBeFalse();
        filters.Matches(Clip(Drive, Day.AddDays(2))).ShouldBeTrue();

        filters.Through = Day;
        filters.Matches(Clip(Drive, Day)).ShouldBeTrue();
        filters.Matches(Clip(Drive, Day.AddDays(1).AddTicks(-1))).ShouldBeTrue();
        filters.Matches(Clip(Drive, Day.AddDays(1))).ShouldBeFalse();

        filters.From = null;
        filters.Matches(Clip(Drive, Day.AddDays(-3))).ShouldBeTrue();
    }

    [Fact]
    public void DateRange_EndpointsCross_KeepsTheLastDatePicked()
    {
        var filters = new ClipFiltersViewModel { Through = Day, From = Day.AddDays(1) };
        filters.Through.ShouldBe(Day.AddDays(1));
        filters.Through = Day.AddDays(-1);
        filters.From.ShouldBe(Day.AddDays(-1));
    }

    [Fact]
    public async Task Locations_SimilarPathsAndRescans_KeepOnlyVisibleSelections()
    {
        var vm = new MainWindowViewModel(() => null!, clipLoader: root => [Clip(root, Day)]);
        var library = vm.Library;
        var filters = library.Filters;
        await library.LoadClipsAsync([Drive, Backup, Drive + @"\SavedClips"]);
        filters.ShowLocations.ShouldBeTrue();
        filters.Locations.Count.ShouldBe(2);
        filters.Locations.Single(option => option.Label == Drive).IsSelected = true;
        library.DisplayedClips.Single().FullPath.ShouldStartWith(Drive + @"\");

        await library.LoadClipsAsync([Backup, Drive]);
        library.DisplayedClips.Single().FullPath.ShouldStartWith(Drive + @"\");

        await library.LoadClipsAsync([Backup]);
        filters.ShowLocations.ShouldBeFalse();
        filters.IsActive.ShouldBeFalse();
        library.HasSearch.ShouldBeFalse();
        library.DisplayedClips.Single().FullPath.ShouldStartWith(Backup + @"\");
    }

    [Fact]
    public async Task Clear_PendingSearchAndHiddenSelection_RetainsTextAndRestoresSelection()
    {
        var selected = Clip(Drive, Day, "sentry");
        var honk = Clip(Drive, Day.AddHours(1), "honk");
        var other = Clip(Drive, Day.AddHours(2), "honk", "Dallas");
        var library = new MainWindowViewModel(() => null!, clipLoader: _ => [selected, honk, other]).Library;
        await library.LoadClipsAsync([Drive]);
        library.ListSelection = selected;
        library.FilterText = "Austin";
        library.Filters.Events.Single(option => option.Label == "Honk").IsSelected = true;
        library.DisplayedClips.ShouldBe([honk]);
        library.ResultCountText.ShouldBe("1 clip");
        library.ListSelection.ShouldBeNull();
        library.SelectedClip.ShouldBeSameAs(selected);

        library.Filters.From = Day.AddDays(1);
        library.DisplayedClips.ShouldBeEmpty();
        var changes = 0;
        library.ResultsReplaced += (_, _) => changes++;
        library.Filters.ClearCommand.Execute(null);

        changes.ShouldBe(1);
        library.Filters.IsActive.ShouldBeFalse();
        library.FilterText.ShouldBe("Austin");
        library.DisplayedClips.ShouldBe([honk, selected]);
        library.ListSelection.ShouldBeSameAs(selected);
    }
}
