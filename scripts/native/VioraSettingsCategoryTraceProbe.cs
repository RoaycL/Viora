using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private static class CategoryProbe
    {
        private readonly record struct Entry(long Time, string Phase, int Owner, int Index, int Revision, int A, int B,
            int Flags, int Detail, int ReceiptOrigin);
        private static readonly Entry[] Data = new Entry[256];
        private static int count;
        private static bool hooked;

        private static int Id(object? value) => value is null ? 0 : RuntimeHelpers.GetHashCode(value);

        internal static void Hook(Window window)
        {
            if (hooked) return;
            hooked = true;
            window.Closed += (_, _) =>
            {
                var directory = Path.GetTempPath();
                using var writer = new StreamWriter(Path.Combine(directory, "viora-settings-focus-trace.tsv"));
                for (var i = 0; i < count; i++)
                {
                    var row = Data[i];
                    writer.WriteLine($"CATEGORY_PROBE|{i}|{row.Time}|{row.Phase}|{row.Owner}|{row.Index}|{row.Revision}|{row.A}|{row.B}|{row.Flags}|{row.Detail}|{row.ReceiptOrigin}");
                }
            };
        }

        internal static int Flags(FrameworkElement? target, bool receipt = false) =>
            (target is { IsLoaded: true } ? 1 : 0) | (receipt ? 2 : 0);

        internal static void Note(string phase, object? owner, int index, int revision,
            object? a = null, object? b = null, int flags = 0, int detail = 0, object? receiptOrigin = null)
        {
            if (count >= Data.Length) return;
            Data[count++] = new(Stopwatch.GetTimestamp(), phase, Id(owner), index, revision, Id(a), Id(b),
                flags, detail, Id(receiptOrigin));
        }
    }
}
