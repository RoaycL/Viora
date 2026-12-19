// Failure-only read of the exact owned fixture HWND. No decoder hooks or input.
using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

public static class WindowsLibraryBlueFailure
{
    private const int BudgetMs = 700;
    private const int MaxNodes = 48;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] private static extern bool GetClientRect(IntPtr window, out NativeRect rect);

    private static bool Owned(IntPtr window, int pid)
    {
        int owner;
        return pid > 0 && window != IntPtr.Zero && GetForegroundWindow() == window &&
            GetWindowThreadProcessId(window, out owner) != 0 && owner == pid && IsWindowVisible(window);
    }

    public static string Snapshot(IntPtr window, int pid)
    {
        if (!Owned(window,pid)) return "owned_foreground=no";
        NativeRect rect;
        string client = GetClientRect(window,out rect) ?
            (rect.Right-rect.Left).ToString(CultureInfo.InvariantCulture) + "x" +
            (rect.Bottom-rect.Top).ToString(CultureInfo.InvariantCulture) : "unavailable";
        string prefix="owned_foreground=yes client=" + client + " ";
        var age=Stopwatch.StartNew();
        string result="uia=unavailable";
        var observer=new Thread(() =>
        {
            try { result=Read(window,pid,age); } catch (Exception) { /* Preserve black-frame failure. */ }
        });
        observer.IsBackground=true;
        observer.SetApartmentState(ApartmentState.MTA);
        observer.Start();
        int remaining=BudgetMs-(int)age.ElapsedMilliseconds;
        return prefix + (remaining>0 && observer.Join(remaining) && Owned(window,pid) ? result : "uia=unavailable");
    }

    private static bool Active(IntPtr window,int pid,Stopwatch age) =>
        age.ElapsedMilliseconds<BudgetMs && Owned(window,pid);

    private static Condition Id(string value) => new PropertyCondition(AutomationElement.AutomationIdProperty,value);

    private static string Read(IntPtr window,int pid,Stopwatch age)
    {
        if (!Active(window,pid,age)) return "uia=unavailable";
        var root=AutomationElement.FromHandle(window);
        if (root.Current.ProcessId!=pid || !Active(window,pid,age)) return "uia=unavailable";
        var catalog=new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty,pid),
            new OrCondition(Id("VioraCloseVideo"),Id("VioraLocalPlay"),Id("VioraLocalTimeline"),
                new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Text),
                new PropertyCondition(AutomationElement.NameProperty,"\u672c\u5730\u89c6\u9891")));
        var nodes=root.FindAll(TreeScope.Descendants,catalog);
        if (nodes.Count>MaxNodes || !Active(window,pid,age)) return "uia=unavailable";
        string close="missing", play="missing", media="missing", timeline="missing";
        var footer=WindowsHomeFailureState.Footer.Unknown;
        string code="none";
        foreach (AutomationElement node in nodes)
        {
            if (!Active(window,pid,age)) return "uia=unavailable";
            var info=node.Current;
            if (info.ProcessId!=pid) return "uia=unavailable";
            string state=info.IsOffscreen ? "offscreen" : info.IsEnabled ? "enabled" : "disabled";
            switch (info.AutomationId)
            {
                case "VioraCloseVideo": close=close=="missing" ? state : "ambiguous"; continue;
                case "VioraLocalPlay":
                    string displayed=info.Name=="\u6682\u505c" ? "pause" :
                        info.Name=="\u64ad\u653e" ? "play" : "other";
                    play=play=="missing" ? state + ":" + displayed : "ambiguous";
                    continue;
                case "VioraLocalTimeline":
                    if (timeline!="missing") { timeline="ambiguous"; continue; }
                    timeline=state;
                    object raw;
                    if (node.TryGetCurrentPattern(RangeValuePattern.Pattern,out raw))
                    {
                        var current=((RangeValuePattern)raw).Current;
                        timeline += ":" + Millis(current.Value) + "/" + Millis(current.Maximum);
                    }
                    continue;
            }
            if (info.Name=="\u672c\u5730\u89c6\u9891") { media=media=="missing" ? state : "ambiguous"; continue; }
            if (info.ControlType!=ControlType.Text) continue;
            var found=WindowsHomeFailureState.ClassifyFooter(info.Name);
            if (found==WindowsHomeFailureState.Footer.Unknown) continue;
            if (footer!=WindowsHomeFailureState.Footer.Unknown)
            {
                footer=WindowsHomeFailureState.Footer.Ambiguous;
                code="none";
                continue;
            }
            footer=found;
            Match hex=Regex.Match(info.Name ?? "",@"0x[0-9a-fA-F]{8}(?![0-9a-fA-F])");
            if (hex.Success) code=hex.Value;
        }
        return Active(window,pid,age) ? "footer=" + footer + " code=" + code + " close=" + close +
            " transport=" + play + " timeline_ms=" + timeline + " media=" + media : "uia=unavailable";
    }

    private static string Millis(double value) => double.IsNaN(value) || double.IsInfinity(value) || value<0 || value>15000
        ? "out-of-fixture" : ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
}
