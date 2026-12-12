using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelRouter.Relay;

public sealed class RelayService
{
    private static long _seq;

    // Same escaping as Effort.Normalize: rewriting just the model field must
    // not turn '+' or non-ASCII prompt text into \uXXXX escapes.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly BackendManager _backend;
    private readonly UpstreamForwarder _forwarder;

    public RelayService(BackendManager backend, UpstreamForwarder forwarder)
    {
        _backend = backend;
        _forwarder = forwarder;
    }

    public async Task RelayAsync(HttpContext ctx, string method, string path,
        string? profile, bool wantMmproj, byte[]? body, bool retryable, string? effort = null)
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
                + $"profile={profile ?? "-"} "
                + $"engine={(profile is null ? _backend.Engine : Engines.Plan(profile).Effective)} "
                + $"model={model}"
                + (effort is null ? "" : $" {effort}"));
        }
        var begin = await _backend.BeginAsync(profile, wantMmproj);
        if (begin != BeginStatus.Ok)
        {
            string pj = profile is null ? "null" : $"\"{profile}\"";
            // Busy (drain timeout) and LowMemory (host under the floor) are
            // transient: 503 + Retry-After. A failed boot is a 502.
            int code = begin is BeginStatus.Busy or BeginStatus.LowMemory ? 503 : 502;
            ctx.Response.StatusCode = code;
            if (begin is BeginStatus.Busy or BeginStatus.LowMemory)
                ctx.Response.Headers.RetryAfter = "30";
            ctx.Response.ContentType = "application/json";
            string error = begin switch
            {
                BeginStatus.Busy =>
                    "{\"error\": \"backend busy: the running tier is still serving\"}",
                BeginStatus.LowMemory =>
                    "{\"error\": \"host memory is below the floor: the backend was unloaded; retry shortly\"}",
                _ => $"{{\"error\": \"backend profile {pj} failed to start\"}}",
            };
            await ctx.Response.WriteAsync(error);
            Log($"[req {rid}] done status={code} engine={_backend.Engine} "
                + $"dur={clock.Elapsed.TotalSeconds:F1}s");
            return;
        }

        // Strata owns a single internal model id and its own bearer key. The
        // public catalog id stays what the client sent; only the upstream body
        // is rewritten and the key replaces the client Authorization.
        string? bearer = null;
        if (_backend.IsStrata)
        {
            bearer = _backend.ApiKey;
            if (decoded is not null && body is not null && profile is not null
                && Profiles.StrataModelId(profile) is { } internalId)
            {
                decoded["model"] = internalId;
                body = Encoding.UTF8.GetBytes(decoded.ToJsonString(JsonOptions));
            }
        }
        try
        {
            // Gate only chat/messages POST: an arrival may be held while another
            // slot prefills. Parsing is best effort; a bad body must not fail it.
            if (decoded is not null && body is not null)
                await _backend.AdmitPrefillAsync(decoded, body, profile);
            await _forwarder.ForwardAsync(ctx, method, path, body, retryable, bearer);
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
            Log($"[req {rid}] done status={ctx.Response.StatusCode} engine={_backend.Engine} "
                + $"dur={clock.Elapsed.TotalSeconds:F1}s");
        }
    }

    private static void Log(string msg)
        => Console.WriteLine($"[router {DateTime.Now:HH:mm:ss}] {msg}");
}