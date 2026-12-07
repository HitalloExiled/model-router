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
        var (slotFiles, slotBytes) = Slots.Summarize(BackendManager.SlotDir);
        var obj = new JsonObject
        {
            ["status"] = "router-ok",
            ["backend"] = backend.Profile,
            ["busy"] = backend.Busy,
            ["active"] = backend.Active,
            ["last_used"] = Iso(backend.LastUsedUtc),
            ["backend_since"] = Iso(backend.BackendSince),
            ["slots_restored"] = backend.SlotsRestored,
            ["slot_key"] = backend.LastRestoreKey,
            ["last_restore_error"] = backend.LastRestoreError,
            ["slot_dir"] = BackendManager.SlotDir,
            ["slot_files"] = slotFiles,
            ["slot_bytes"] = slotBytes,
        };
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(obj.ToJsonString());
    }

    private static string? Iso(DateTime? value)
        => value?.ToString("yyyy-MM-ddTHH:mm:ssZ");
}