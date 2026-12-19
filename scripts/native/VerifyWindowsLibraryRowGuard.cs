#!/usr/bin/env dotnet
#:include WindowsReleaseDesktop.cs
#:property PublishAot=false
#:property Nullable=disable

static double[] R(double l, double t, double r, double b) => [l,t,r,b];

var row = R(-40, 14, 120, 93);
var list = R(0, 54, 80, 80);
var shell = R(3, 11, 200, 200);
var points = WindowsReleaseDesktop.LibraryRowCandidates(row, list, shell);
Check(points.Length == 18 && points[0] == 41 && points[1] == 66, "clipped center first, bounded attempts");
for (int i = 0; i < points.Length; i += 2)
{
    int x = points[i], y = points[i + 1];
    Check(x >= 3 && x < 80 && y >= 54 && y < 80, "point must be physical and inside all three boxes");
    Check(WindowsReleaseDesktop.IsWithinLibraryClip(x, y, row, list, shell), "production recheck must accept its own point");
}
Check(!WindowsReleaseDesktop.IsWithinLibraryClip(2, 66, row, list, shell), "reject outside Shell left edge");
Check(!WindowsReleaseDesktop.IsWithinLibraryClip(80, 66, row, list, shell), "reject exclusive List right edge");
Check(!WindowsReleaseDesktop.IsWithinLibraryClip(41, 53, row, list, shell), "reject above scrolled viewport");
Check(!WindowsReleaseDesktop.IsWithinLibraryClip(41, 66, R(-40, 71, 120, 93), list, shell), "relayout invalidates old point");
Check(WindowsReleaseDesktop.LibraryRowCandidates(R(81, 54, 120, 90), list, shell).Length == 0, "fully hidden horizontally");
Check(WindowsReleaseDesktop.LibraryRowCandidates(R(0, 80, 30, 93), list, shell).Length == 0, "fully beyond vertical viewport");
Check(WindowsReleaseDesktop.LibraryRowCandidates(R(79, 55, 80, 76), list, shell).Length == 0, "single sliver is not an actionable row");
Check(WindowsReleaseDesktop.LibraryRowCandidates(R(30, 32, 10, 52), list, shell).Length == 0, "inverted geometry");
Check(WindowsReleaseDesktop.LibraryRowCandidates(R(double.NaN, 0, 100, 100), list, shell).Length == 0, "NaN bounds");
Check(WindowsReleaseDesktop.LibraryRowCandidates(R(double.NegativeInfinity, 0, 100, 100), list, shell).Length == 0, "empty UIA bounds");
Check(WindowsReleaseDesktop.LibraryRowCandidates(R(0, 0, double.MaxValue, 100), list, shell).Length == 0, "out-of-domain coordinate");
Check(WindowsReleaseDesktop.LibraryRowCandidates(null, list, shell).Length == 0, "missing row rectangle");
Check(WindowsReleaseDesktop.LibraryRowCandidates([0, 1], list, shell).Length == 0, "incomplete rectangle");
var negative = R(-31.2, -19.6, -11.25, -3.1);
var negativePoints = WindowsReleaseDesktop.LibraryRowCandidates(negative, negative, negative);
Check(negativePoints.Length > 0 && negativePoints[0] < 0 && negativePoints[1] < 0, "physical negative-monitor coordinates");
Console.WriteLine("viora_winui_release_library_hit_guard=passed");

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
