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

    // OpenCode stamps every request with the same opaque session id under all
    // of these names; any client that provides one is identified. Without one
    // the rid in the log is enough to tell the requests apart.
    private static readonly string[] SessionHeaders =
    {
        "x-opencode-session", "x-opencode-session-id", "x-session-id", "x-session-affinity",
    };

    private const int SessionMaxLength = 64;

    private readonly BackendManager _backend;
    private readonly UpstreamForwarder _forwarder;
    private readonly ModelFight _fight;

    public RelayService(BackendManager backend, UpstreamForwarder forwarder, ModelFight fight)
    {
        _backend = backend;
        _forwarder = forwarder;
        _fight = fight;
    }

    public async Task RelayAsync(HttpContext ctx, string method, string path,
        string? profile, bool wantMmproj, byte[]? body, bool retryable, string? effort = null,
        RelayHandlers? handlers = null)
    {
        long rid = Interlocked.Increment(ref _seq);
        var clock = Stopwatch.StartNew();
        string? session = ClientSession(ctx);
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
                + $"model={model} sid={session ?? "-"}"
                + (effort is null ? "" : $" {effort}"));
        }

        // Model fighting: another request in flight with a different profile
        // would pay a drain + swap while this one streams. Fail fast with the
        // same shape as the memory floor, without touching the backend.
        var start = _fight.TryStart(rid, session, profile, DateTime.UtcNow);
        if (!start.Started)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            ctx.Response.Headers.RetryAfter = "30";
            ctx.Response.ContentType = "application/json";
            string fightMessage = $"model fighting: another session is using "
                + $"{start.BlockerProfile}; retry shortly";
            if (handlers?.LocalError is { } fightError)
            {
                await fightError(ctx, StatusCodes.Status503ServiceUnavailable, fightMessage);
            }
            else
            {
                var error = new JsonObject { ["error"] = fightMessage };
                await ctx.Response.WriteAsync(error.ToJsonString(JsonOptions));
            }
            Log($"[req {rid}] done status=503 engine={_backend.Engine} "
                + $"dur={clock.Elapsed.TotalSeconds:F1}s");
            return;
        }

        try
        {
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
                if (handlers?.LocalError is { } beginError)
                {
                    string message = begin switch
                    {
                        BeginStatus.Busy => "backend busy: the running tier is still serving",
                        BeginStatus.LowMemory => "host memory is below the floor: the backend was unloaded; retry shortly",
                        _ => $"backend profile {pj} failed to start",
                    };
                    await beginError(ctx, code, message);
                }
                else
                {
                    await ctx.Response.WriteAsync(error);
                }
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
                await _forwarder.ForwardAsync(ctx, method, path, body, retryable, bearer, handlers);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[relay] {ex}");
                try
                {
                    ctx.Response.StatusCode = 502;
                    ctx.Response.ContentType = "application/json";
                    if (handlers?.LocalError is { } relayError)
                        await relayError(ctx, 502, "backend error");
                    else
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
        finally
        {
            _fight.Finish(rid);
        }
    }

    private static string? ClientSession(HttpContext ctx)
    {
        foreach (string name in SessionHeaders)
        {
            string? value = ctx.Request.Headers[name].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(value)) continue;
            value = value.Trim();
            return value.Length <= SessionMaxLength ? value : value[..SessionMaxLength];
        }
        return null;
    }

    private static void Log(string msg)
        => Console.WriteLine($"[router {DateTime.Now:HH:mm:ss}] {msg}");
}