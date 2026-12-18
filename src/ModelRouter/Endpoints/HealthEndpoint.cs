using System.Text.Json.Nodes;

namespace ModelRouter.Endpoints;

public static class HealthEndpoint
{
    public static async Task HandleAsync(HttpContext ctx, BackendManager backend)
    {
        // slots_restored/last_restore_error make a failed boot restore visible:
        // a cold slot used to show up only in the llama-server log. The rest is
        // operational state: in-flight requests, when the backend came up and
        // what the slot cache currently occupies.
        // The cache dir follows the engine: llama.cpp and Strata keep their
        // dumps in different trees (both mount one path into the container).
        string slotDir = BackendManager.SlotDirFor(backend.Engine);
        var (slotFiles, slotBytes) = Slots.Summarize(slotDir);
        // Host memory and the backend container's cgroup accounting: the
        // guard's floor and the non-reclaimable part (anon+unevictable) make a
        // later OOM or a too-tight ceiling diagnosable from /health.
        var (memTotal, memAvailable) = MemoryGuard.Sample();
        string cidFile = Path.Combine(BackendManager.Layout.StrataDir, "run", "container.cid");
        var containerMem = MemoryGuard.Container(cidFile);
        var obj = new JsonObject
        {
            ["status"] = "router-ok",
            ["backend"] = backend.Profile,
            ["engine"] = backend.Engine,
            ["engine_fallback"] = backend.EngineFallback,
            ["busy"] = backend.Busy,
            ["active"] = backend.Active,
            ["model_fight"] = Fight(backend.Fight, DateTime.UtcNow),
            ["last_used"] = Iso(backend.LastUsedUtc),
            ["backend_since"] = Iso(backend.BackendSince),
            ["slots_restored"] = backend.SlotsRestored,
            ["slot_key"] = backend.LastRestoreKey,
            ["last_restore_error"] = backend.LastRestoreError,
            ["root"] = BackendManager.Layout.Root,
            ["cache_dir"] = BackendManager.Layout.CacheDir,
            ["data_dir"] = BackendManager.Layout.DataDir,
            ["models_dir"] = BackendManager.Layout.ModelsDir,
            ["slot_dir"] = slotDir,
            ["strata_dir"] = BackendManager.Layout.StrataDir,
            ["slot_files"] = slotFiles,
            ["slot_bytes"] = slotBytes,
            ["mem_total_mib"] = memTotal,
            ["mem_available_mib"] = memAvailable,
            ["mem_warn_mib"] = MemoryGuard.WarnMib,
            ["mem_floor_mib"] = MemoryGuard.FloorMib,
            ["mem_low_water_mib"] = MemoryGuard.LowWaterMib,
            ["container_memory_current_mib"] = containerMem?.CurrentMib,
            ["container_memory_peak_mib"] = containerMem?.PeakMib,
            ["container_memory_floor_mib"] = containerMem?.FloorMib,
            ["container_shmem_mib"] = containerMem?.ShmemMib,
        };
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(obj.ToJsonString());
    }

    private static JsonObject Fight(ModelFight fight, DateTime now)
    {
        var snap = fight.GetSnapshot(now);
        var inFlight = new JsonArray();
        foreach (var f in snap.InFlight)
            inFlight.Add((JsonNode)new JsonObject
            {
                ["rid"] = f.Rid,
                ["session"] = f.Session,
                ["profile"] = f.Profile,
                ["age_s"] = f.AgeSec,
            });
        return new JsonObject
        {
            ["enabled"] = snap.Enabled,
            ["fighting"] = snap.Fighting,
            ["reason"] = snap.Reason,
            ["in_flight"] = inFlight,
            ["conflicts_total"] = snap.ConflictsTotal,
            ["conflicts_1h"] = snap.ConflictsLastHour,
            ["rejects_total"] = snap.RejectsTotal,
            ["rejects_1h"] = snap.RejectsLastHour,
            ["swaps_total"] = snap.SwapsTotal,
            ["swaps_1h"] = snap.SwapsLastHour,
            ["blocking_swaps_total"] = snap.BlockingSwapsTotal,
            ["busy_total"] = snap.BusyTotal,
            ["last_reject"] = snap.LastReject is { } reject ? new JsonObject
            {
                ["at"] = Iso(reject.At),
                ["rid"] = reject.Rid,
                ["session"] = reject.Session,
                ["profile"] = reject.Profile,
                ["resident"] = reject.Resident,
                ["resident_session"] = reject.ResidentSession,
                ["resident_rid"] = reject.ResidentRid,
            } : null,
            ["last_swap"] = snap.LastSwap is { } swap ? new JsonObject
            {
                ["at"] = Iso(swap.At),
                ["from"] = swap.From,
                ["to"] = swap.To,
                ["kind"] = swap.Kind,
                ["active"] = swap.Active,
                ["waited_s"] = swap.WaitedSec,
                ["drained"] = swap.Drained,
            } : null,
            ["thrash"] = new JsonObject
            {
                ["active"] = snap.Thrash.Active,
                ["a"] = snap.Thrash.A,
                ["b"] = snap.Thrash.B,
                ["swaps"] = snap.Thrash.Swaps,
                ["window_s"] = snap.Thrash.WindowSec,
            },
        };
    }

    private static string? Iso(DateTime? value)
        => value?.ToString("yyyy-MM-ddTHH:mm:ssZ");
}