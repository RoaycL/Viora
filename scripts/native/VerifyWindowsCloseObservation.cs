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
Console.WriteLine("viora_winui_close_gui_observation_contract=passed");

static void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}
