namespace ModelRouter.Http;

public static class ResponseStreamer
{
    // ct is the client connection: when it fires the caller has gone away, so
    // stop reading the upstream. Disposing the response then drops the upstream
    // connection, which is what makes llama-server cancel the slot instead of
    // burning the GPU on an orphaned prefill.
    public static async Task CopyAsync(HttpContext ctx, HttpResponseMessage resp, CancellationToken ct = default)
    {
        var contentType = resp.Content?.Headers.ContentType?.MediaType ?? "application/octet-stream";
        ctx.Response.ContentType = contentType;
        bool isSse = contentType == "text/event-stream";
        if (!isSse && resp.Content is not null
            && resp.Content.Headers.TryGetValues("Content-Length", out var len))
            ctx.Response.Headers["Content-Length"] = len.First();

        try
        {
            var stream = await resp.Content!.ReadAsStreamAsync(ct);
            if (isSse)
            {
                var reader = new StreamReader(stream);
                string? line;
                while ((line = await reader.ReadLineAsync(ct)) is not null)
                {
                    await ctx.Response.WriteAsync(line + "\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
            else
            {
                var buf = new byte[65536];
                int n;
                while ((n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
                {
                    await ctx.Response.Body.WriteAsync(buf.AsMemory(0, n), ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client gave up mid-stream; nothing to write and no one to write to.
        }
        catch (Exception)
        {
            // A write to a closed client socket and an upstream reset look the
            // same here; the caller has nothing useful left to do either way.
        }
    }

    public static async Task<byte[]> ReadUpToAsync(HttpContent? content, int max, CancellationToken ct = default)
    {
        if (content is null) return Array.Empty<byte>();
        using var ms = new MemoryStream();
        var buf = new byte[Math.Min(8192, max)];
        int total = 0;
        int n;
        using var stream = await content.ReadAsStreamAsync(ct);
        while (total < max && (n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
        {
            int toCopy = Math.Min(n, max - total);
            ms.Write(buf, 0, toCopy);
            total += toCopy;
        }
        return ms.ToArray();
    }
}