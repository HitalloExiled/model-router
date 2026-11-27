namespace ModelRouter;

// A tier change stops the backend, which aborts every stream still reading
// from it. The swap holds the router lock, so no new request can be admitted:
// wait for the in-flight ones to finish before the stop. Returns false when the
// deadline expires, leaving the resident backend untouched.
public static class Drain
{
    public static async Task<bool> WaitAsync(
        Func<int> active, TimeSpan timeout, TimeSpan poll, Action<string>? log = null)
    {
        int n = active();
        if (n <= 0) return true;
        var started = DateTime.UtcNow;
        log?.Invoke($"drain: {n} in-flight request(s)");
        while ((n = active()) > 0)
        {
            if (DateTime.UtcNow - started >= timeout)
            {
                log?.Invoke($"drain: timeout after {timeout.TotalSeconds:F0}s with {n} in-flight");
                return false;
            }
            await Task.Delay(poll);
        }
        log?.Invoke($"drain: clear after {(DateTime.UtcNow - started).TotalSeconds:F1}s");
        return true;
    }
}