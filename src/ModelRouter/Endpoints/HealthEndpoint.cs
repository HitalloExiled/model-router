using System.Text.Json.Nodes;

namespace ModelRouter.Endpoints;

public static class HealthEndpoint
{
    public static async Task HandleAsync(HttpContext ctx, BackendManager backend)
    {
        // slots_restored/last_restore_error make a failed boot restore visible:
        // a cold slot used to show up only in the llama-server log.
        var obj = new JsonObject
        {
            ["status"] = "router-ok",
            ["backend"] = backend.Profile,
            ["busy"] = backend.Busy,
            ["slots_restored"] = backend.SlotsRestored,
            ["slot_key"] = backend.LastRestoreKey,
            ["last_restore_error"] = backend.LastRestoreError,
        };
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(obj.ToJsonString());
    }
}