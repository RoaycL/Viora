#!/usr/bin/env dotnet
#:include ../ShellLayout.cs
#:include ../ShellNavigation.cs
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
Console.WriteLine("Stable Windows shell layout and keyboard navigation contract passed.");

static void Check(bool result, string label)
{
    if (!result) throw new InvalidOperationException(label);
}
