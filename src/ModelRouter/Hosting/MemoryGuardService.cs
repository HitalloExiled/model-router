namespace ModelRouter.Hosting;

// Samples host memory and unloads an idle backend when MemAvailable crosses
// the floor. The admission path (BackendManager.BeginAsync) refuses new work
// on the same condition; this service is the proactive half.
public sealed class MemoryGuardService : BackgroundService
{
    private readonly BackendManager _backend;
    public MemoryGuardService(BackendManager backend) => _backend = backend;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => _backend.MemoryWatchAsync(stoppingToken);
}