namespace ModelRouter.Relay;

// Optional protocol adapter hooks. When null the relay keeps the native
// OpenAI wire behavior (plain JSON errors and a transparent byte copy).
public sealed class RelayHandlers
{
    public Func<HttpContext, int, string, Task>? LocalError { get; init; }
    public Func<HttpContext, HttpResponseMessage, CancellationToken, Task>? Success { get; init; }
    public Func<HttpContext, int, byte[], CancellationToken, Task>? UpstreamError { get; init; }
}
