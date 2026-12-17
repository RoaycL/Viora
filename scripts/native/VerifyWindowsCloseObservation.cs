#:include WindowsReleaseDesktop.cs
#:property PublishAot=false

using System;

// Pure evidence contract. Never opens a real process, window, thread or job.
Check(WindowsReleaseDesktop.MatchesCloseGuiThread(42, 31, 42, 31, 42), "same HWND/thread/process");
Check(!WindowsReleaseDesktop.MatchesCloseGuiThread(0, 31, 0, 31, 0), "invalid process");
Check(!WindowsReleaseDesktop.MatchesCloseGuiThread(42, 0, 42, 0, 42), "invalid thread");
Check(!WindowsReleaseDesktop.MatchesCloseGuiThread(42, 31, 43, 31, 42), "foreign opened thread");
Check(!WindowsReleaseDesktop.MatchesCloseGuiThread(42, 31, 42, 33, 42), "reused HWND with other thread");
Check(!WindowsReleaseDesktop.MatchesCloseGuiThread(42, 31, 42, 31, 43), "reused HWND with other process");
Check(!WindowsReleaseDesktop.MatchesCloseGuiThread(42, 31, 0, 0, 0), "vanished HWND");
Check(WindowsReleaseDesktop.ClassifyCloseGuiWait(0) == "exited", "signaled GUI thread");
Check(WindowsReleaseDesktop.ClassifyCloseGuiWait(258) == "still-running", "unsignaled GUI thread");
Check(WindowsReleaseDesktop.ClassifyCloseGuiWait(uint.MaxValue) == "unavailable:thread-wait-failed", "failed sample");
Check(WindowsReleaseDesktop.ClassifyCloseGuiWait(128) == "unavailable:unexpected-thread-wait", "not a thread signal");
Check(WindowsReleaseDesktop.ClassifyCloseWindow("WinUIDesktopWin32WindowClass") == WindowsReleaseDesktop.CloseWindowKind.Shell, "known WinUI class");
Check(WindowsReleaseDesktop.ClassifyCloseWindow("#32770") == WindowsReleaseDesktop.CloseWindowKind.Dialog, "known dialog class");
Check(WindowsReleaseDesktop.ClassifyCloseWindow("OleDdeWndClass") == WindowsReleaseDesktop.CloseWindowKind.Ole, "known OLE class");
Check(WindowsReleaseDesktop.ClassifyCloseWindow(null) == WindowsReleaseDesktop.CloseWindowKind.Unknown, "failed class query");
var windows = new WindowsReleaseDesktop.CloseWindowSummary();
Check(windows.Describe("none-reported") == "none-reported:shown=0,hidden=0,shell=0,dialog=0,ole=0,other=0,unknown=0",
    "no thread windows reported, not proof of desktop emptiness");
windows.Add(true, WindowsReleaseDesktop.CloseWindowKind.Shell);
windows.Add(false, WindowsReleaseDesktop.CloseWindowKind.Ole);
windows.Add(false, WindowsReleaseDesktop.CloseWindowKind.Dialog);
windows.Add(false, WindowsReleaseDesktop.ClassifyCloseWindow("synthetic private class"));
windows.Add(true, WindowsReleaseDesktop.ClassifyCloseWindow(null));
Check(windows.Describe("sampled") == "sampled:shown=2,hidden=3,shell=1,dialog=1,ole=1,other=1,unknown=1",
    "only fixed bins; no raw classes");
for (int i = 0; i < 12; i++) windows.Add(true, WindowsReleaseDesktop.CloseWindowKind.Dialog);
Check(windows.Describe("capped") == "capped:shown=5,hidden=3,shell=1,dialog=4,ole=1,other=1,unknown=1",
    "sample size and output remain bounded");
Console.WriteLine("viora_winui_close_gui_observation_contract=passed");

static void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}
