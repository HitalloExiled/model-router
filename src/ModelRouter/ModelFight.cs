namespace ModelRouter;

// "Model fighting" is two requests in flight at the same time asking for
// different backend profiles. The router serves one backend at a time, so the
// second request would otherwise wait for the drain (up to 300 s) and force a
// swap (stop + boot + re-prefill) while the other session is streaming. This
// monitor detects the overlap and lets the relay reject the newcomer fast
// (503, like the memory floor) without touching the resident backend.
//
// Detection only counts admitted (non-null profile) requests: a proxy request
// does not pick a model. Same-profile concurrency is allowed (the backend has
// slots for it); a sequential profile change with nothing in flight is a
// normal swap, not a fight. Time is injected so tests never sleep.
public sealed class ModelFight
{
    public sealed record Options(bool Enabled, TimeSpan SwapWindow, int SwapThreshold, TimeSpan EpisodeHold)
    {
        public static Options FromEnvironment()
        {
            static int Int(string name, int fallback)
                => int.TryParse(Environment.GetEnvironmentVariable(name), out int value) && value > 0
                    ? value : fallback;
            return new Options(
                (Environment.GetEnvironmentVariable("MODEL_ROUTER_FIGHT") ?? "1") != "0",
                TimeSpan.FromSeconds(Int("MODEL_ROUTER_FIGHT_SWAP_WINDOW", 600)),
                Int("MODEL_ROUTER_FIGHT_SWAP_THRESHOLD", 3),
                TimeSpan.FromSeconds(Int("MODEL_ROUTER_FIGHT_EPISODE_SEC", 120)));
        }
    }

    public sealed record StartResult(bool Started, string? BlockerProfile, string? BlockerSession, long BlockerRid)
    {
        public static StartResult Allowed { get; } = new(true, null, null, 0);
    }

    public sealed record InFlightView(long Rid, string? Session, string Profile, double AgeSec);
    public sealed record RejectView(DateTime At, long Rid, string? Session, string Profile,
        string Resident, string? ResidentSession, long ResidentRid);
    public sealed record SwapView(DateTime At, string? From, string To, string Kind, int Active,
        double WaitedSec, bool Drained);
    public sealed record ThrashView(bool Active, string? A, string? B, int Swaps, double WindowSec);

    public sealed record Snapshot(
        bool Enabled, bool Fighting, string? Reason, IReadOnlyList<InFlightView> InFlight,
        long ConflictsTotal, int ConflictsLastHour, long RejectsTotal, int RejectsLastHour,
        long SwapsTotal, int SwapsLastHour, long BlockingSwapsTotal, long BusyTotal,
        RejectView? LastReject, SwapView? LastSwap, ThrashView Thrash);

    private sealed record InFlight(long Rid, string? Session, string Profile, DateTime StartedAt);
    private sealed record SwapMark(DateTime At, string From, string To);
    private sealed record PendingSwap(string? From, string To, int Active, DateTime StartedAt);

    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    private readonly object _gate = new();
    private readonly Options _options;
    private readonly Dictionary<long, InFlight> _inFlight = new();
    private readonly List<DateTime> _conflictTimes = new();
    private readonly List<DateTime> _rejectTimes = new();
    private readonly List<DateTime> _swapTimes = new();
    private readonly List<SwapMark> _recentSwaps = new();
    private DateTime? _lastConflictAt;
    private RejectView? _lastReject;
    private SwapView? _lastSwap;
    private PendingSwap? _pendingSwap;
    private bool _thrashActive;
    private string? _thrashA;
    private string? _thrashB;
    private int _thrashSwaps;
    private long _conflictsTotal;
    private long _rejectsTotal;
    private long _swapsTotal;
    private long _blockingSwapsTotal;
    private long _busyTotal;

    public ModelFight() : this(Options.FromEnvironment())
    {
    }

    public ModelFight(Options options) => _options = options;

    // Atomic: of two concurrent requests for different profiles exactly one is
    // started and the other gets the incumbent back. A rejected request is not
    // registered (nothing to finish).
    public StartResult TryStart(long rid, string? session, string? profile, DateTime now)
    {
        if (!_options.Enabled || string.IsNullOrEmpty(profile))
            return StartResult.Allowed;
        lock (_gate)
        {
            foreach (var other in _inFlight.Values)
            {
                if (other.Profile == profile) continue;
                bool newEpisode = _lastConflictAt is not { } last
                    || now - last > _options.EpisodeHold;
                _lastConflictAt = now;
                _conflictsTotal++;
                _rejectsTotal++;
                AddRecent(_conflictTimes, now);
                AddRecent(_rejectTimes, now);
                _lastReject = new RejectView(now, rid, session, profile,
                    other.Profile, other.Session, other.Rid);
                // One line per episode: a retrying client would otherwise flood
                // the journal every 30 s while the fight lasts.
                if (newEpisode)
                    Log($"reject rid={rid} session={session ?? "-"} profile={profile} "
                        + $"resident={other.Profile} resident_session={other.Session ?? "-"} "
                        + $"resident_rid={other.Rid}");
                return new StartResult(false, other.Profile, other.Session, other.Rid);
            }
            _inFlight[rid] = new InFlight(rid, session, profile, now);
            return StartResult.Allowed;
        }
    }

    public void Finish(long rid)
    {
        if (!_options.Enabled) return;
        lock (_gate) _inFlight.Remove(rid);
    }

    // Called by the backend manager only for a real profile change (from != to;
    // a same-profile mmproj upgrade is out of scope). active is the in-flight
    // count at swap time: with enforcement it is normally zero, since the
    // conflicting request never gets past TryStart.
    public void SwapStarting(string? from, string to, int active, DateTime now)
    {
        if (!_options.Enabled) return;
        lock (_gate)
        {
            _swapsTotal++;
            AddRecent(_swapTimes, now);
            if (active > 0) _blockingSwapsTotal++;
            _pendingSwap = new PendingSwap(from, to, active, now);
            if (from is not null && from != to)
            {
                _recentSwaps.Add(new SwapMark(now, from, to));
                _recentSwaps.RemoveAll(mark => now - mark.At > _options.SwapWindow);
                EvaluateThrash(now, log: true);
            }
            if (active > 0)
                Log($"blocking swap {from ?? "-"} -> {to} active={active}");
        }
    }

    public void SwapFinished(string? from, string to, bool drained, double waitedSec, DateTime now)
    {
        if (!_options.Enabled) return;
        lock (_gate)
        {
            _lastSwap = new SwapView(now, from, to, Kind(from, to), _pendingSwap?.Active ?? 0,
                Math.Round(waitedSec, 1), drained);
            _pendingSwap = null;
        }
    }

    public void Busy()
    {
        if (!_options.Enabled) return;
        lock (_gate) _busyTotal++;
    }

    public Snapshot GetSnapshot(DateTime now)
    {
        lock (_gate)
        {
            Prune(_conflictTimes, now);
            Prune(_rejectTimes, now);
            Prune(_swapTimes, now);
            _recentSwaps.RemoveAll(mark => now - mark.At > _options.SwapWindow);
            EvaluateThrash(now, log: false);
            var flying = _inFlight.Values
                .OrderBy(x => x.StartedAt)
                .Select(x => new InFlightView(x.Rid, x.Session, x.Profile,
                    Math.Round(Math.Max(0, (now - x.StartedAt).TotalSeconds), 1)))
                .ToList();
            bool recent = _lastConflictAt is { } last && now - last <= _options.EpisodeHold;
            bool fighting = _options.Enabled && (recent || _thrashActive);
            string? reason = !fighting ? null : _thrashActive ? "thrash" : "overlap";
            return new Snapshot(_options.Enabled, fighting, reason, flying,
                _conflictsTotal, _conflictTimes.Count, _rejectsTotal, _rejectTimes.Count,
                _swapsTotal, _swapTimes.Count, _blockingSwapsTotal, _busyTotal,
                _lastReject, _lastSwap,
                new ThrashView(_thrashActive, _thrashA, _thrashB, _thrashSwaps,
                    _options.SwapWindow.TotalSeconds));
        }
    }

    private static void AddRecent(List<DateTime> times, DateTime now)
    {
        Prune(times, now);
        times.Add(now);
    }

    private static void Prune(List<DateTime> times, DateTime now)
        => times.RemoveAll(t => now - t > OneHour);

    private void EvaluateThrash(DateTime now, bool log)
    {
        int best = 0;
        string? a = null;
        string? b = null;
        foreach (var group in _recentSwaps.GroupBy(mark => PairKey(mark.From, mark.To)))
        {
            int count = group.Count();
            if (count <= best) continue;
            best = count;
            var first = group.First();
            a = first.From;
            b = first.To;
        }
        if (best >= _options.SwapThreshold)
        {
            _thrashSwaps = best;
            _thrashA = a;
            _thrashB = b;
            if (!_thrashActive)
            {
                _thrashActive = true;
                if (log)
                    Log($"thrash: {best} swaps between {a} and {b} "
                        + $"in {_options.SwapWindow.TotalSeconds:F0}s");
            }
            return;
        }
        if (!_thrashActive) return;
        _thrashActive = false;
        _thrashA = null;
        _thrashB = null;
        _thrashSwaps = 0;
    }

    private static string PairKey(string a, string b)
        => string.CompareOrdinal(a, b) <= 0 ? a + "\n" + b : b + "\n" + a;

    private static string Kind(string? from, string to)
    {
        if (from is null || from == to) return "switch";
        if (Engines.Plan(from).Effective != Engines.Plan(to).Effective) return "engine";
        return Profiles.Family(from) == Profiles.Family(to) ? "tier" : "family";
    }

    private static void Log(string msg)
        => Console.WriteLine($"[router {DateTime.Now:HH:mm:ss}] [model-fight] {msg}");
}