using ModelRouter.Configuration;
using ModelRouter.Http;

namespace ModelRouter.Relay;

public sealed class UpstreamForwarder
{
    private readonly HttpClient _http;
    public UpstreamForwarder(HttpClient http) => _http = http;

    public async Task ForwardAsync(HttpContext ctx, string method, string path, byte[]? body,
        bool retryable, string? bearer = null, RelayHandlers? handlers = null)
    {
        var ct = ctx.RequestAborted;
        for (int attempt = 0; attempt <= RouterDefaults.MaxRetries; attempt++)
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), path);
            foreach (var header in ctx.Request.Headers)
            {
                if (HeaderPolicy.IsSkipped(header.Key)) continue;
                // The backend key is the router's, not the client's: drop the
                // incoming Authorization and inject the one for this engine.
                if (bearer is not null
                    && header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    foreach (var v in header.Value) req.Headers.Add(header.Key, v);
                }
                catch (Exception ex)
                {
                    // A single rejected header must not fail the whole turn.
                    Console.WriteLine($"[relay] dropped header '{header.Key}': {ex.Message}");
                }
            }
            if (bearer is not null)
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearer}");
            if (body is { Length: > 0 })
            {
                var content = new ByteArrayContent(body);
                content.Headers.Add("Content-Type", ctx.Request.ContentType ?? "application/json");
                req.Content = content;
            }

            HttpResponseMessage? resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Client went away while waiting for the first byte.
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[relay] forward failed: {ex}");
                await WriteLocalErrorAsync(ctx, handlers, 502, "cannot connect to backend");
                return;
            }

            using (resp)
            {
                if ((int)resp.StatusCode == 200)
                {
                    if (handlers?.Success is { } success)
                        await success(ctx, resp, ct);
                    else
                        await ResponseStreamer.CopyAsync(ctx, resp, ct);
                    return;
                }

                byte[] errBody = await ResponseStreamer.ReadUpToAsync(resp.Content, 65536, ct);
                if (RetryPolicy.IsRetryable((int)resp.StatusCode, errBody, retryable, attempt))
                {
                    await Task.Delay(RetryPolicy.Wait(attempt), ct);
                    continue;
                }

                if (handlers?.UpstreamError is { } upstreamError)
                {
                    await upstreamError(ctx, (int)resp.StatusCode, errBody, ct);
                    return;
                }

                string ctype = resp.Headers.TryGetValues("Content-Type", out var ctv) ? ctv.First() : "application/octet-stream";
                ctx.Response.StatusCode = (int)resp.StatusCode;
                ctx.Response.ContentType = ctype;
                ctx.Response.Headers["Content-Length"] = errBody.Length.ToString();
                await ctx.Response.Body.WriteAsync(errBody.AsMemory(), ct);
                return;
            }
        }

        await WriteLocalErrorAsync(ctx, handlers, 502, "backend error");
    }

    private static async Task WriteLocalErrorAsync(HttpContext ctx, RelayHandlers? handlers,
        int status, string message)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        if (handlers?.LocalError is { } localError)
        {
            await localError(ctx, status, message);
            return;
        }
        await ctx.Response.WriteAsync($"{{\"error\": \"{message}\"}}");
    }
}
