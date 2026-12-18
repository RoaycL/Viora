// Fixed-category, read-only snapshot for a failed hosted Home chapter observation.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

public static class WindowsHomeFailureState
{
    private const int BudgetMs = 500;
    private const int MaxNodes = 32;
    private const string Unavailable = "status=Unavailable close=Unavailable";

    internal enum Footer
    {
        Unknown, Idle, Opening, OpenedPlayRequested, FileOpenFailed, SourceUnsupported,
        DecodeFailed, PlaybackFailed, CallbackFailed, Ended, Closed, Ambiguous
    }

    private enum CloseControl { Missing, Enabled, Disabled, Ambiguous }

    internal static Footer ClassifyFooter(string text)
    {
        if (text == null || text.Length > 256) return Footer.Unknown;
        switch (text)
        {
            case "选择文件后将使用 Windows 系统解码器播放。": return Footer.Idle;
            case "正在打开视频…": return Footer.Opening;
            case "空格 / K 暂停    ← → 或 J L 跳转    Shift + ← → 60 秒    0–9 定位    Esc 退出":
                return Footer.OpenedPlayRequested;
            case "播放完毕。按 Ctrl + O 重新选择视频。": return Footer.Ended;
            case "已关闭。按 Ctrl + O 重新选择视频。": return Footer.Closed;
        }
        if (text.StartsWith("无法打开文件，请检查文件是否可读及 Windows 媒体组件是否可用。 (0x", StringComparison.Ordinal) ||
            text.StartsWith("没有读取权限，请选择有权访问的文件。 (0x", StringComparison.Ordinal) ||
            text.StartsWith("文件已移动或删除，请重新选择。 (0x", StringComparison.Ordinal))
            return Footer.FileOpenFailed;
        if (text.StartsWith("系统不支持此格式或文件已损坏，请换用 H.264 / AAC 的 MP4。 (", StringComparison.Ordinal))
            return Footer.SourceUnsupported;
        if (text.StartsWith("解码失败，请检查系统解码器或换一个片源。 (", StringComparison.Ordinal))
            return Footer.DecodeFailed;
        if (text.StartsWith("无法读取远程文件，请先复制到本机。 (", StringComparison.Ordinal) ||
            text.StartsWith("播放中断，请检查文件和 Windows 媒体组件。 (", StringComparison.Ordinal))
            return Footer.PlaybackFailed;
        if (text.StartsWith("播放操作失败，请重新打开视频。 (0x", StringComparison.Ordinal))
            return Footer.CallbackFailed;
        return Footer.Unknown;
    }

    public static string Snapshot(IntPtr window, int pid)
    {
        if (!OwnsForeground(window, pid)) return Unavailable;
        var age = Stopwatch.StartNew();
        string result = Unavailable;
        var observer = new Thread(() =>
        {
            try { result = Read(window, pid, age); }
            catch (Exception) { /* An unavailable probe never replaces the chapter failure. */ }
        });
        observer.IsBackground = true;
        observer.SetApartmentState(ApartmentState.MTA); // Never put a slow UIA provider on the input/test thread.
        observer.Start();
        int remaining = BudgetMs - (int)age.ElapsedMilliseconds;
        return remaining > 0 && observer.Join(remaining) && OwnsForeground(window, pid)
            ? result : Unavailable;
    }

    private static string Read(IntPtr window, int pid, Stopwatch age)
    {
        if (!WithinBudget(window, pid, age)) return Unavailable;
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        var expected = new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, pid),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.NameProperty, "关闭视频"))));
        using (cache.Activate())
        {
            var root = AutomationElement.FromHandle(window);
            if (!WithinBudget(window, pid, age)) return Unavailable;
            var nodes = root.FindAll(TreeScope.Descendants, expected);
            if (!WithinBudget(window, pid, age) || nodes.Count > MaxNodes) return Unavailable;
            Footer status = Footer.Unknown;
            CloseControl close = CloseControl.Missing;
            foreach (AutomationElement node in nodes)
            {
                if (node.Cached.ControlType == ControlType.Button)
                {
                    close = close != CloseControl.Missing ? CloseControl.Ambiguous
                        : node.Cached.IsEnabled ? CloseControl.Enabled : CloseControl.Disabled;
                    continue;
                }
                Footer seen = ClassifyFooter(node.Cached.Name);
                if (seen != Footer.Unknown)
                    status = status == Footer.Unknown ? seen : Footer.Ambiguous;
            }
            return WithinBudget(window, pid, age) ? "status=" + status + " close=" + close : Unavailable;
        }
    }

    private static bool WithinBudget(IntPtr window, int pid, Stopwatch age)
    {
        return age.ElapsedMilliseconds < BudgetMs && OwnsForeground(window, pid);
    }

    private static bool OwnsForeground(IntPtr window, int pid)
    {
        int owner;
        return pid > 0 && window != IntPtr.Zero && GetForegroundWindow() == window &&
            GetWindowThreadProcessId(window, out owner) != 0 && owner == pid;
    }

    [DllImport("user32")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
}
