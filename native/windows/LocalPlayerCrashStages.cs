using System;
using System.IO;
using System.Security;
using System.Text;

namespace Viora.WinUI;

// This class is not compiled into ordinary Release or Debug builds. The disposable
// hosted launcher must also opt in for its one exact Library app child.
internal static class LocalPlayerCrashStages
{
    internal enum Stage
    {
        ShellReady, LibraryItemClickEnter, WindowCreateEnter, XamlInitializeEnter,
        XamlInitializeReturn, FirstSurfaceLayoutEnter, FirstSurfaceLayoutReturn,
        WindowCreateReturn, ActivateEnter, ActivateReturn, DispatchAccepted, DispatchRejected,
        LibraryItemClickReturn, DispatchEnter, ChooseFileEnter, StorageFileEnter, StorageFileReturn,
        StartLocalMediaEnter, StartLocalMediaReturn, ChooseFileFailure
    }

    private const int Limit = 32;
    private static FileStream? _output;
    private static int _remaining;
    private static int _thread;

    internal static void Mark(Stage stage)
    {
        try
        {
            if (stage == Stage.ShellReady && _thread == 0)
                Open();
            // All call sites are on the UI thread; no lock, dispatcher post or added task.
            if (_output is null || _remaining <= 0 || _thread != Environment.CurrentManagedThreadId ||
                !Enum.IsDefined(stage))
                return;
            _remaining--;
            _output.Write(Encoding.ASCII.GetBytes(stage + "\n"));
            // Deliver to the running OS rather than leaving evidence in a managed buffer
            // that a native fail fast would discard. No synchronous disk durability needed.
            _output.Flush(flushToDisk: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   ArgumentException or NotSupportedException or SecurityException)
        {
            // Evidence transport is best-effort. Never catch or change errors from the app.
            _remaining = 0;
        }
    }

    private static void Open()
    {
        _thread = Environment.CurrentManagedThreadId;
        if (Environment.GetEnvironmentVariable("VIORA_CI_LOCAL_PLAYER_TRACE") != "1" ||
            Environment.GetEnvironmentVariable("TEMP") is not { } temp || !Path.IsPathFullyQualified(temp) ||
            (OperatingSystem.IsWindows() &&
                (temp.Length < 3 || !char.IsAsciiLetter(temp[0]) || temp[1] != ':' || temp[2] != Path.DirectorySeparatorChar)))
            return;
        const string prefix = "viora-release-ui-";
        var directory = new DirectoryInfo(temp);
        if (directory.Name != "Temp" || !directory.Exists || directory.Parent is not { } parent ||
            !parent.Name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(parent.Name.AsSpan(prefix.Length), "N", out _) ||
            ((directory.Attributes | parent.Attributes) & FileAttributes.ReparsePoint) != 0)
            return;
        string file = Path.Combine(directory.FullName, $"viora-ci-local-player-stages-{Environment.ProcessId}.log");
        _output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 1);
        _remaining = Limit;
    }
}
