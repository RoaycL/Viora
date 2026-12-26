namespace Viora.WinUI;

internal enum ShellDestination { Stay, Rail, Content, Parent, Home, Previous, Next }

// The Windows rail is a temporary focus scope, not a page in the Back stack.
// See lib/app/app.dart:_handleBack and lib/ui/focus/shell_focus.dart.
internal static class ShellNavigation
{
    public static ShellDestination Back(ShellPage page, bool onRail, bool inChild, bool repeated)
    {
        if (repeated) return ShellDestination.Stay;
        if (onRail) return ShellDestination.Content;
        if (inChild) return ShellDestination.Parent;
        return page == ShellPage.Home ? ShellDestination.Stay : ShellDestination.Home;
    }

    public static ShellDestination Horizontal(int index, int count, bool left)
    {
        if (index < 0 || index >= count) return ShellDestination.Stay;
        if (left) return index == 0 ? ShellDestination.Rail : ShellDestination.Previous;
        return index == count - 1 ? ShellDestination.Stay : ShellDestination.Next;
    }
}
