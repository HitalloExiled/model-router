using ModelRouter.Chat;
using ModelRouter.Relay;

namespace ModelRouter.Endpoints;

public static class RouterEndpoints
{
    private static readonly string[] AllMethods =
        { "GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS" };

    private static readonly string[] ReadMethods = { "GET", "POST" };

    private static readonly string[] WriteMethods = { "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS" };

    public static IEndpointRouteBuilder MapRouterEndpoints(this IEndpointRouteBuilder app)
    {
        // The slot API can save/restore files on the backend and is never part
        // of the public surface: the router talks to it directly instead.
        app.MapMethods("/slots/{**rest}", AllMethods, ProxyEndpoint.ForbiddenAsync);

        app.MapGet("/health", (HttpContext ctx, BackendManager backend) =>
            HealthEndpoint.HandleAsync(ctx, backend));

        // The only supported way to stop the backend: it drains in-flight
        // streams, saves warm slots and then stops the container. A bare
        // `docker stop` skips the save and costs a full re-prefill on boot.
        app.MapPost("/admin/backend/stop", async (HttpContext ctx, BackendManager backend) =>
        {
            bool ok = await backend.StopBackendGracefulAsync();
            ctx.Response.StatusCode = ok ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(ok ? "{\"status\":\"stopped\"}" : "{\"status\":\"busy\"}");
        });

        app.MapGet("/v1/models", (HttpContext ctx, BackendManager backend, RelayService relay) =>
            ModelsEndpoint.HandleAsync(ctx, ctx.Request.Path.Value ?? "/v1/models", backend, relay));

        app.MapPost("/v1/chat/completions", (HttpContext ctx, ChatRequestProcessor processor, RelayService relay) =>
            ChatEndpoint.HandleAsync(ctx, processor, relay));

        app.MapPost("/v1/messages", (HttpContext ctx, ChatRequestProcessor processor, RelayService relay) =>
            ChatEndpoint.HandleAsync(ctx, processor, relay));

        app.MapMethods("/{**path}", ReadMethods, (HttpContext ctx, RelayService relay) =>
            ProxyEndpoint.ProxyAsync(ctx, relay));

        app.MapMethods("/{**path}", WriteMethods, (HttpContext ctx) =>
            ProxyEndpoint.NotImplementedAsync(ctx));

        return app;
    }
}
