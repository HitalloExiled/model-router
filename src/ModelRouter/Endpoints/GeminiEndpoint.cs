using System.Text;
using System.Text.Json.Nodes;
using ModelRouter.Chat;
using ModelRouter.Gemini;
using ModelRouter.Http;
using ModelRouter.Relay;

namespace ModelRouter.Endpoints;

public static class GeminiEndpoint
{
    public static async Task HandleAsync(HttpContext ctx, ChatRequestProcessor processor, RelayService relay)
    {
        string path = ctx.Request.Path.Value ?? "";
        if (!GeminiTranslator.TryParsePath(path, out var target))
        {
            await WriteErrorAsync(ctx, 404, "not found", ctx.RequestAborted);
            return;
        }
        bool stream;
        if (target.Action == "streamGenerateContent")
            stream = true;
        else if (target.Action == "generateContent")
            stream = false;
        else
        {
            await WriteErrorAsync(ctx, 404, $"unsupported action: {target.Action}", ctx.RequestAborted);
            return;
        }

        byte[] raw = await RequestBodyReader.ReadAsync(ctx.Request);
        JsonObject? gemini = null;
        try
        {
            if (raw.Length > 0)
                gemini = JsonNode.Parse(Encoding.UTF8.GetString(raw)) as JsonObject;
        }
        catch
        {
            // Reported below as INVALID_ARGUMENT.
        }
        if (gemini is null)
        {
            await WriteErrorAsync(ctx, 400, "invalid JSON request body", ctx.RequestAborted);
            return;
        }

        JsonObject chat = GeminiTranslator.ToChatRequest(gemini, target.Model, stream);
        byte[] chatBody = Encoding.UTF8.GetBytes(GeminiTranslator.Serialize(chat));
        var plan = processor.Process("/v1/chat/completions", chatBody);

        var handlers = new RelayHandlers
        {
            LocalError = (c, status, message) => WriteErrorAsync(c, status, message, c.RequestAborted),
            Success = (c, resp, ct) => stream
                ? GeminiTranslator.WriteStreamAsync(c, resp, target.Model, ct)
                : GeminiTranslator.WriteJsonAsync(c, resp, target.Model, ct),
            UpstreamError = WriteUpstreamErrorAsync,
        };
        await relay.RelayAsync(ctx, "POST", "/v1/chat/completions",
            plan.Profile, plan.WantMmproj, plan.Body, true, plan.Effort, handlers);
    }

    private static async Task WriteErrorAsync(HttpContext ctx, int status, string message,
        CancellationToken ct)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(Encoding.UTF8.GetString(GeminiTranslator.ErrorBody(status, message)), ct);
    }

    private static async Task WriteUpstreamErrorAsync(HttpContext ctx, int status, byte[] body,
        CancellationToken ct)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        byte[] error = GeminiTranslator.ErrorBodyFromUpstream(status, body);
        await ctx.Response.WriteAsync(Encoding.UTF8.GetString(error), ct);
    }
}
