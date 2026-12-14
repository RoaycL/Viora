#!/usr/bin/env dotnet
#:include ../ShellLayout.cs
#:property PublishAot=false
using Viora.WinUI;

Check(ShellLayout.Scale(0) == .6 && ShellLayout.Scale(740) == .6, "narrow window");
Check(ShellLayout.Scale(2240) == 1 && ShellLayout.Scale(4480) == 2, "drawing scale");
Check(ShellLayout.Scale(double.NaN) == .6 && ShellLayout.Scale(double.PositiveInfinity) == .6, "unavailable measurement");
Check(ShellLayout.ContentLeft > ShellLayout.RailLeft + ShellLayout.RailCollapsed, "collapsed rail overlaps content");
Check(ShellLayout.ContentLeft < ShellLayout.RailLeft + ShellLayout.RailExpanded, "rail must overlay, not reflow");
Check(ShellLayout.Label(ShellPage.Search) == "搜索", "search identity");
Console.WriteLine("Stable Windows shell layout contract passed.");

static void Check(bool result, string label)
{
    if (!result) throw new InvalidOperationException(label);
}
