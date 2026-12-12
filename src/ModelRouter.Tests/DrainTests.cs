using Xunit;

namespace ModelRouter.Tests;

public class DrainTests
{
    private sealed class Counter
    {
        private int _value;
        public Counter(int value) => _value = value;
        public int Get() => Volatile.Read(ref _value);
        public void Set(int value) => Volatile.Write(ref _value, value);
    }

    [Fact]
    public async Task NoInFlightReturnsImmediately()
    {
        Assert.True(await Drain.WaitAsync(
            () => 0, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public async Task WaitsUntilInFlightReachesZero()
    {
        var active = new Counter(2);
        var wait = Drain.WaitAsync(active.Get, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted);
        active.Set(0);
        Assert.True(await wait);
    }

    [Fact]
    public async Task TimesOutWithoutStopping()
    {
        var log = new List<string>();
        bool ok = await Drain.WaitAsync(
            () => 1, TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(5), log.Add);
        Assert.False(ok);
        Assert.Contains(log, line => line.StartsWith("drain: timeout"));
    }
}