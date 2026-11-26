using ModelRouter;
using Xunit;

public class ProfilesTests
{
    [Fact] public void EveryProfileHasTables()
    {
        foreach (var p in Profiles.ProfilesSet)
        {
            Assert.True(Profiles.Windows.ContainsKey(p), $"no window for {p}");
            Assert.True(Profiles.Slots.ContainsKey(p), $"no slot count for {p}");
            Assert.True(Profiles.Speed.ContainsKey(p), $"no speed for {p}");
        }
    }

    [Fact] public void EveryGgufProfileHasFile()
    {
        foreach (var p in Profiles.GgufAll)
            Assert.True(Profiles.GgufFiles.ContainsKey(p), $"no file for {p}");
    }

    [Fact] public void FlashNextIsOwnFamily()
    {
        Assert.Equal("flashnext", Profiles.Family(Profiles.FlashNext));
        Assert.NotEqual(Profiles.Family("gguf-range"), Profiles.Family(Profiles.FlashNext));
    }

    [Fact] public void FlashNextNotVisionCapable()
    {
        Assert.DoesNotContain(Profiles.FlashNext, Profiles.VisionCapable);
        Assert.Contains("gguf-vision", Profiles.VisionCapable);
    }

    [Fact] public void FlashNextSlotCacheIsolated()
    {
        Assert.NotEqual(Profiles.WeightsKey("gguf-range"), Profiles.WeightsKey(Profiles.FlashNext));
        Assert.Equal(204800, Profiles.Windows[Profiles.FlashNext]);
        Assert.Equal(1, Profiles.Slots[Profiles.FlashNext]);
    }
}
