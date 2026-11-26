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

    [Fact] public void VisionCapableCoversEveryTier()
    {
        Assert.Contains("gguf-vision", Profiles.VisionCapable);
        foreach (var p in Profiles.ProfilesSet)
            Assert.Contains(p, Profiles.VisionCapable);
    }
}
