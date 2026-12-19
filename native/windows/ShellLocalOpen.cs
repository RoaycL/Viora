using System;
using System.Threading.Tasks;

namespace Viora.WinUI;

internal static class ShellLocalOpen
{
    // Home opens a picker only for an idle player. Explicit Library/History
    // selections can replace current media, but not while another open is pending.
    public static Task DispatchAsync(bool canChoose, bool hasMedia, bool explicitSelection, Func<Task> choose) =>
        canChoose && (!hasMedia || explicitSelection) ? choose() : Task.CompletedTask;
}
