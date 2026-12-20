using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ModelRouter.Configuration;

namespace ModelRouter;

// Ok: the requested tier is serving. Busy: the running tier is still streaming
// and the drain timed out (503, retry). Failed: the backend did not start.
public enum BeginStatus
{
    Ok,
    Busy,
    // Host MemAvailable is below MemoryGuard.FloorMib: the request is refused
    // (and an idle backend unloaded) so the host never runs out of memory.
    LowMemory,
    Failed,
}

// Manages the single resident backend (llama.cpp GGUF or Bonsai). Mirrors
// python: state dict + lock, backend_containers / healthy / stop /
// launch_command / start_backend / ensure_backend / idle_watch / adopt, plus
// slot persistence and the prefill admission gate.
//
// Lock model: the relay (BeginAsync/EndAsync) holds `Lock` while it does
// ensure + active accounting. The idle watcher holds it while deciding to
// unload. The low-level backend ops (Ensure/Stop/Start) assume `Lock` is
// already held and only mutate state / fire docker+process.
public sealed class BackendManager : IAsyncDisposable
{
    // ---- configuration (env, same defaults as python) ----

    // Persistent layout (data root, cache, models, logs). Model id handling and
    // the checkout are separate concerns: see RouterPaths.InstallDir.
    public static readonly RouterPaths Layout = RouterPaths.FromEnvironment(AppContext.BaseDirectory);

    // Launchers are grouped by engine: launchers/<engine>/<family>.sh. The
    // engine is part of the path so the process pick is explicit and the
    // strata launcher can never be confused with a family launcher. The unit
    // sets the SERVE_SH env vars explicitly; these are the local-run defaults.
    private static string LauncherPath(string engine, string name)
        => Path.Combine(Layout.InstallDir, "launchers", engine, name);

    public static readonly string Qwen38Serve = Environment.GetEnvironmentVariable(
        "MODEL_ROUTER_QWEN38_SERVE_SH")
        ?? LauncherPath("llama.cpp", "serve.sh");
    public static readonly string BonsaiServe = Environment.GetEnvironmentVariable(
        "MODEL_ROUTER_BONSAI_SERVE_SH")
        ?? LauncherPath("prism", "serve.sh");
    public static readonly string Qwen4Serve = Environment.GetEnvironmentVariable(
        "MODEL_ROUTER_QWEN4_SERVE_SH")
        ?? LauncherPath("llama.cpp", "serve.sh");
    // Same script as qwen3.8/qwen4; a separate env lets a deployment point the
    // Muse family elsewhere without moving the others.
    public static readonly string MuseServe = Environment.GetEnvironmentVariable(
        "MODEL_ROUTER_MUSE_SERVE_SH")
        ?? LauncherPath("llama.cpp", "serve.sh");
    public static readonly string StrataServe = Environment.GetEnvironmentVariable(
        "MODEL_ROUTER_STRATA_SERVE_SH")
        ?? LauncherPath("strata", "serve.sh");
    // One pin for the whole llama.cpp engine (qwen3.8 + qwen4 + muse-glimmer):
    // b13537 (revision 3e09b633), the first build whose libmtmd knows
    // muse-glimmer-1.5. Pinned by digest because per-build server-cuda-bXXXX
    // tags stopped at b12429 and the mutable tag moves on every upstream
    // build. The 2026-12-20 A/B measured no qwen4/qwen3.8 regression (decode
    // +5%/+3%, prefill equal, VRAM equal or lower). Rollback: server-cuda-b12973.
    public static readonly string LlamaCppImage = Environment.GetEnvironmentVariable(
        "MODEL_ROUTER_LLAMACPP_IMAGE") ?? Profiles.DefaultLlamaCppImage;
    public static readonly string PrismImage = Environment.GetEnvironmentVariable(
        "MODEL_ROUTER_PRISM_IMAGE") ?? Profiles.DefaultPrismImage;
    // The launcher reads the same env with the same default, so the container
    // image matches this list exactly.
    public static readonly string StrataImage = Environment.GetEnvironmentVariable(
        "MODEL_ROUTER_STRATA_IMAGE") ?? Profiles.DefaultStrataImage;

    public static readonly int RouterPort =
        int.Parse(Environment.GetEnvironmentVariable("MODEL_ROUTER_PORT") ?? "18090");
    public static readonly int BackendPort =
        int.Parse(Environment.GetEnvironmentVariable("MODEL_ROUTER_BACKEND_PORT") ?? "8080");
    public static readonly int IdleSec =
        int.Parse(Environment.GetEnvironmentVariable("MODEL_ROUTER_IDLE_SEC") ?? "21600");
    public static readonly int BootTimeout = 420;
    // Stopping the backend aborts every stream still reading from it, so a
    // tier change drains first. On timeout the request fails with 503 and the
    // resident tier stays untouched.
    public static readonly double DrainTimeoutSec = double.Parse(
        Environment.GetEnvironmentVariable("MODEL_ROUTER_DRAIN_TIMEOUT") ?? "300");

    // Logs live under <data>/logs (NOT /tmp): the router may run in a mount
    // namespace with a private /tmp, which would hide the log.
    public static readonly string LogDir = Layout.LogDir;
    public static readonly string BootLog = Path.Combine(LogDir, "backend-boot.log");
    private static readonly string[] BackendImages =
        { LlamaCppImage, PrismImage, StrataImage };
    // docker commands are constant: keep them as static readonly arrays
    // instead of allocating a new one at every call (CA1861). RunAsync only
    // reads them (cmd[0] and cmd.Skip(1)), so sharing is safe.
    private static readonly string[] DockerPsArgs = { "docker", "ps", "--format", "{{.ID}}" };
    private static readonly string[] DockerRmForceArgs = { "docker", "rm", "-f" };
    private static readonly string[] DockerStopArgs = { "docker", "stop" };

    // ---- slot persistence ----
    public static readonly string SlotDir = Layout.SlotDir;
    // Each engine keeps its dumps where its server reads them: llama.cpp gets
    // the dir through the launcher env, Strata through --slot-save-path
    // (launchers/strata/serve.sh mounts /data/Strata-data/slots there).
    public static string SlotDirFor(string? engine) =>
        engine == Engines.Strata
            ? Path.Combine(Layout.StrataDir, "Strata-data", "slots")
            : SlotDir;
    // Strata saves/restores only at parallel=1: with batch slots the server
    // answers 501 (requests do not hold the FIFO and share the engine's
    // control lines) and the slot API only addresses slot 0.
    private static bool SlotPersistencePossible(string engine, string profile) =>
        engine != Engines.Strata
        || (Profiles.Slots.TryGetValue(profile, out int n) && n == 1);
    // Restore outcome per boot, on disk (never mixed with the launcher's boot
    // log) and in /health: a failed restore must not be silent again.
    public static readonly string SlotLog = Path.Combine(LogDir, "slot-restore.log");
    private static readonly bool slotPersist = EnvironmentFlag("MODEL_ROUTER_SLOT_PERSIST", "1");
    private static readonly int slotDiskMib =
        int.Parse(Environment.GetEnvironmentVariable("MODEL_ROUTER_SLOT_DISK_MIB") ?? "32768");
    private static readonly int slotIoTimeout =
        int.Parse(Environment.GetEnvironmentVariable("MODEL_ROUTER_SLOT_IO_TIMEOUT") ?? "300");
    // Slot dumps are keyed by boot geometry, not weights file: ask the launcher
    // for its --slot-key once per (profile, mmproj) and reuse it.
    private readonly ConcurrentDictionary<(string Profile, bool Mmproj, string Engine), string> _slotKeys = new();

    // ---- prefill admission gate ----
    private static readonly bool prefillGate = EnvironmentFlag("MODEL_ROUTER_PREFILL_GATE", "1");
    private static readonly bool prefillGateEnforce = EnvironmentFlag("MODEL_ROUTER_PREFILL_GATE_ENFORCE", "1");
    private static readonly double prefillGateTimeout =
        double.Parse(Environment.GetEnvironmentVariable("MODEL_ROUTER_PREFILL_GATE_TIMEOUT") ?? "10");
    private static readonly double prefillGatePoll =
        double.Parse(Environment.GetEnvironmentVariable("MODEL_ROUTER_PREFILL_GATE_POLL") ?? "0.5");
    private static readonly bool prefillGateCold = EnvironmentFlag("MODEL_ROUTER_PREFILL_GATE_COLD", "0");
    private static readonly int prefillGateColdMin =
        int.Parse(Environment.GetEnvironmentVariable("MODEL_ROUTER_PREFILL_GATE_COLD_MIN") ?? "8192");
    private static readonly bool prefillGateDiag = EnvironmentFlag("MODEL_ROUTER_PREFILL_GATE_DIAG", "1");
    private static readonly bool prefillGateDiagVerbose = EnvironmentFlag("MODEL_ROUTER_PREFILL_GATE_DIAG_VERBOSE", "0");

    private static bool EnvironmentFlag(string name, string def)
        => (Environment.GetEnvironmentVariable(name) ?? def) != "0";

    // ---- state (mirrors python `state` + `lock`) ----
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _profile;
    private bool _profileMmproj;
    // Effective engine of the resident backend (null while idle). The requested
    // engine is global (Engines.Requested); the effective one can differ after
    // a boot falls back to the family's native engine.
    private string? _engine;
    private string? _engineFallback;
    // Model key -> reason the requested engine fell back in this process. The
    // resident backend remembers only its own reason (_engineFallback); the
    // map keeps a fallback from thrashing between engines on later turns.
    private readonly ConcurrentDictionary<string, string> _fallbackByModel = new(StringComparer.Ordinal);
    // 1 when this process only adopted a backend it did not launch. Such a
    // process must not stop it on exit (a second router for debugging would
    // otherwise kill the shared backend).
    private int _adopted;
    private int _slotsRestored;
    private string? _lastRestoreKey;
    private string? _lastRestoreError;
    private int _busy;
    private long _lastUsedTicks;
    private long _backendSinceTicks;
    private int _active;
    private HttpClient? _http;
    private HttpClient? _slotHttp;
    private readonly ModelFight _fight;

    public BackendManager(ModelFight fight) => _fight = fight;

    public ModelFight Fight => _fight;

    public string? Profile => _profile;
    public bool ProfileMmproj => _profileMmproj;
    // /health and the relay read these. When idle the requested engine is the
    // best answer (there is no resident backend to describe).
    public string Engine => _engine ?? Engines.Requested;
    public string? EngineFallback => _engineFallback;
    public bool IsStrata => _engine == Engines.Strata;
    public bool Busy => Volatile.Read(ref _busy) != 0;
    public int Active => Volatile.Read(ref _active);
    public int SlotsRestored => Volatile.Read(ref _slotsRestored);
    public string? LastRestoreKey => Volatile.Read(ref _lastRestoreKey);
    public string? LastRestoreError => Volatile.Read(ref _lastRestoreError);

    // 0 ticks means "never": the process booted but no request/backend yet.
    public DateTime? LastUsedUtc => FromTicks(Interlocked.Read(ref _lastUsedTicks));
    public DateTime? BackendSince => FromTicks(Interlocked.Read(ref _backendSinceTicks));

    private static DateTime? FromTicks(long ticks)
        => ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);

    // Read without the lock: a tier swap holds it while it waits for the
    // in-flight requests, so EndAsync must never need it.
    private DateTime LastUsed
    {
        get => new DateTime(Interlocked.Read(ref _lastUsedTicks), DateTimeKind.Utc);
        set => Interlocked.Exchange(ref _lastUsedTicks, value.Ticks);
    }

    public SemaphoreSlim Lock => _lock;

    private HttpClient HttpClient =>
        _http ??= new HttpClient { Timeout = TimeSpan.FromSeconds(3) };

    private HttpClient SlotHttp =>
        _slotHttp ??= new HttpClient { Timeout = TimeSpan.FromSeconds(slotIoTimeout) };

    // Strata writes <data>/api-key (0600) on first boot. The router reads the
    // same file and injects it on its internal calls and on the relay, so the
    // key is never duplicated in config. Null when the file does not exist yet.
    public string? ApiKey => ReadApiKey();

    private static string? ReadApiKey()
    {
        try
        {
            string path = Path.Combine(Layout.StrataDir, "api-key");
            if (!File.Exists(path)) return null;
            string key = File.ReadAllText(path).Trim();
            return key.Length == 0 ? null : key;
        }
        catch
        {
            return null;
        }
    }

    private static void AddBearer(HttpRequestMessage req)
    {
        string? key = ReadApiKey();
        if (key is not null)
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
    }

    // ---- container / health discovery (lock-free, external only) ----

    public async Task<List<string>> GetBackendContainersAsync()
    {
        var (rc, stdout) = await RunAsync(DockerPsArgs, 60);
        if (rc != 0) return new();
        var ids = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        if (ids.Count == 0) return ids;
        // `docker ps` prints the un-pinned image (repo:tag), so an image pinned
        // by digest never matches there. `.Config.Image` is exactly what the
        // container was started with, digest included.
        var inspect = new List<string> { "docker", "inspect", "--format", "{{.Config.Image}}" };
        inspect.AddRange(ids);
        var (irc, images) = await RunAsync(inspect.ToArray(), 60);
        if (irc != 0) return new();
        var lanes = images.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).ToList();
        var found = new List<string>();
        for (int i = 0; i < ids.Count && i < lanes.Count; i++)
            if (BackendImages.Contains(lanes[i]))
                found.Add(ids[i]);
        return found;
    }

    public async Task<string?> GetBackendContainerAsync()
    {
        var ids = await GetBackendContainersAsync();
        return ids.Count > 0 ? ids[^1] : null;
    }

    // A timed-out or crashed launcher can leave its container behind (the
    // docker run client dies, the server keeps holding the backend port). Kill
    // this engine's containers before the next attempt so it can bind and so
    // the retry does not fight a half-booted engine for VRAM. The Strata
    // launcher labels its containers model-router.engine=strata; the other
    // launchers do not, so for them this is a no-op.
    private static async Task KillBackendContainersAsync(string engine)
    {
        var (rc, stdout) = await RunAsync(new[]
        {
            "docker", "ps", "-q", "--filter", $"label=model-router.engine={engine}"
        }, 60);
        if (rc != 0) return;
        var ids = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        if (ids.Length == 0) return;
        Log($"removing orphan container(s) {string.Join(" ", ids)} engine={engine}");
        await RunAsync(DockerRmForceArgs.Concat(ids).ToArray(), 120);
    }

    public async Task<bool> IsBackendHealthyAsync(string? engine = null)
    {
        engine ??= _engine;
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get, $"http://127.0.0.1:{BackendPort}/health");
            // The Strata image requires the key on its API surface; sending it
            // on /health is harmless when it does not.
            if (engine == Engines.Strata) AddBearer(req);
            using var resp = await HttpClient.SendAsync(
                req, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
            if (resp.StatusCode != System.Net.HttpStatusCode.OK) return false;
            // llama.cpp answers 200 only when it can serve. Strata answers 200
            // before the weights are loaded, so 200 alone is not readiness.
            if (engine != Engines.Strata) return true;
            try
            {
                using var stream = await resp.Content.ReadAsStreamAsync();
                var raw = await ReadUpToAsync(stream, 65536);
                var node = JsonNode.Parse(Encoding.UTF8.GetString(raw));
                if (node is JsonObject o && o["loaded"] is JsonValue lv
                    && lv.TryGetValue<bool>(out bool loaded))
                    return loaded;
            }
            catch { }
            // No loaded field: treat the 200 as ready (older builds).
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ---- low-level ops (assume Lock held) ----

    private async Task DoStopBackendAsync(bool saveSlots = true)
    {
        // Warm slots are saved before the stop: a restart otherwise costs a
        // full re-prefill. Best effort, skipped entirely when the backend is
        // already gone. A text->vision swap on the same tier skips the save:
        // the next boot uses a different slot key (mmproj is in it), so that
        // dump can never serve this swap.
        if (saveSlots && await IsBackendHealthyAsync())
            await SaveSlotCacheAsync();
        var ids = await GetBackendContainersAsync();
        if (ids.Count > 0)
        {
            Log($"stopping backend {string.Join(" ", ids)}");
            var cmd = DockerStopArgs.Concat(ids).ToArray();
            await RunAsync(cmd, 120);
        }
        _profile = null;
        _profileMmproj = false;
        _engine = null;
        _engineFallback = null;
        Volatile.Write(ref _adopted, 0);
        Interlocked.Exchange(ref _backendSinceTicks, 0);
        PrefixCache.Clear();
    }

    public async Task StopBackendAsync()
    {
        await _lock.WaitAsync();
        try { await DoStopBackendAsync(); }
        finally { _lock.Release(); }
    }

    // Graceful stop for the admin endpoint / scripts: drain in-flight streams
    // before saving the warm slot and killing the container. Returns false when
    // the drain times out (the resident backend is left untouched).
    public async Task<bool> StopBackendGracefulAsync()
    {
        await _lock.WaitAsync();
        try
        {
            if (!await Drain.WaitAsync(() => Volatile.Read(ref _active),
                    TimeSpan.FromSeconds(DrainTimeoutSec), TimeSpan.FromMilliseconds(250), Log))
                return false;
            await DoStopBackendAsync();
            return true;
        }
        finally { _lock.Release(); }
    }

    // Returns the argv for a profile, or null when the launcher is not wired.
    // The model id is the launcher's --profile verbatim; the launcher validates
    // <family>:<variant>, extracts the tier and uses the id as --alias.
    public List<string>? LaunchCommand(string profile, bool wantMmproj, string? engine = null)
    {
        // One launcher per engine; the family picks the native script and only
        // the engine knows whether it serves that family. The model id is still
        // the launcher's --profile verbatim.
        engine ??= Engines.Plan(profile).Effective;
        string? serve = engine == Engines.Strata
            ? StrataServe
            : Profiles.Family(profile) switch
            {
                ModelCatalog.Bonsai => BonsaiServe,
                ModelCatalog.Qwen4 => Qwen4Serve,
                ModelCatalog.MuseGlimmer => MuseServe,
                ModelCatalog.Qwen38 => Qwen38Serve,
                _ => null,
            };
        if (serve is null || !File.Exists(serve)) return null;
        var args = new List<string>
        {
            serve, "--profile", profile,
            "--port", BackendPort.ToString(),
        };
        if (wantMmproj) { args.Add("--mmproj"); args.Add("on"); }
        return args;
    }

    // Env the launcher needs to find the same paths the router uses. The data
    // root is the only override a normal install sets; hand every launcher the
    // derived dirs explicitly so it never has to guess.
    private static void ApplyLauncherEnv(ProcessStartInfo psi, string engine)
    {
        psi.Environment["MODEL_ROUTER_SLOT_CACHE_DIR"] = SlotDirFor(engine);
        psi.Environment["MODEL_ROUTER_MODELS_DIR"] = Layout.ModelsDir;
        if (engine == Engines.Strata)
        {
            psi.Environment["MODEL_ROUTER_STRATA_DATA_DIR"] = Layout.StrataDir;
            // Same image the router lists in BackendImages, even when the unit
            // only pinned the router side.
            psi.Environment["MODEL_ROUTER_STRATA_IMAGE"] = StrataImage;
        }
    }

    private enum StartOutcome { Loaded, Incompatible, Failed }

    // One boot attempt with one engine. Returns Incompatible only for the
    // fast-fail exit code (architecture/weights rejected before loading);
    // every other failure is transient and must not poison the cache.
    private async Task<(StartOutcome Outcome, string? Reason)> TryStartEngineAsync(
        string profile, bool wantMmproj, string engine)
    {
        Log($"starting profile {profile} engine={engine} want_mmproj={wantMmproj}");
        Directory.CreateDirectory(LogDir);
        var argv = LaunchCommand(profile, wantMmproj, engine);
        if (argv is null || argv.Count == 0)
        {
            Log($"profile {profile} has no launcher wired for engine {engine}");
            return (StartOutcome.Failed, $"engine {engine} launcher not wired");
        }

        var psi = new ProcessStartInfo
        {
            FileName = argv[0],
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in argv.Skip(1)) psi.ArgumentList.Add(arg);
        ApplyLauncherEnv(psi, engine);

        var proc = new Process { StartInfo = psi };

        // Launcher output goes to the boot log (evidence, never DEVNULL).
        // This build's FileStream.WriteAsync only accepts ReadOnlyMemory<byte>,
        // so we relay through a StreamWriter (string overload). The previous
        // boot is rotated first: a failed boot must survive the retry that
        // overwrites this file.
        RotateBootLog();
        using var logWriter = new StreamWriter(File.Create(BootLog));
        string? lastStdout = null;
        string? lastStderr = null;
        var bootAt = DateTime.UtcNow;
        proc.Start();
        var outReader = proc.StandardOutput;
        var errReader = proc.StandardError;
        var relayTask = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await outReader.ReadLineAsync()) is not null)
                {
                    lastStdout = line;
                    BootPhase(profile, engine, line, bootAt);
                    await logWriter.WriteAsync(line + Environment.NewLine);
                }
            }
            catch { }
            try
            {
                string? line;
                while ((line = await errReader.ReadLineAsync()) is not null)
                {
                    lastStderr = line;
                    BootPhase(profile, engine, line, bootAt);
                    await logWriter.WriteAsync(line + Environment.NewLine);
                }
            }
            catch { }
        });

        var t0 = bootAt;
        while (DateTime.UtcNow - t0 < TimeSpan.FromSeconds(BootTimeout))
        {
            if (proc.HasExited)
            {
                // Give the relay a moment to capture the last line the image
                // printed; that line is the fallback reason. The timer is
                // cancelled right after, so it never outlives the wait.
                using var graceCts = new CancellationTokenSource();
                await Task.WhenAny(relayTask, Task.Delay(2000, graceCts.Token));
                graceCts.Cancel();
                int rc = proc.ExitCode;
                string reason = (lastStderr ?? lastStdout ?? "").Trim();
                if (reason.Length == 0) reason = $"launcher exit {rc}";
                Log($"launcher for {profile} engine={engine} exited rc={rc} "
                    + $"after {(DateTime.UtcNow - t0).TotalSeconds:F1}s "
                    + $"(see {BootLog}); aborting boot");
                // The launcher may be gone while its container is not.
                await KillBackendContainersAsync(engine);
                return (engine == Engines.Strata && rc == Engines.ExitIncompatible
                    ? StartOutcome.Incompatible : StartOutcome.Failed, reason);
            }
            if (await IsBackendHealthyAsync(engine))
            {
                _profile = profile;
                _profileMmproj = wantMmproj;
                _engine = engine;
                Volatile.Write(ref _adopted, 0);
                Interlocked.Exchange(ref _backendSinceTicks, DateTime.UtcNow.Ticks);
                Log($"profile {profile} listening engine={engine} "
                    + $"after {(DateTime.UtcNow - t0).TotalSeconds:F1}s");
                await RestoreSlotCacheAsync(profile, wantMmproj, engine);
                return (StartOutcome.Loaded, null);
            }
            await Task.Delay(3000);
        }
        Log($"profile {profile} engine={engine} failed to listen in {BootTimeout}s");
        // Kill the docker client and then the container it would otherwise
        // leave running (the client is the process tree root, not the server).
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        await KillBackendContainersAsync(engine);
        return (StartOutcome.Failed, "boot timeout");
    }

    // Boot the requested engine; when Strata cannot run these weights, fall
    // back to the family's native engine in the same boot (no second drain:
    // the failed attempt never served). Only exit 4 is cached as a definitive
    // incompatibility; other failures are retried after a restart.
    private async Task<bool> DoStartBackendAsync(
        string profile, bool wantMmproj, EnginePlan plan, string desired)
    {
        if (desired != plan.Effective)
        {
            // This process already fell back for these weights. Stay on the
            // native engine instead of thrashing between engines.
            string why = plan.Fallback
                ?? (_fallbackByModel.TryGetValue(Engines.ModelKey(profile), out var known)
                    ? known : "requested engine unavailable");
            _fallbackByModel[Engines.ModelKey(profile)] = why;
            _engineFallback = why;
            var (again, failed) = await TryStartEngineAsync(profile, wantMmproj, desired);
            if (again == StartOutcome.Loaded) return true;
            Log($"native fallback for {profile} failed: {failed ?? "unknown"}");
            return false;
        }

        var (outcome, reason) = await TryStartEngineAsync(profile, wantMmproj, desired);
        if (outcome == StartOutcome.Loaded)
        {
            // Resident is on the planned engine; keep only a cached fallback
            // reason if the plan itself is the fallback.
            _engineFallback = plan.Fallback;
            return true;
        }

        if (desired != Engines.Strata || plan.Native == Engines.Strata)
            return false;

        string fallbackReason = reason ?? "strata boot failed";
        if (outcome == StartOutcome.Incompatible)
            Engines.MarkUnsupported(profile, fallbackReason);
        Log($"engine strata failed for {profile} ({fallbackReason}); "
            + $"falling back to {plan.Native}");
        _engineFallback = fallbackReason;
        _fallbackByModel[Engines.ModelKey(profile)] = fallbackReason;

        // The failed launcher exited; wait for the port to free before the
        // native boot binds it (docker teardown race).
        var t0 = DateTime.UtcNow;
        while (DateTime.UtcNow - t0 < TimeSpan.FromSeconds(30))
        {
            if (!await IsBackendHealthyAsync(Engines.Strata)) break;
            await Task.Delay(1000);
        }
        var (native, nativeWhy) = await TryStartEngineAsync(profile, wantMmproj, plan.Native);
        if (native == StartOutcome.Loaded)
        {
            Log($"fallback engine={plan.Native} listening for {profile} "
                + $"(requested strata: {fallbackReason})");
            return true;
        }
        Log($"native fallback for {profile} failed: {nativeWhy ?? "unknown"}");
        return false;
    }

    // Mirrors python ensure_backend. Assumes Lock held.
    public async Task<BeginStatus> EnsureBackendAsync(string profile, bool wantMmproj)
    {
        var plan = Engines.Plan(profile);
        string desired = plan.Effective;
        // A previous boot in this process fell back for these weights: keep
        // the native engine resident instead of retrying Strata on every turn.
        if (desired == Engines.Strata && _fallbackByModel.ContainsKey(Engines.ModelKey(profile)))
            desired = plan.Native;

        var name = _profile;
        var curMmproj = _profileMmproj;
        var container = await GetBackendContainerAsync();
        var healthy = await IsBackendHealthyAsync(_engine);
        var existing = container is not null || healthy;

        bool same = Routing.SameBackend(name, curMmproj, _engine, profile, wantMmproj, desired);
        if (same && existing)
            return BeginStatus.Ok;

        // A real profile change is what model fighting tracks; a same-profile
        // mmproj upgrade is out of scope. The monitor records evidence only
        // (counters, last swap, thrash): admission was decided by the relay's
        // TryStart, which rejects a concurrent request for another profile.
        bool trackSwap = name is not null && name != profile;
        DateTime swapStart = DateTime.UtcNow;
        double waitedSec = 0;
        bool drained = false;
        if (trackSwap)
            _fight.SwapStarting(name, profile, Volatile.Read(ref _active), swapStart);
        try
        {
            if (existing || _profile is not null)
            {
                if (!await Drain.WaitAsync(() => Volatile.Read(ref _active),
                        TimeSpan.FromSeconds(DrainTimeoutSec), TimeSpan.FromMilliseconds(250), Log))
                {
                    waitedSec = (DateTime.UtcNow - swapStart).TotalSeconds;
                    _fight.Busy();
                    return BeginStatus.Busy;
                }
                waitedSec = (DateTime.UtcNow - swapStart).TotalSeconds;
                drained = true;
                bool saveSlots = Routing.SaveSlotsOnSwap(name, curMmproj, profile, wantMmproj);
                if (!saveSlots)
                    Log("swap drops the slot dump: text->vision changes the slot key");
                await DoStopBackendAsync(saveSlots);
            }

            // Wait for the port to actually free (teardown races). If it never
            // frees, do NOT start a second container: health would answer from the
            // old backend and the router would label it with the wrong profile.
            var t0 = DateTime.UtcNow;
            while (DateTime.UtcNow - t0 < TimeSpan.FromSeconds(120))
            {
                if (await IsBackendHealthyAsync(desired))
                    await Task.Delay(2000);
                else
                    break;
            }
            if (await IsBackendHealthyAsync(desired))
            {
                Log($"backend port still in use after 120s; refusing to start {profile}");
                return BeginStatus.Failed;
            }
            // A swap that drops the old backend still must not boot the new one into
            // a host that is already under the floor: the boot itself is the largest
            // allocation in the system.
            MemoryGuard.Sample();
            if (MemoryGuard.BelowFloor)
            {
                Log($"refusing to boot {profile}: mem available {MemoryGuard.AvailableMib} MiB "
                    + $"< floor {MemoryGuard.FloorMib} MiB");
                return BeginStatus.LowMemory;
            }
            bool startMmproj = Routing.StartMmproj(curMmproj, name, profile, wantMmproj);
            if (startMmproj != wantMmproj)
                Log($"keeping mmproj across the tier change (request wanted {wantMmproj})");
            return await DoStartBackendAsync(profile, startMmproj, plan, desired)
                ? BeginStatus.Ok : BeginStatus.Failed;
        }
        finally
        {
            if (trackSwap)
                _fight.SwapFinished(name, profile, drained, waitedSec, DateTime.UtcNow);
        }
    }

    // ---- relay-facing API (takes/releases the lock itself) ----

    // Mirrors the relay's `with lock:` open block. A tier change holds the lock
    // while it drains and swaps, so no request is served by the old tier and
    // no in-flight stream is aborted.
    public async Task<BeginStatus> BeginAsync(string? profile, bool wantMmproj)
    {
        await _lock.WaitAsync();
        try
        {
            // Admission control: never start new work below the host floor.
            // If the resident backend is idle it is the largest reclaimable
            // consumer, so unload it and re-sample; only refuse if the host is
            // still under the floor after that.
            MemoryGuard.Sample();
            if (MemoryGuard.BelowFloor)
            {
                if (Volatile.Read(ref _active) == 0 && _profile is not null)
                {
                    Log($"mem available {MemoryGuard.AvailableMib} MiB below floor "
                        + $"{MemoryGuard.FloorMib} MiB: unloading {_profile} before "
                        + (profile is null ? "the next request" : profile));
                    await DoStopBackendAsync();
                    MemoryGuard.Sample();
                }
                if (MemoryGuard.BelowFloor)
                {
                    Log($"mem available {MemoryGuard.AvailableMib} MiB still below floor "
                        + $"{MemoryGuard.FloorMib} MiB: refusing "
                        + (profile ?? "request"));
                    return BeginStatus.LowMemory;
                }
            }
            if (profile is not null && Profiles.ProfilesSet.Contains(profile))
            {
                Volatile.Write(ref _busy, 1);
                try
                {
                    var status = await EnsureBackendAsync(profile, wantMmproj);
                    if (status != BeginStatus.Ok) return status;
                }
                finally
                {
                    Volatile.Write(ref _busy, 0);
                }
            }
            Interlocked.Increment(ref _active);
            return BeginStatus.Ok;
        }
        finally
        {
            _lock.Release();
        }
    }

    // Mirrors the relay's `finally` block. Lock-free: a tier swap waits on
    // `_active` while holding `_lock`.
    public Task EndAsync()
    {
        LastUsed = DateTime.UtcNow;
        if (Interlocked.Decrement(ref _active) < 0)
            Interlocked.Exchange(ref _active, 0);
        return Task.CompletedTask;
    }

    // ---- idle watch (mirrors python idle_watch: one lock hold covers the
    // decision and the stop, so no request can sneak in between) ----
    public Task IdleWatchAsync(CancellationToken ct)
    {
        var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        return Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (await timer.WaitForNextTickAsync(ct))
                    {
                        await _lock.WaitAsync(ct);
                        try
                        {
                            bool unload = _profile is not null && Volatile.Read(ref _active) == 0
                                && DateTime.UtcNow - LastUsed > TimeSpan.FromSeconds(IdleSec);
                            if (unload)
                            {
                                Log($"idle {IdleSec}s: unloading {_profile}");
                                await DoStopBackendAsync();
                            }
                        }
                        finally
                        {
                            _lock.Release();
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    // ---- memory watch (the proactive half of the admission guard) ----
    // Sample every 5 s, log the warn transition once, and unload an idle
    // backend when the host crosses the floor. One lock hold covers the
    // decision and the stop, so a request cannot slip in between.
    public Task MemoryWatchAsync(CancellationToken ct)
    {
        var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        return Task.Run(async () =>
        {
            bool warned = false;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (!await timer.WaitForNextTickAsync(ct)) break;
                    var (_, available) = MemoryGuard.Sample();
                    if (available <= 0) continue;

                    bool belowWarn = available < MemoryGuard.WarnMib;
                    if (belowWarn && !warned)
                    {
                        warned = true;
                        Log($"memory watch: available {available} MiB "
                            + $"(warn {MemoryGuard.WarnMib}, floor {MemoryGuard.FloorMib})");
                    }
                    else if (!belowWarn)
                    {
                        warned = false;
                    }

                    if (available >= MemoryGuard.FloorMib) continue;

                    await _lock.WaitAsync(ct);
                    try
                    {
                        if (Volatile.Read(ref _active) == 0 && _profile is not null)
                        {
                            Log($"memory watch: available {available} MiB < floor "
                                + $"{MemoryGuard.FloorMib} MiB, unloading {_profile}");
                            await DoStopBackendAsync();
                        }
                    }
                    finally
                    {
                        _lock.Release();
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    // ---- prefill gate ----

    public sealed record SlotStateSummary(bool Prefilling, bool Generating, List<Gate.SlotState> Slots);

    public async Task<SlotStateSummary?> BackendSlotStateAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get, $"http://127.0.0.1:{BackendPort}/slots");
            if (_engine == Engines.Strata) AddBearer(req);
            using var resp = await HttpClient.SendAsync(
                req, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
            if (resp.StatusCode != System.Net.HttpStatusCode.OK) return null;
            using var stream = await resp.Content.ReadAsStreamAsync();
            var raw = await ReadUpToAsync(stream, 4 * 1024 * 1024);
            var node = JsonNode.Parse(Encoding.UTF8.GetString(raw));
            if (node is not JsonArray arr) return null;
            var slots = new List<Gate.SlotState>();
            foreach (var s in arr)
            {
                var phase = Gate.SlotPhase(s);
                if (phase is not null) slots.Add(phase);
            }
            return new SlotStateSummary(
                slots.Any(x => x.Prefilling),
                slots.Any(x => x.Generating),
                slots);
        }
        catch
        {
            return null;
        }
    }

    // Hold a request while another slot prefills (and optionally while a slot
    // decodes a cold large prompt). Best effort: never fails a request.
    public async Task AdmitPrefillAsync(JsonObject decoded, byte[]? body, string? profile)
    {
        // Strata's /slots semantics differ and its prefill is engine-managed;
        // keep the admission gate off for it in v1.
        if (!prefillGate || _engine == Engines.Strata) return;
        try
        {
            double est = (body?.Length ?? 0) / 3.5;
            bool hot = PrefixCache.IsHot(Gate.PromptPrefixKey(decoded, profile));
            bool coldLarge = prefillGateCold && !hot && est >= prefillGateColdMin;
            var phase = await BackendSlotStateAsync();
            if (phase is null)
            {
                if (prefillGateDiag && prefillGateDiagVerbose)
                    Log($"prefill gate diag slots=unavailable est={(int)est}");
                return;
            }
            string? reason = Gate.GateDecision(phase.Prefilling, phase.Generating, coldLarge);
            if (prefillGateDiag && (reason is not null || prefillGateDiagVerbose))
                Log($"prefill gate diag est={(int)est} hot={hot} cold={coldLarge} "
                    + $"prefilling={phase.Prefilling} generating={phase.Generating} "
                    + $"would_block={reason is not null} reason={reason ?? "pass"}");
            if (reason is not null && prefillGateEnforce)
            {
                var started = DateTime.UtcNow;
                bool waited = false;
                while (reason is not null)
                {
                    if ((DateTime.UtcNow - started).TotalSeconds >= prefillGateTimeout)
                    {
                        Log($"prefill gate timeout reason={reason} cold={coldLarge} est={(int)est}");
                        break;
                    }
                    if (!waited)
                    {
                        Log($"prefill gate wait reason={reason} est={(int)est}");
                        waited = true;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(prefillGatePoll));
                    phase = await BackendSlotStateAsync();
                    if (phase is null) break;
                    reason = Gate.GateDecision(phase.Prefilling, phase.Generating, coldLarge);
                }
                if (waited)
                    Log($"prefill gate admit waited={(DateTime.UtcNow - started).TotalSeconds:F1}s");
            }
        }
        catch (Exception e)
        {
            Log($"prefill gate skipped: {e.Message}");
        }
        finally
        {
            try { PrefixCache.Remember(Gate.PromptRequestKey(decoded, profile)); } catch { }
        }
    }

    // ---- slot persistence ----

    private async Task SaveSlotCacheAsync()
    {
        if (!slotPersist) return;
        string? profile = _profile;
        if (profile is null || !Profiles.ProfilesSet.Contains(profile)) return;
        bool mmproj = _profileMmproj;
        string engine = _engine ?? Engines.Plan(profile).Effective;
        if (!SlotPersistencePossible(engine, profile))
        {
            Log($"slot save skipped: {engine} parallel>1 (the server answers 501)");
            return;
        }
        string dir = SlotDirFor(engine);
        try
        {
            var phases = await BackendSlotStateAsync();
            if (phases is null) return;
            var infos = new List<SlotSaveInfo>();
            foreach (var s in phases.Slots)
                infos.Add(new SlotSaveInfo(s.Id, s.Proc, s.PromptLen));
            var slots = Slots.ToSave(infos);
            if (slots.Count == 0)
                return;
            // The cache dir normally exists. On the NTFS/FUSE drive a shutdown-time
            // mkdir can fail transiently with "access denied" even though the
            // directory is there (2026-12-06 19:45), which used to abort the
            // save; only a missing, uncreatable dir is fatal.
            try { Directory.CreateDirectory(dir); }
            catch (Exception e) when (Directory.Exists(dir))
            {
                Log($"slot cache mkdir failed ({e.Message}); saving to the existing dir");
            }
            long free = FreeBytes(dir);
            if (free < 8L * 1024 * 1024 * 1024)
            {
                Log($"slot save skipped: only {free / (1024 * 1024 * 1024)} GiB free");
                return;
            }
            string key = await SlotKeyAsync(profile, mmproj, engine);
            var kept = new HashSet<string>();
            foreach (var sid in slots)
            {
                string name = Slots.FileName(key, sid);
                string path = Path.Combine(dir, name);
                DateTime? before = FileMtimeUtc(path);
                var (ok, _, raw) = await SlotActionAsync("save", sid, name);
                if (!ok)
                {
                    Log($"slot {sid} save failed: {Preview(raw)}");
                    // A failed save can leave a truncated dump; drop it so the
                    // next boot does not restore garbage. Only when this attempt
                    // touched the file: a failure before the write must keep the
                    // previous good dump.
                    if (Slots.DiscardFailedSave(before, FileMtimeUtc(path)))
                        Slots.TryDelete(dir, name, msg => Log(msg));
                    continue;
                }
                kept.Add(name);
                long mib = 0;
                try
                {
                    var fi = new FileInfo(Path.Combine(dir, name));
                    if (fi.Exists) mib = fi.Length / (1024 * 1024);
                }
                catch { }
                Log($"slot {sid} saved to {name} ({mib} MiB)");
            }
            Slots.Prune(dir, slotDiskMib * 1024L * 1024L, kept, msg => Log(msg));
        }
        catch (Exception e)
        {
            Log($"slot save skipped: {e.Message}");
        }
    }

    private async Task RestoreSlotCacheAsync(string profile, bool wantMmproj, string engine)
    {
        Volatile.Write(ref _slotsRestored, 0);
        Volatile.Write(ref _lastRestoreError, null);
        Volatile.Write(ref _lastRestoreKey, null);
        if (!slotPersist) return;
        if (!Profiles.ProfilesSet.Contains(profile)) return;
        if (!Profiles.Slots.TryGetValue(profile, out int nSlots)) return;
        if (!SlotPersistencePossible(engine, profile))
        {
            LogSlot($"profile={profile} engine={engine} slots={nSlots} restored=0 (parallel>1 answers 501)");
            return;
        }
        string dir = SlotDirFor(engine);
        string[] names;
        try
        {
            names = Directory.GetFiles(dir)
                .Select(Path.GetFileName)
                .Where(n => n is not null)
                .Select(n => n!)
                .ToArray();
        }
        catch
        {
            return;
        }
        try
        {
            string key = await SlotKeyAsync(profile, wantMmproj, engine);
            Volatile.Write(ref _lastRestoreKey, key);
            var candidates = Slots.RestoreCandidates(key, nSlots, names);
            if (candidates.Count == 0)
            {
                LogSlot($"profile={profile} key={key} slots={nSlots} restored=0 candidates=0 (cold)");
                return;
            }
            int restored = 0;
            string? error = null;
            foreach (var (sid, name) in candidates)
            {
                var (ok, status, raw) = await SlotActionAsync("restore", sid, name);
                if (ok)
                {
                    restored++;
                    Log($"slot {sid} restored from {name}");
                }
                else
                {
                    error = $"slot {sid}: {Preview(raw)}";
                    Log($"slot {sid} restore failed: {Preview(raw)}");
                    // 400 means the dump is truncated/foreign or the KV cannot
                    // hold it: it can never restore into this geometry, so drop
                    // it instead of failing the same way on every boot.
                    if (Slots.DiscardInvalidRestore(status))
                        Slots.TryDelete(dir, name, msg => Log(msg));
                }
            }
            Volatile.Write(ref _slotsRestored, restored);
            Volatile.Write(ref _lastRestoreError, error);
            LogSlot($"profile={profile} key={key} slots={nSlots} restored={restored}/{candidates.Count} error={error ?? "none"}");
        }
        catch (Exception e)
        {
            Volatile.Write(ref _lastRestoreError, e.Message);
            LogSlot($"profile={profile} restore skipped: {e.Message}");
        }
    }

    // Ask the launcher for the geometry key it will boot with (--slot-key).
    // Cached per (profile, mmproj): stop/restore happen under the backend lock,
    // but the cache is concurrent so a health read can never race a boot.
    private async Task<string> SlotKeyAsync(string profile, bool wantMmproj, string engine)
    {
        var k = (profile, wantMmproj, engine);
        if (_slotKeys.TryGetValue(k, out var cached)) return cached;
        string value = await ComputeSlotKeyAsync(profile, wantMmproj, engine);
        _slotKeys[k] = value;
        return value;
    }

    private async Task<string> ComputeSlotKeyAsync(string profile, bool wantMmproj, string engine)
    {
        try
        {
            var argv = LaunchCommand(profile, wantMmproj, engine);
            if (argv is { Count: > 0 })
            {
                var psi = new ProcessStartInfo
                {
                    FileName = argv[0],
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (var arg in argv.Skip(1)) psi.ArgumentList.Add(arg);
                psi.ArgumentList.Add("--slot-key");
                // Same slot dir as the launch, so no stray stack-local default.
                psi.Environment["MODEL_ROUTER_SLOT_CACHE_DIR"] = SlotDirFor(engine);
                psi.Environment["MODEL_ROUTER_MODELS_DIR"] = Layout.ModelsDir;
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var stderrTask = proc.StandardError.ReadToEndAsync();
                    string stdout = await proc.StandardOutput.ReadToEndAsync();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    try { await proc.WaitForExitAsync(cts.Token); }
                    catch (OperationCanceledException)
                    {
                        try { proc.Kill(true); } catch { }
                    }
                    await stderrTask;
                    string? line = stdout
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .LastOrDefault(IsSafeSlotKey);
                    if (line is not null) return line;
                }
            }
        }
        catch (Exception e)
        {
            Log($"slot key from launcher failed, using fallback: {e.Message}");
        }
        return Profiles.SlotKey(profile, wantMmproj);
    }

    // Safe for fs_validate_filename and clearly a key, not a log line.
    private static bool IsSafeSlotKey(string s) =>
        s.Length is > 2 and <= 200
        && !s.Contains('/') && !s.Contains('\\') && !s.Contains("..")
        && !s.Contains(' ') && s.Contains('-');

    private async Task<(bool Ok, int Status, byte[] Raw)> SlotActionAsync(
        string action, int slotId, string filename)
    {
        try
        {
            var json = new JsonObject { ["filename"] = filename }.ToJsonString();
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var req = new HttpRequestMessage(
                HttpMethod.Post, $"http://127.0.0.1:{BackendPort}/slots/{slotId}?action={action}")
            { Content = content };
            if (_engine == Engines.Strata) AddBearer(req);
            using var resp = await SlotHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            using var stream = await resp.Content.ReadAsStreamAsync();
            var raw = await ReadUpToAsync(stream, 65536);
            int status = (int)resp.StatusCode;
            return (resp.StatusCode == System.Net.HttpStatusCode.OK, status, raw);
        }
        catch
        {
            return (false, 0, Array.Empty<byte>());
        }
    }

    // ---- adopt (infer profile/engine from a running container on start) ----
    public async Task AdoptAsync()
    {
        Log($"paths root={Layout.Root} install={Layout.InstallDir} models={Layout.ModelsDir} " +
            $"cache={Layout.CacheDir} data={Layout.DataDir} slots={Layout.SlotDir} " +
            $"strata={Layout.StrataDir} strataSlots={SlotDirFor(Engines.Strata)}");
        var cid = await GetBackendContainerAsync();
        if (cid is null) return;

        // Labels are the router's own statement of what runs. Fall back to the
        // historical arg parsing for a container started by an older script.
        string? labelProfile = null, labelEngine = null, labelMmproj = null;
        var (lrc, labelText) = await RunAsync(new[] { "docker", "inspect", "-f",
            "{{index .Config.Labels \"model-router.profile\"}}|"
            + "{{index .Config.Labels \"model-router.engine\"}}|"
            + "{{index .Config.Labels \"model-router.mmproj\"}}", cid }, 60);
        if (lrc == 0)
        {
            var parts = labelText.Trim().Split('|');
            if (parts.Length >= 3)
            {
                labelProfile = CleanLabel(parts[0]);
                labelEngine = CleanLabel(parts[1]);
                labelMmproj = CleanLabel(parts[2]);
            }
        }

        string prof;
        bool mmproj;
        if (labelProfile is not null)
        {
            prof = labelProfile;
            mmproj = labelMmproj == "on";
        }
        else
        {
            var (rc, args) = await RunAsync(new[] { "docker", "inspect", "-f",
                "{{join .Args \" \"}}", cid }, 60);
            if (rc != 0) return;
            var inferred = Infer.InferProfile(args);
            if (inferred is null) return;
            prof = inferred;
            mmproj = args.Contains("mmproj");
        }

        string? engine = labelEngine;
        if (engine is null)
        {
            var (irc, image) = await RunAsync(new[] { "docker", "inspect", "-f",
                "{{.Config.Image}}", cid }, 60);
            engine = irc == 0 ? EngineOfImage(image.Trim()) : null;
        }
        engine ??= Engines.Plan(prof).Effective;

        await _lock.WaitAsync();
        try
        {
            _profile = prof;
            _profileMmproj = mmproj;
            _engine = engine;
            _engineFallback = null;
            Volatile.Write(ref _adopted, 1);
            Interlocked.Exchange(ref _backendSinceTicks, DateTime.UtcNow.Ticks);
            // Adoption happens at startup: without this the idle watcher sees a
            // last use from 1970 and unloads the fresh backend 30 s later.
            LastUsed = DateTime.UtcNow;
            // Expose the geometry key the next save/restore will use, even
            // when this process adopted a backend it did not boot.
            try
            {
                Volatile.Write(ref _lastRestoreKey,
                    await SlotKeyAsync(prof, mmproj, engine));
            }
            catch { }
        }
        finally
        {
            _lock.Release();
        }
        Log($"adopted running backend {cid} as {_profile} engine={_engine} mmproj={_profileMmproj}");
    }

    // `docker inspect` prints the literal "<no value>" for a missing label.
    private static string? CleanLabel(string raw)
    {
        raw = raw.Trim();
        return raw.Length == 0 || raw == "<no value>" ? null : raw;
    }

    // Map the pinned image ref back to the engine that owns it. The digest is
    // what BackendImages matches, so this is exact, not a tag guess.
    private static string? EngineOfImage(string image)
    {
        if (image == StrataImage) return Engines.Strata;
        if (image == PrismImage) return Engines.Prism;
        if (image == LlamaCppImage) return Engines.LlamaCpp;
        return null;
    }

    // ---- dispose ----
    public async ValueTask DisposeAsync()
    {
        // Only the process that launched (or explicitly took over) the backend
        // owns its lifecycle. A second router that merely adopted it must leave
        // the shared backend alone on exit.
        if (Volatile.Read(ref _adopted) == 0)
            await StopBackendAsync();
        _http?.Dispose();
        _slotHttp?.Dispose();
    }

    // ---- helpers ----
    private static async Task<(int, string)> RunAsync(string[] cmd, int timeoutSeconds)
    {
        var psi = new ProcessStartInfo { FileName = cmd[0], UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in cmd.Skip(1)) psi.ArgumentList.Add(arg);
        var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            var outputTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            bool exited = await Task.Run(() => proc.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)));
            if (!exited)
            {
                try { proc.Kill(); } catch { }
                return (-1, string.Empty);
            }
            var stdout = await outputTask;
            var errout = await errTask;
            return (proc.ExitCode, stdout);
        }
        catch (Exception)
        {
            return (-1, string.Empty);
        }
        finally
        {
            try { proc.Kill(); } catch { }
            try { proc.Dispose(); } catch { }
        }
    }

    private static async Task<byte[]> ReadUpToAsync(Stream stream, int max)
    {
        var ms = new MemoryStream();
        var buf = new byte[Math.Min(8192, max)];
        int total = 0;
        int n;
        while (total < max && (n = await stream.ReadAsync(buf.AsMemory(0, buf.Length))) > 0)
        {
            int toCopy = Math.Min(n, max - total);
            ms.Write(buf, 0, toCopy);
            total += toCopy;
        }
        return ms.ToArray();
    }

    // null when the file does not exist (or cannot be inspected), so a failed
    // save can tell "no dump yet" from "a previous good dump".
    private static DateTime? FileMtimeUtc(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.LastWriteTimeUtc : null;
        }
        catch
        {
            return null;
        }
    }

    private static long FreeBytes(string dir)
    {
        try
        {
            var root = Path.GetPathRoot(dir) ?? "/";
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return long.MaxValue;
        }
    }

    private static string Preview(byte[] raw)
    {
        string s = Encoding.UTF8.GetString(raw);
        return s.Length <= 160 ? s : s[..160];
    }

    // Keep the last few boot logs. backend-boot.log is the current attempt and
// the rotated files are the attempts it followed (fallback, timeout, crash):
// the old writer truncated the only evidence of a failed boot on the retry.
    private const int BootLogsKept = 8;

    private static void RotateBootLog()
    {
        try
        {
            if (!File.Exists(BootLog)) return;
            var fi = new FileInfo(BootLog);
            if (fi.Length == 0) return;
            string stamp = fi.LastWriteTimeUtc.ToString("yyyyMMdd-HHmmss");
            string dest = Path.Combine(LogDir, $"backend-boot-{stamp}.log");
            for (int i = 2; File.Exists(dest); i++)
                dest = Path.Combine(LogDir, $"backend-boot-{stamp}-{i}.log");
            File.Move(BootLog, dest);
            var old = Directory.GetFiles(LogDir, "backend-boot-*.log")
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(BootLogsKept)
                .ToArray();
            foreach (var f in old) f.Delete();
        }
        catch (Exception e)
        {
            Log($"boot log rotate skipped: {e.Message}");
        }
    }

    // Turn the interesting lines of a boot into timestamped phases, so a slow
    // switch can be split into "launcher/prepare" and "engine ready".
    private static void BootPhase(string profile, string engine, string line, DateTime bootAt)
    {
        string t = line.Trim();
        if (!t.StartsWith("Starting ", StringComparison.Ordinal)
            && !t.StartsWith("ready:", StringComparison.Ordinal))
            return;
        if (t.Length > 160) t = t[..160];
        Log($"boot phase {profile} engine={engine} "
            + $"+{(DateTime.UtcNow - bootAt).TotalSeconds:F1}s: {t}");
    }

    private static void Log(string msg)
        => Console.WriteLine($"[router {DateTime.Now:HH:mm:ss}] {msg}");

    // Boot-restore evidence goes to a dedicated file: the launcher's boot log
    // is being written concurrently by the process relay.
    private static void LogSlot(string msg)
    {
        Log(msg);
        try
        {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(SlotLog,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
        }
        catch { }
    }
}
