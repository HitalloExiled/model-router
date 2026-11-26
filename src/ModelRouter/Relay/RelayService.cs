using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace ModelRouter.Relay;

public sealed class RelayService
{
    private static long _seq;

    private readonly BackendManager _backend;
    private readonly UpstreamForwarder _forwarder;

    public RelayService(BackendManager backend, UpstreamForwarder forwarder)
    {
        _backend = backend;
        _forwarder = forwarder;
    }

    public async Task RelayAsync(HttpContext ctx, string method, string path,
        string? profile, bool wantMmproj, byte[]? body, bool retryable)
    {
        long rid = Interlocked.Increment(ref _seq);
        var clock = Stopwatch.StartNew();
        JsonObject? decoded = null;
        if (retryable && body is { Length: > 0 })
        {
            try { decoded = JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject; }
            catch { }
        }
        if (decoded is not null && body is not null)
        {
            int msgs = (decoded["messages"] as JsonArray)?.Count ?? 0;
            string model = decoded["model"] is JsonValue mv && mv.TryGetValue<string>(out var m)
                ? m : "-";
            Log($"[req {rid}] start fp={Gate.BodyHash(body)} "
                + $"pfx={Gate.Short(Gate.PromptPrefixKey(decoded, profile))} "
                + $"bytes={body.Length} msgs={msgs} est={(int)(body.Length / 3.5)} "
                + $"profile={profile ?? "-"} model={model}");
        }
        if (!await _backend.BeginAsync(profile, wantMmproj))
        {
            string pj = profile is null ? "null" : $"\"{profile}\"";
            ctx.Response.StatusCode = 502;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync($"{{\"error\": \"backend profile {pj} failed to start\"}}");
            Log($"[req {rid}] done status=502 dur={clock.Elapsed.TotalSeconds:F1}s");
            return;
        }
        try
        {
            // Gate only chat/messages POST: an arrival may be held while another
            // slot prefills. Parsing is best effort; a bad body must not fail it.
            if (decoded is not null && body is not null)
                await _backend.AdmitPrefillAsync(decoded, body, profile);
            await _forwarder.ForwardAsync(ctx, method, path, body, retryable);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[relay] {ex}");
            try
            {
                ctx.Response.StatusCode = 502;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("{\"error\": \"backend error\"}");
            }
            catch { }
        }
        finally
        {
            await _backend.EndAsync();
            Log($"[req {rid}] done status={ctx.Response.StatusCode} dur={clock.Elapsed.TotalSeconds:F1}s");
        }
    }

    private static void Log(string msg)
        => Console.WriteLine($"[router {DateTime.Now:HH:mm:ss}] {msg}");
}