using Xunit;

namespace ModelRouter.Tests;

public class ModelFightTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
    private const string A = "qwen4:GSQ-RCO-IQ3_XXS:2x192k";
    private const string B = "qwen3.8:IQ3_S-gsq-rco:1x96k";
    private const string C = "qwen4:GSQ-RCO-IQ3_XXS:1x256k";

    private static ModelFight Monitor(bool enabled = true, int threshold = 3,
        int windowSec = 600, int episodeSec = 120)
        => new(new ModelFight.Options(enabled, TimeSpan.FromSeconds(windowSec),
            threshold, TimeSpan.FromSeconds(episodeSec)));

    [Fact]
    public void SameProfileParallelIsAllowed()
    {
        var fight = Monitor();
        Assert.True(fight.TryStart(1, "s1", A, T0).Started);
        Assert.True(fight.TryStart(2, "s2", A, T0.AddSeconds(1)).Started);
        var snap = fight.GetSnapshot(T0.AddSeconds(2));
        Assert.False(snap.Fighting);
        Assert.Equal(2, snap.InFlight.Count);
        Assert.Equal(0, snap.RejectsTotal);
    }

    [Fact]
    public void DifferentProfileConcurrentIsRejected()
    {
        var fight = Monitor();
        Assert.True(fight.TryStart(1, "s1", A, T0).Started);
        var rejected = fight.TryStart(2, "s2", B, T0.AddSeconds(1));
        Assert.False(rejected.Started);
        Assert.Equal(A, rejected.BlockerProfile);
        Assert.Equal("s1", rejected.BlockerSession);
        Assert.Equal(1, rejected.BlockerRid);
        var snap = fight.GetSnapshot(T0.AddSeconds(2));
        Assert.True(snap.Fighting);
        Assert.Equal("overlap", snap.Reason);
        Assert.Equal(1, snap.RejectsTotal);
        Assert.Equal(1, snap.ConflictsTotal);
        Assert.Single(snap.InFlight);
        Assert.Equal(A, snap.LastReject?.Resident);
        Assert.Equal(B, snap.LastReject?.Profile);
    }

    [Fact]
    public void SequentialSwitchIsAllowed()
    {
        var fight = Monitor();
        Assert.True(fight.TryStart(1, "s1", A, T0).Started);
        fight.Finish(1);
        Assert.True(fight.TryStart(2, "s1", B, T0.AddSeconds(5)).Started);
        Assert.False(fight.GetSnapshot(T0.AddSeconds(6)).Fighting);
    }

    [Fact]
    public void NullProfileIsIgnored()
    {
        var fight = Monitor();
        Assert.True(fight.TryStart(1, null, null, T0).Started);
        Assert.True(fight.TryStart(2, "s2", B, T0.AddSeconds(1)).Started);
        var snap = fight.GetSnapshot(T0.AddSeconds(2));
        Assert.Single(snap.InFlight);
        Assert.Equal(B, snap.InFlight[0].Profile);
        Assert.Equal(0, snap.RejectsTotal);
    }

    [Fact]
    public void IdleSessionReturningDuringOtherProfileIsRejected()
    {
        // Session A was idle; session B took the backend. A returns while B is
        // still streaming: fail-fast 503, accepted behaviour.
        var fight = Monitor();
        Assert.True(fight.TryStart(1, "sA", A, T0).Started);
        fight.Finish(1);
        Assert.True(fight.TryStart(2, "sB", B, T0.AddSeconds(10)).Started);
        Assert.False(fight.TryStart(3, "sA", A, T0.AddSeconds(12)).Started);
        // Once B is idle, A may switch normally again.
        fight.Finish(2);
        Assert.True(fight.TryStart(4, "sA", A, T0.AddSeconds(20)).Started);
    }

    [Fact]
    public void KillSwitchDisablesDetectionAndRejection()
    {
        var fight = Monitor(enabled: false);
        Assert.True(fight.TryStart(1, "s1", A, T0).Started);
        Assert.True(fight.TryStart(2, "s2", B, T0.AddSeconds(1)).Started);
        fight.SwapStarting(A, B, 0, T0.AddSeconds(2));
        var snap = fight.GetSnapshot(T0.AddSeconds(3));
        Assert.False(snap.Enabled);
        Assert.False(snap.Fighting);
        Assert.Equal(0, snap.RejectsTotal);
        Assert.Equal(0, snap.SwapsTotal);
    }

    [Fact]
    public void SnapshotClearsOverlapAfterEpisodeHold()
    {
        var fight = Monitor(episodeSec: 120);
        Assert.True(fight.TryStart(1, "s1", A, T0).Started);
        Assert.False(fight.TryStart(2, "s2", B, T0.AddSeconds(1)).Started);
        Assert.True(fight.GetSnapshot(T0.AddSeconds(60)).Fighting);
        var later = fight.GetSnapshot(T0.AddSeconds(122));
        Assert.False(later.Fighting);
        Assert.Null(later.Reason);
        Assert.Equal(1, later.RejectsTotal);
    }

    [Fact]
    public void ThrashStartsAtThreshold()
    {
        var fight = Monitor(threshold: 3, windowSec: 600);
        for (int i = 0; i < 3; i++)
        {
            string from = i % 2 == 0 ? A : B;
            string to = i % 2 == 0 ? B : A;
            fight.SwapStarting(from, to, 0, T0.AddSeconds(i * 10));
            fight.SwapFinished(from, to, true, 4, T0.AddSeconds(i * 10 + 5));
        }
        var snap = fight.GetSnapshot(T0.AddSeconds(40));
        Assert.True(snap.Thrash.Active);
        Assert.Equal(3, snap.Thrash.Swaps);
        Assert.Equal(3, snap.SwapsTotal);
        Assert.True(snap.Fighting);
        Assert.Equal("thrash", snap.Reason);
    }

    [Fact]
    public void ThrashExpiresWithWindow()
    {
        var fight = Monitor(threshold: 3, windowSec: 600);
        for (int i = 0; i < 3; i++)
        {
            string from = i % 2 == 0 ? A : B;
            string to = i % 2 == 0 ? B : A;
            fight.SwapStarting(from, to, 0, T0.AddSeconds(i * 10));
            fight.SwapFinished(from, to, true, 4, T0.AddSeconds(i * 10 + 5));
        }
        Assert.True(fight.GetSnapshot(T0.AddSeconds(31)).Thrash.Active);
        Assert.False(fight.GetSnapshot(T0.AddSeconds(700)).Thrash.Active);
        Assert.Equal(3, fight.GetSnapshot(T0.AddSeconds(700)).SwapsLastHour);
    }

    [Fact]
    public void BlockingSwapAndLastSwapAreVisible()
    {
        var fight = Monitor();
        fight.SwapStarting(A, C, 1, T0);
        fight.SwapFinished(A, C, true, 2.5, T0.AddSeconds(3));
        var snap = fight.GetSnapshot(T0.AddSeconds(3));
        Assert.Equal(1, snap.BlockingSwapsTotal);
        Assert.Equal(1, snap.SwapsTotal);
        Assert.Equal(A, snap.LastSwap?.From);
        Assert.Equal(C, snap.LastSwap?.To);
        Assert.Equal(2.5, snap.LastSwap?.WaitedSec);
        Assert.True(snap.LastSwap?.Drained);
        Assert.Equal("tier", snap.LastSwap?.Kind);
    }

    [Fact]
    public void BusyIsCounted()
    {
        var fight = Monitor();
        fight.Busy();
        fight.Busy();
        Assert.Equal(2, fight.GetSnapshot(T0).BusyTotal);
    }

    [Fact]
    public void InFlightAgeUsesInjectedNow()
    {
        var fight = Monitor();
        Assert.True(fight.TryStart(1, "s1", A, T0).Started);
        var snap = fight.GetSnapshot(T0.AddSeconds(12.5));
        Assert.Single(snap.InFlight);
        Assert.Equal(12.5, snap.InFlight[0].AgeSec);
    }
}