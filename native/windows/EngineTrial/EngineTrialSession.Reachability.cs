// 失联服务器：the stable app's reachability pool. Another saved server that times out,
// can't be connected to or fails to sign in with a gateway error is left out of Home,
// search and aggregation and checked at once; while the checks fail it is checked again after
// 30 s, 1, 2, 5, 10, 20, then every 30 min, and at once when the network changes.
// The rules live in the engine (reachability.rs).
using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal sealed partial class EngineTrialSession
{
    private readonly ServerReachability _reach = new();
    private Timer? _recheckTimer;
    private int _rechecking;
    private int _watchingNetwork;
    private static readonly TimeSpan RecheckTick = TimeSpan.FromSeconds(5);
    private const uint RecheckTimeoutMs = 5000;

    /// <summary>A server left out as unreachable answered again. Raised off the UI thread.</summary>
    public event Action<string>? ServerBack;

    /// <summary>What the offline state was measured for: an edited server starts over.</summary>
    private string ReachTarget(ServerRecord r) => string.Join("\n",
        new[] { r.Kind.ToString(), r.Username, r.ActiveLineId ?? "", Settings.ProxyBase, IdentityFor(r).UserAgent }
            .Concat(r.Lines.Select(l => $"{l.Id}|{l.Url}|{l.Proxied}")));

    // Never the server being browsed: it keeps its own sign-in and error messages.
    private bool Unreachable(string id) => id != ServerId && id != _primaryId && Record(id) is { } r && _reach.Offline(id, ReachTarget(r));

    /// <summary>The server itself didn't answer, as opposed to one item or permission failing. A 5xx
    /// (522 from a CDN, 502/503 from a proxy) counts while signing in; one page answering 5xx doesn't.</summary>
    internal static bool ReachFailure(Exception e, string stage) =>
        e is TimeoutException or EngineException.Timeout or EngineException.Transport
        || e is EngineException.ServerException && stage is "restore" or "login";

    private void Reached(string id, string stage)
    {
        // A failed speed test's one-minute cooldown ends too.
        lock (_probes)
            if (_probes.TryGetValue(id, out var run) && run.OfflineUntil > 0) _probes.Remove(id);
        if (!_reach.ReportSuccess(id)) return;
        AppLog.Write($"operation=reachability stage={stage} outcome=back");
        ServerBack?.Invoke(id);
    }

    private void Unreached(string id, Exception error, string stage)
    {
        // Only the other servers are left out (the stable app's aggregation pool): the one being
        // browsed keeps its own sign-in and error messages.
        if (!ReachFailure(error, stage) || id == ServerId || id == _primaryId || Record(id) is not { } record) return;
        // A page request only raises the suspicion and checks at once (a slow
        // but working server comes straight back); a failed check backs off.
        var check = stage is "recheck" or "probe";
        var target = ReachTarget(record);
        if (check ? _reach.ReportFailure(id, target) : _reach.ReportSuspect(id, target))
            AppLog.Write($"operation=reachability stage={stage} outcome=offline errorCode={error.GetType().Name}");
        StartRechecks();
        if (!check) _ = RecheckDue();
    }

    private void StartRechecks()
    {
        if (Volatile.Read(ref _recheckTimer) is not null) return;
        var timer = new Timer(_ => _ = RecheckDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (Interlocked.CompareExchange(ref _recheckTimer, timer, null) is not null)
        {
            timer.Dispose();
            return;
        }
        timer.Change(RecheckTick, RecheckTick);
        if (Interlocked.Exchange(ref _watchingNetwork, 1) == 0)
            NetworkChange.NetworkAddressChanged += NetworkChanged;
    }

    private void StopRechecks()
    {
        Interlocked.Exchange(ref _recheckTimer, null)?.Dispose();
        if (Interlocked.Exchange(ref _watchingNetwork, 0) == 1)
            NetworkChange.NetworkAddressChanged -= NetworkChanged;
    }

    // Waking up, changing Wi-Fi or connecting a VPN: what was out of reach may be back.
    private void NetworkChanged(object? sender, EventArgs e)
    {
        if (_reach.OfflineIds().Length == 0) return;
        _reach.RecheckAll();
        _ = RecheckDue();
    }

    private long _foregroundCheckAt;

    /// <summary>Runs the checks that are due now (tests).</summary>
    internal Task RecheckNow() => RecheckDue();

    /// <summary>The app came back to the foreground: check every offline server now (at most once a minute).</summary>
    public void RecheckOffline()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _foregroundCheckAt);
        if (now - last < 60_000 && last != 0) return;
        if (_reach.OfflineIds().Length == 0) return;
        if (Interlocked.CompareExchange(ref _foregroundCheckAt, now, last) != last) return;
        _reach.RecheckAll();
        _ = RecheckDue();
    }

    private async Task RecheckDue()
    {
        if (Interlocked.Exchange(ref _rechecking, 1) == 1) return;
        try
        {
            var due = _reach.Due();
            if (due.Length > 0) await Task.WhenAll(due.Select(Recheck));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Write($"operation=reachability stage=recheck outcome=failed errorCode={e.GetType().Name}");
        }
        finally { Volatile.Write(ref _rechecking, 0); }
    }

    private async Task Recheck(string id)
    {
        // Removed or edited since: forget it, the next real request decides.
        if (Record(id) is not { } record || !_reach.Offline(id, ReachTarget(record)))
        {
            _reach.Forget(id);
            return;
        }
        var saved = SavedSession(id);
        var proxy = Settings.ProxyBase;
        var identity = IdentityFor(record);
        async Task<bool> Answers(string? user, string? token)
        {
            try
            {
                var lines = await Task.Run(() => VioraEngineMethods.ProbeLines(
                    new LineProbe(record.Kind, record.Username, record.Lines, proxy, user, token, RecheckTimeoutMs), identity));
                return lines.Any(l => l.LatencyMs is not null);
            }
            catch (EngineException) { return false; }
        }
        // An expired saved sign-in reads as "no line works": the addresses alone then.
        var up = await Answers(saved?.UserId, saved?.Token) || (saved is not null && await Answers(null, null));
        if (up) Reached(id, "recheck");
        else Unreached(id, new TimeoutException(), "recheck");
    }
}
