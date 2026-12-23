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
        // The RequestDelegate overloads are used instead of the Delegate ones:
        // the Delegate form is annotated with RequiresUnreferencedCode and
        // RequiresDynamicCode (IL2026/IL3050) because it reflects over the
        // handler's parameters, and this project publishes with PublishAot.
        // Services are resolved from the request scope, exactly like the
        // Delegate form's parameter binding did.
        // The slot API can save/restore files on the backend and is never part
        // of the public surface: the router talks to it directly instead.
        app.MapMethods("/slots/{**rest}", AllMethods, ProxyEndpoint.ForbiddenAsync);

        app.MapGet("/health", (RequestDelegate)(ctx =>
            HealthEndpoint.HandleAsync(
                ctx, ctx.RequestServices.GetRequiredService<BackendManager>())));

        // The only supported way to stop the backend: it drains in-flight
        // streams, saves warm slots and then stops the container. A bare
        // `docker stop` skips the save and costs a full re-prefill on boot.
        app.MapPost("/admin/backend/stop", (RequestDelegate)(async ctx =>
        {
            var backend = ctx.RequestServices.GetRequiredService<BackendManager>();
            bool ok = await backend.StopBackendGracefulAsync();
            ctx.Response.StatusCode = ok ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(ok ? "{\"status\":\"stopped\"}" : "{\"status\":\"busy\"}");
        }));

        app.MapGet("/v1/models", (RequestDelegate)(ctx =>
            ModelsEndpoint.HandleAsync(
                ctx, ctx.Request.Path.Value ?? "/v1/models",
                ctx.RequestServices.GetRequiredService<BackendManager>(),
                ctx.RequestServices.GetRequiredService<RelayService>())));

        app.MapPost("/v1/chat/completions", (RequestDelegate)(ctx =>
            ChatEndpoint.HandleAsync(
                ctx,
                ctx.RequestServices.GetRequiredService<ChatRequestProcessor>(),
                ctx.RequestServices.GetRequiredService<RelayService>())));

        app.MapPost("/v1/messages", (RequestDelegate)(ctx =>
            ChatEndpoint.HandleAsync(
                ctx,
                ctx.RequestServices.GetRequiredService<ChatRequestProcessor>(),
                ctx.RequestServices.GetRequiredService<RelayService>())));
        app.MapPost("/v1beta/models/{**rest}", (RequestDelegate)(ctx =>
            GeminiEndpoint.HandleAsync(
                ctx,
                ctx.RequestServices.GetRequiredService<ChatRequestProcessor>(),
                ctx.RequestServices.GetRequiredService<RelayService>())));
        app.MapPost("/v1/models/{**rest}", (RequestDelegate)(ctx =>
            GeminiEndpoint.HandleAsync(
                ctx,
                ctx.RequestServices.GetRequiredService<ChatRequestProcessor>(),
                ctx.RequestServices.GetRequiredService<RelayService>())));

        app.MapMethods("/{**path}", ReadMethods, (RequestDelegate)(ctx =>
            ProxyEndpoint.ProxyAsync(
                ctx, ctx.RequestServices.GetRequiredService<RelayService>())));

        app.MapMethods("/{**path}", WriteMethods, (RequestDelegate)(ctx =>
            ProxyEndpoint.NotImplementedAsync(ctx)));

        return app;
    }
}
