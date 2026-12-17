#!/usr/bin/env dotnet
#:include ../ShellLayout.cs
#:include ../ShellNavigation.cs
#:include ../ShellLocalOpen.cs
#:property PublishAot=false
using Viora.WinUI;

Check(ShellLayout.Scale(0) == .6 && ShellLayout.Scale(740) == .6, "narrow window");
Check(ShellLayout.Scale(2240) == 1 && ShellLayout.Scale(4480) == 2, "drawing scale");
Check(ShellLayout.Scale(double.NaN) == .6 && ShellLayout.Scale(double.PositiveInfinity) == .6, "unavailable measurement");
Check(ShellLayout.ContentLeft > ShellLayout.RailLeft + ShellLayout.RailCollapsed, "collapsed rail overlaps content");
Check(ShellLayout.ContentLeft < ShellLayout.RailLeft + ShellLayout.RailExpanded, "rail must overlay, not reflow");
Check(ShellLayout.Label(ShellPage.Search) == "搜索", "search identity");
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

static void Check(bool result, string label)
{
    if (!result) throw new InvalidOperationException(label);
}
