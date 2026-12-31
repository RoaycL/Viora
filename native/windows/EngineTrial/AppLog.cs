// The export ring and local JSON lines share the same privacy boundary. Rust may
// append arbitrary transport errors after its status fields. Do not persist them.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal static class AppLog
{
    private static readonly Queue<string> Lines = new();
    private static RollingLog? _file;
    private static Timer? _timer;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static string? _page;

    public static void Start(string directory)
    {
        lock (Lines)
        {
            if (_file is not null) return;
            _file = new RollingLog(directory);
            _timer = new Timer(_ => Sample("periodic"), null, Interval, Interval);
        }
        Record("start", new
        {
            version = typeof(AppLog).Assembly.GetName().Version?.ToString(),
            build = typeof(AppLog).Module.ModuleVersionId, os = Environment.OSVersion.Version.ToString()
        });
        Sample("start");
    }

    public static void Stop()
    {
        lock (Lines)
        {
            if (_file is null) return;
            _timer?.Dispose();
            _timer = null;
            Record("exit", new { elapsedMs = Environment.TickCount64 - Began });
            _file = null;
        }
    }

    private static readonly long Began = Environment.TickCount64;

    // Only a class name / enum, never a title, account, file path or query.
    public static void Page(string page)
    {
        Volatile.Write(ref _page, page);
        Record("navigation", new { page });
    }

    // The current-process pseudo-handle never needs opening or closing.
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessHandleCount(nint process, out int count);

    [DllImport("user32.dll")]
    private static extern int GetGuiResources(nint process, uint flags);

    private static int? LiveHandles() =>
        OperatingSystem.IsWindows() && GetProcessHandleCount(-1, out var n) ? n : null;

    // Sampling must neither keep the store alive nor wait on a writer.
    private static WeakReference<Store>? _store;
    private static int _syncs;

    public static void Observe(Store store)
    {
        Volatile.Write(ref _store, new WeakReference<Store>(store));
        Sample("store_open");
    }

    private static object? Sqlite()
    {
        if (Volatile.Read(ref _store) is not { } reference || !reference.TryGetTarget(out var store)) return null;
        try
        {
            var m = store.SqliteMemory();
            return new
            {
                usedBytes = m.UsedBytes, peakBytes = m.PeakBytes, busy = m.Busy,
                cacheBytes = m.CacheBytes, schemaBytes = m.SchemaBytes, statementBytes = m.StatementBytes,
                cacheHits = m.CacheHits, cacheMisses = m.CacheMisses
            };
        }
        catch (ObjectDisposedException) { return null; }
        catch (Exception e) { return new { errorCode = e.GetType().Name }; }
    }

    public static void Syncing(bool started)
    {
        Interlocked.Add(ref _syncs, started ? 1 : -1);
        Sample(started ? "sync_begin" : "sync_end");
    }

    public static void Sample(string stage, string? syncId = null)
    {
        try
        {
            var before = LiveHandles();
            long workingSet, privateBytes, cpuMs;
            int threads, handles;
            using (var process = Process.GetCurrentProcess())
            {
                workingSet = process.WorkingSet64;
                privateBytes = process.PrivateMemorySize64;
                cpuMs = (long)process.TotalProcessorTime.TotalMilliseconds;
                handles = before ?? process.HandleCount;
                var wrappers = process.Threads;
                threads = wrappers.Count;
                foreach (ProcessThread thread in wrappers) thread.Dispose();
            }
            // This difference can include work on other threads too. Sustained growth
            // between samples is distinct from a spike while gathering the counters.
            var sampleHandleDelta = LiveHandles() - before;
            var heap = GC.GetGCMemoryInfo();
            Record("resources", new
            {
                stage, workingSet, privateBytes, syncId, activeSyncs = Volatile.Read(ref _syncs), sqlite = Sqlite(),
                managedBytes = GC.GetTotalMemory(false), heapBytes = heap.HeapSizeBytes,
                gcCommitted = heap.TotalCommittedBytes, gen2 = GC.CollectionCount(2),
                threads, handles, cpuMs, sampleHandleDelta,
                gdiObjects = OperatingSystem.IsWindows() ? GetGuiResources(-1, 0) : (int?)null,
                userObjects = OperatingSystem.IsWindows() ? GetGuiResources(-1, 1) : (int?)null,
#if VIORA_ENGINE
                artwork = MediaArt.Statistics,
#endif
            });
        }
        catch (Exception e) { Write($"operation=resources outcome=failed errorCode={e.GetType().Name}"); }
    }

    private static long _nextTrace;

    // Capture the managed call site before WinRT can wrap it. A first-chance
    // failure can be handled by XAML, so keep it separate from crash evidence.
    public static void XamlFailure(Exception error)
    {
        var now = Environment.TickCount64;
        var next = Interlocked.Read(ref _nextTrace);
        if (now >= next && Interlocked.CompareExchange(ref _nextTrace, now + 10000, next) == next)
            Fault("FirstChance", error);
    }

    public static void Fault(string source, Exception? error)
    {
        // Messages and source paths can contain credentials or personal data.
        // Log inner HRESULTs as well (e.g. a COM failure wrapped by XAML).
        try
        {
            var causes = new List<object>();
            for (var e = error; e is not null && causes.Count < 8; e = e.InnerException)
                causes.Add(new { type = e.GetType().FullName, hresult = $"0x{e.HResult:X8}", stack = new StackTrace(e, false).ToString() });
            // At first chance the exception itself often knows only the WinRT
            // throw helper. Sample the live call chain before unwinding, without
            // the source paths that Environment.StackTrace may include.
            var callerStack = source == "FirstChance" ? new StackTrace(1, false).ToString() : null;
            Record("exception", new { source, causes, callerStack });
        }
        catch (Exception) { /* Preserve the original exception even during shutdown. */ }
    }

    public static void Write(string line) => Record("app", new { message = line });

    private static void Record(string kind, object data)
    {
        try
        {
            var utc = DateTime.UtcNow;
            var line = JsonSerializer.Serialize(new
            {
                utc, pid = Environment.ProcessId, thread = Environment.CurrentManagedThreadId,
                elapsedMs = Environment.TickCount64 - Began, page = Volatile.Read(ref _page), kind, data
            });
            lock (Lines)
            {
                Lines.Enqueue(line);
                if (Lines.Count > 4000) Lines.Dequeue();
                _file?.Append(utc, line);
            }
        }
        catch (Exception e) { Debug.WriteLine($"Viora log unavailable: {e.GetType().Name}"); }
    }

    public static string Text(string head)
    {
        lock (Lines) return head + Environment.NewLine + string.Join(Environment.NewLine, Lines) + Environment.NewLine;
    }

    internal sealed class Sink : EngineLogger
    {
        public void Log(Level level, string message)
        {
            if (level == Level.Debug) return;
            var fields = new Dictionary<string, string> { ["level"] = level.ToString() };
            if (message.StartsWith("emby Items ", StringComparison.Ordinal) || message.StartsWith("jellyfin Items ", StringComparison.Ordinal))
            {
                fields["operation"] = "library_items";
                var end = message.IndexOf(' ');
                fields["provider"] = message[..end];
                message = message[(end + " Items ".Length)..];
            }
            // Map the two fixed fnOS routes to labels. Never log arbitrary paths.
            else if (message.StartsWith("provider=fnos operation=/item/list ", StringComparison.Ordinal))
                fields["operation"] = "library_items";
            else if (message.StartsWith("provider=fnos operation=/favorite/list ", StringComparison.Ordinal))
                fields["operation"] = "favorites";
            else if (!message.StartsWith("provider=plex stage=", StringComparison.Ordinal) &&
                     !message.StartsWith("operation=", StringComparison.Ordinal)) return;

            foreach (var word in message.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = word.IndexOf('=');
                if (equals < 1) break;
                var key = word[..equals];
                var value = word[(equals + 1)..];
                if (value.Length is 0 or > 64) continue;
                // Update verification formats its optional byte count as Some(n).
                if (key == "expected" && value.StartsWith("Some(", StringComparison.Ordinal) && value.EndsWith(')'))
                    value = value[5..^1];
                var allowed = key switch
                {
                    "sessionId" => value.Length == 16 && value.All(char.IsAsciiHexDigit) && fields.GetValueOrDefault("operation") == "playback",
                    "mode" => value is "Auto" or "Upload" or "Download",
                    "retry" => value is "true" or "false" or "proxy",
                    "snapshotBytes" or "page" or "pages" or "attempt" or "serverIndex" or "received" or "hop" or "expected" =>
                        (key == "expected" && value is "-1" or "None") ||
                        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _),
                    "operation" or "provider" or "stage" or "outcome" or "errorCode" or "elapsedMs" or "status" or "method"
                        or "syncId" or "full" or "titles" or "writtenRows" or "deletedRows" or "walBytes" or "remainingBytes" or "frames" or "copied"
                        or "offset" or "total" or "count" or "limit" or "max" or "reason" =>
                        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'),
                    _ => false
                };
                if (allowed) fields.TryAdd(key, value);
                if (word == "outcome=error") break; // Download errors append free-form text.
            }
            Record("engine", fields);
            if (fields.GetValueOrDefault("operation") == "sync_index" &&
                fields.GetValueOrDefault("stage") == "page" && fields.TryGetValue("syncId", out var id))
                Sample("sync_page", id);
        }
    }

    public static void Listen() => VioraEngineMethods.SetLogger(new Sink());
}

// Serialized by AppLog. Close each append so an abrupt process exit does not
// lose buffered diagnostics, and support opening the log while Viora is running.
internal sealed class RollingLog(string directory, long maxBytes = 2 * 1024 * 1024)
{
    private string? _day;
    private string? _path;
    private long _bytes;

    public void Append(DateTime utc, string line)
    {
        var day = utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var bytes = Encoding.UTF8.GetByteCount(line) + 1;
        if (_day != day || _path is null || _bytes + bytes > maxBytes)
        {
            var dir = Directory.CreateDirectory(directory);
            var logs = dir.GetFiles("viora-????????-???.log")
                .Where(f => f.Name.Length == 22 && f.Name.AsSpan(6, 8).IndexOfAnyExceptInRange('0', '9') < 0 && f.Name.AsSpan(15, 3).IndexOfAnyExceptInRange('0', '9') < 0)
                .OrderByDescending(f => f.Name, StringComparer.Ordinal).ToArray();
            var prefix = $"viora-{day}-";
            var last = logs.FirstOrDefault(f => f.Name.StartsWith(prefix, StringComparison.Ordinal));
            var part = last is null ? 0 : int.Parse(last.Name.AsSpan(15, 3), CultureInfo.InvariantCulture);
            var reuse = last is not null && last.Length + bytes <= maxBytes;
            if (last is not null && !reuse) part++;
            _path = Path.Combine(directory, $"{prefix}{part:D3}.log");
            _bytes = reuse ? last!.Length : 0;
            _day = day;
            foreach (var old in logs.Skip(reuse ? 5 : 4))
            {
                try { old.Delete(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        File.AppendAllText(_path, line + "\n");
        _bytes += bytes;
    }
}
