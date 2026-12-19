#!/usr/bin/env dotnet
#:include ../ShellLayout.cs
#:include ../ShellHomeLayout.cs
#:include ../ShellSettingsLayout.cs
#:include ../LocalHomeShelves.cs
#:include ../LocalVideoLibrary.cs
#:include ../LocalHistory.cs
#:include ../LocalBookmark.cs
#:include ../ShellNavigation.cs
#:include ../ShellLocalOpen.cs
#:property PublishAot=false
using Viora.WinUI;

if (ShellLayout.FirstWindow(0, 0, 1920, 1040, 96) != (160, 70, 1600, 900) ||
    ShellLayout.FirstWindow(-2560, 16, 2560, 1360, 144) != (-2480, 21, 2400, 1350) ||
    ShellLayout.FirstWindow(0, 0, 1024, 728, 96) != (0, 76, 1024, 576) ||
    ShellLayout.FirstWindow(12, 20, 0, 100, 0) != (12, 20, 0, 0))
    throw new InvalidOperationException("Windows placement must preserve stable desktop proportions, DPI and work-area bounds.");


Check(ShellLayout.Scale(0) == .6 && ShellLayout.Scale(740) == .6, "narrow window");
Check(ShellLayout.Scale(2240) == 1 && ShellLayout.Scale(4480) == 2, "drawing scale");
Check(ShellLayout.Scale(double.NaN) == .6 && ShellLayout.Scale(double.PositiveInfinity) == .6, "unavailable measurement");
Check(ShellLayout.ContentLeft > ShellLayout.RailLeft + ShellLayout.RailCollapsed, "collapsed rail overlaps content");
Check(ShellLayout.ContentLeft < ShellLayout.RailLeft + ShellLayout.RailExpanded, "rail must overlay, not reflow");
Check(ShellLayout.Label(ShellPage.Search) == "搜索", "search identity");
// Default Windows layout from Flutter v0.17.8, not the TV top tabs or a
// floating/reflowing redesign. Measurements are native DIPs after design scale.
double desktop = ShellLayout.Scale(1600);
Near(ShellLayout.RailCollapsed * desktop, 440d / 7, "collapsed rail at 1600");
Near(ShellLayout.RailExpanded * desktop, 200, "expanded rail at 1600");
Near(ShellLayout.RailRow * desktop, 40, "rail row at 1600");
Near((ShellLayout.RailRow + ShellLayout.RailRowGap) * desktop, 50, "row pitch at 1600");
Near(ShellLayout.Glyph * desktop, 20, "glyph at 1600");
Near(ShellLayout.Search * desktop, 250d / 7, "search diameter at 1600");
Near(ShellLayout.StatusGap * desktop, 10, "clock/search gap at 1600");
Near(ShellLayout.RailExpanded * ShellLayout.Scale(960), 168, "expanded rail at minimum");
Near(ShellHomeLayout.HeroHeight(900, desktop), 612, "welcome hero at 1600×900");
Near(ShellHomeLayout.HeroHeight(900, desktop) - ShellHomeLayout.ButtonBottom * desktop, 572, "welcome button anchor");
Near(ShellHomeLayout.CopyWidth * desktop, 700, "welcome copy width");
Near(ShellHomeLayout.Title * desktop, 80, "welcome display font");
double minimum = ShellLayout.Scale(960);
Near(ShellHomeLayout.HeroHeight(540, minimum) - ShellHomeLayout.ButtonBottom * minimum, 333.6, "welcome anchor at 960×540");
Near(ShellHomeLayout.HeroHeight(540, minimum) + ShellHomeLayout.OfflineStatusTop * minimum, 374.4,
    "first offline section heading at 960×540");
Near(ShellHomeLayout.HeroHeight(540, minimum) + ShellHomeLayout.OfflineActionTop * minimum, 439.2,
    "real local action occupies the first offline row action mark");
Near(ShellHomeLayout.HeroHeight(900, desktop) + ShellHomeLayout.OfflineStatusTop * desktop, 4344d / 7,
    "first offline section heading at 1600×900");
Check(ShellHomeLayout.HeroHeight(540, minimum) +
    (ShellHomeLayout.OfflineActionTop + ShellHomeLayout.OfflineActionHeight) * minimum < 540,
    "real local action remains inside the normal small viewport");
Near(ShellHomeLayout.HeroHeight(250, minimum), 360, "welcome can scroll past a tiny viewport");
Near(ShellHomeLayout.HeroHeight(1440, desktop), 5500d / 7, "welcome tall-window design maximum");
Near((ShellHomeLayout.PrimaryHeight - ShellHomeLayout.SecondaryHeight) * desktop, 40d / 7, "welcome pill height difference");
double settingsPanelX = ShellLayout.ContentLeft + ShellSettingsLayout.CategoryWidth + ShellSettingsLayout.Gutter;
Near(settingsPanelX * desktop, 2820d / 7, "settings playback panel at 1600×900");
Near(ShellSettingsLayout.PanelHeight(900, desktop), 5380d / 7, "settings viewport top and bottom safety");
Near((settingsPanelX + ShellSettingsLayout.PanelPadding) * minimum, 360, "settings panel content at 960×540");
Near(ShellSettingsLayout.PanelHeight(540, minimum), 429.6, "settings minimum-window independent scroll viewport");
Near(ShellSettingsLayout.ChoiceHeight * minimum, 26.4, "compact playback choice");
Check(ShellSettingsLayout.Panel == 0x0DFFFFFF && ShellSettingsLayout.PanelBorder == 0x14FFFFFF &&
    ShellSettingsLayout.ChoiceSelected == 0x29FFFFFF && ShellSettingsLayout.ChoiceSelectedBorder == 0xB3FFFFFF,
    "stable Windows settings panel and selected choice palette");
Near(LocalHomeShelves.LandscapeWidth * desktop, 2000d / 7, "recent Card width at 1600");
Near(LocalHomeShelves.LandscapeImage * minimum, 135, "recent Card image at 960");
Near(LocalHomeShelves.PosterWidth * minimum, 132, "added poster width at 960");
Near(LocalHomeShelves.PosterImage * desktop, 1650d / 7, "added poster image at 1600");
Near(LocalHomeShelves.FocusBleed * desktop, 20, "home card focus bleed");
Check(LocalHomeShelves.RememberedIndex(4, 1, 5) == 4 && LocalHomeShelves.RememberedIndex(-1, 4, 2) == 1 &&
    LocalHomeShelves.RememberedIndex(-1, 4, 0) == -1, "exact row key wins; empty never focuses");
var localHistory = new LocalHistory();
var localLibrary = new LocalVideoLibrary();
Check(LocalHomeShelves.Snapshot(LocalHomeShelf.Recent, localHistory, localLibrary).Length == 0 &&
    LocalHomeShelves.Snapshot(LocalHomeShelf.Added, localHistory, localLibrary).Length == 0, "fresh Home emits no cards");
string sameNameA = Path.Combine(Path.GetTempPath(), "viora-owned-a", "Same.mp4");
string sameNameB = Path.Combine(Path.GetTempPath(), "viora-owned-b", "Same.mp4");
Check(localLibrary.Add(sameNameA) == AddVideo.Added && localLibrary.Add(sameNameB) == AddVideo.Added &&
    localLibrary.Add(sameNameA) == AddVideo.Duplicate, "same titles remain exact selected paths");
var addedClips = LocalHomeShelves.Snapshot(LocalHomeShelf.Added, localHistory, localLibrary);
Check(addedClips.Length == 2 && addedClips[0].FilePath == sameNameB && addedClips[1].FilePath == sameNameA &&
    addedClips[0].Title == addedClips[1].Title && addedClips[0].Replay is null &&
    LocalHomeShelves.Owns(addedClips[1], localHistory, localLibrary), "actual adds newest first without resume assertion");
Check(LocalHomeShelves.Snapshot(LocalHomeShelf.Recent, localHistory, localLibrary).Length == 0 && !localHistory.Remember(null),
    "a library pick or absent play identity never becomes recent");
var playA = new LocalHistory.Video(sameNameA, 100, 200);
var playB = new LocalHistory.Video(sameNameB, 100, 200);
Check(localHistory.Remember(playA) && localHistory.Remember(playB), "admit only original started sources");
var oldA = LocalHomeShelves.Snapshot(LocalHomeShelf.Recent, localHistory, localLibrary)[1];
Check(oldA.Replay == playA && LocalHomeShelves.Owns(oldA, localHistory, localLibrary), "recent slot preserves validated identity");
Check(localHistory.Remember(new LocalHistory.Video(sameNameA, 100, 201)) &&
    !LocalHomeShelves.Owns(oldA, localHistory, localLibrary), "replaced same-path playback invalidates the old row");
Check(LocalHomeShelves.Snapshot(LocalHomeShelf.Recent, localHistory, localLibrary)[0].FilePath == sameNameA &&
    !LocalHomeShelves.Owns(oldA with { FilePath = sameNameB }, localHistory, localLibrary), "recent order and stale cross-file refusal");
for (int i = 0; i < 40; ++i)
{
    string owned = Path.Combine(Path.GetTempPath(), $"viora-owned-bounded-{i}.mp4");
    _ = localLibrary.Add(owned);
    _ = localHistory.Remember(new LocalHistory.Video(owned, 100, 202));
}
var boundedRecent = LocalHomeShelves.Snapshot(LocalHomeShelf.Recent, localHistory, localLibrary);
var boundedAdded = LocalHomeShelves.Snapshot(LocalHomeShelf.Added, localHistory, localLibrary);
Check(boundedRecent.Length == 32 && boundedAdded.Length == 32 &&
    boundedRecent[0].Title == "viora-owned-bounded-39.mp4" && boundedAdded[0].Title == "viora-owned-bounded-29.mp4",
    "Home stays bounded by the original two independent session stores");
Check(!LocalHomeShelves.Owns(boundedAdded[0] with { Shelf = (LocalHomeShelf)(-1) }, localHistory, localLibrary),
    "unknown row does not grant a local activation");
Check(ShellLayout.GlassBorder == 0x1FFFFFFF && ShellLayout.RailOpen == 0x2914161E &&
    ShellLayout.RailSelected == 0x29FFFFFF && ShellLayout.RailIdleInk == 0x9EFFFFFF &&
    ShellLayout.RailFocusInk == 0xFF0B0C10, "stable rail palette");
Check(ShellLayout.SearchIdle == 0x1FFFFFFF && ShellLayout.SearchSelected == 0x33FFFFFF &&
    ShellLayout.ClockInk == 0xEBFFFFFF, "stable status and search palette");
// Stable test/focus_navigation_test.dart: only the first item can escape to
// the rail, and Right at the end must not wrap or focus another control.
Check(ShellNavigation.Horizontal(1, 4, left: true) == ShellDestination.Previous, "10 s → 5 s, not rail");
Check(ShellNavigation.Horizontal(0, 4, left: true) == ShellDestination.Rail, "5 s → rail");
Check(ShellNavigation.Horizontal(2, 4, left: false) == ShellDestination.Next, "15 s → 30 s");
Check(ShellNavigation.Horizontal(3, 4, left: false) == ShellDestination.Stay, "30 s stays at right edge");
Check(ShellNavigation.Horizontal(0, 1, left: true) == ShellDestination.Rail, "single action → rail");
Check(ShellNavigation.Horizontal(-1, 0, left: true) == ShellDestination.Stay, "no target during teardown");

// One physical press must never traverse both the rail and its underlying page.
Check(ShellNavigation.Back(ShellPage.Settings, true, false, false) == ShellDestination.Content, "rail → settings");
Check(ShellNavigation.Back(ShellPage.Settings, false, false, true) == ShellDestination.Stay, "held key after rail");
Check(ShellNavigation.Back(ShellPage.Settings, false, false, false) == ShellDestination.Home, "settings → home");
Check(ShellNavigation.Back(ShellPage.Library, true, true, false) == ShellDestination.Content, "rail before child");
Check(ShellNavigation.Back(ShellPage.Library, false, true, false) == ShellDestination.Parent, "child → library");
Check(ShellNavigation.Back(ShellPage.Library, false, false, true) == ShellDestination.Stay, "held key after child");
Check(ShellNavigation.Back(ShellPage.Home, false, false, false) == ShellDestination.Stay, "Windows Back never exits");
// The shell keeps the player window after picker cancellation and Close Video.
int choices = 0;
var picker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
Task Choose()
{
    choices++;
    return picker.Task;
}

var cancel = ShellLocalOpen.DispatchAsync(canChoose: true, hasMedia: false, explicitSelection: false, choose: Choose);
Check(choices == 1 && ReferenceEquals(cancel, picker.Task), "Home reopens chooser in an existing idle player");
Check(ShellLocalOpen.DispatchAsync(canChoose: false, hasMedia: false, explicitSelection: false, choose: Choose).IsCompleted &&
    choices == 1, "second Home activation while picker is pending does not duplicate it");
picker.SetResult(); // The existing player stays idle after dismissal.
picker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var reopen = ShellLocalOpen.DispatchAsync(canChoose: true, hasMedia: false, explicitSelection: false, choose: Choose);
Check(choices == 2 && ReferenceEquals(reopen, picker.Task), "Home reopens after a cancelled picker");
picker.SetResult();
Check(ShellLocalOpen.DispatchAsync(canChoose: true, hasMedia: true, explicitSelection: false, choose: Choose).IsCompleted &&
    choices == 2, "Home foregrounds loaded, paused or buffering media without offering a replacement");
await ShellLocalOpen.DispatchAsync(canChoose: false, hasMedia: true, explicitSelection: true, choose: Choose);
Check(choices == 2, "teardown or pending picker also blocks a second explicit open");
await ShellLocalOpen.DispatchAsync(canChoose: true, hasMedia: true, explicitSelection: true, choose: Choose);
Check(choices == 3, "an explicit Library or History item can still replace loaded media");
await ShellLocalOpen.DispatchAsync(canChoose: true, hasMedia: false, explicitSelection: false, choose: Choose);
Check(choices == 4, "Home can choose again after closing the previous media");
Console.WriteLine("Stable Windows shell layout and keyboard navigation contract passed.");
Console.WriteLine("viora_winui_shell_idle_reopen=passed");

static void Near(double actual, double expected, string label) =>
    Check(Math.Abs(actual - expected) < .001, label);

static void Check(bool result, string label)
{
    if (!result) throw new InvalidOperationException(label);
}
