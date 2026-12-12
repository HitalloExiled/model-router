using ModelRouter.Configuration;
using ModelRouter.Relay;

namespace ModelRouter.Endpoints;

public static class ModelsEndpoint
{
    public static async Task HandleAsync(HttpContext ctx, string path, BackendManager backend, RelayService relay)
    {
        // Strata lists only its internal id: serve the router's catalog instead
        // of leaking that id to the client. The native engines already alias the
        // catalog ids, so they can answer through the relay.
        if (backend.IsStrata)
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(StaticModels.Json);
            return;
        }
        bool up = backend.Profile is not null
            && ((await backend.GetBackendContainerAsync()) is not null || await backend.IsBackendHealthyAsync());
        if (up)
        {
            await relay.RelayAsync(ctx, "GET", path, null, false, null, false);
            return;
        }
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(StaticModels.Json);
    }
}
