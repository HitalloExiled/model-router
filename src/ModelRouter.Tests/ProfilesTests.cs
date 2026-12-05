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

    [Fact] public void EveryQwen4ProfileHasFile()
    {
        foreach (var p in Profiles.Qwen4All)
            Assert.True(Profiles.Qwen4Files.ContainsKey(p), $"no file for {p}");
    }

    [Fact] public void Qwen4FamilyWindowAndSlotKey()
    {
        Assert.Equal("qwen4", Profiles.Family("qwen4-iq4xs-64k"));
        Assert.Equal("qwen4", Profiles.Family("qwen4-iq3xxs-256k"));
        Assert.Equal(65536, Profiles.Windows["qwen4-iq4xs-64k"]);
        Assert.Equal(262144, Profiles.Windows["qwen4-iq3xxs-256k"]);
        Assert.Equal(1, Profiles.Slots["qwen4-iq4xs-64k"]);
        Assert.StartsWith("fallback-qwen4-", Profiles.SlotKey("qwen4-iq4xs-64k", false));
    }
}
