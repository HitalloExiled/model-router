using ModelRouter;
using Xunit;

public class SlotsTests
{
    // The old bug: range and max share the weights file, so a weights-only key
    // restored one geometry's dump into the other. The key must differ.
    [Fact] public void SameWeightsDifferentGeometryDifferentKey() =>
        Assert.NotEqual(Profiles.SlotKey("gguf-range", false), Profiles.SlotKey("gguf-max", false));

    [Fact] public void SlotKeyIsStable() =>
        Assert.Equal(Profiles.SlotKey("bonsai-quad128", false),
                     Profiles.SlotKey("bonsai-quad128", false));

    [Fact] public void DifferentFileDifferentKey() =>
        Assert.NotEqual(Profiles.SlotKey("gguf-speed", false), Profiles.SlotKey("gguf-range", false));

    [Fact] public void FamiliesDiffer() =>
        Assert.NotEqual(Profiles.SlotKey("gguf-range", false),
                        Profiles.SlotKey("bonsai-trio200", false));

    [Fact] public void MmprojIsPartOfTheKey() =>
        Assert.NotEqual(Profiles.SlotKey("bonsai-quad128", false),
                        Profiles.SlotKey("bonsai-quad128", true));

    [Fact] public void FallbackIsNamespaced()
    {
        var key = Profiles.SlotKey("bonsai-quad128", false);
        Assert.StartsWith("fallback-bonsai-", key);
        Assert.DoesNotContain("/", key);
        Assert.DoesNotContain(" ", key);
    }

    [Fact] public void FileNameShape()
    {
        var key = Profiles.SlotKey("gguf-duo", false);
        var n = Slots.FileName(key, 0);
        Assert.EndsWith("-slot0.bin", n);
        Assert.StartsWith(key, n);
        Assert.DoesNotContain("/", n);
    }

    [Fact] public void RestoreCandidates()
    {
        var key = Profiles.SlotKey("gguf-duo", false);
        var other = Profiles.SlotKey("gguf-quad", false);
        var names = new[]
        {
            Slots.FileName(key, 0), Slots.FileName(key, 1), Slots.FileName(key, 0),
            Slots.FileName(other, 3), "unrelated.bin",
        };
        var got = Slots.RestoreCandidates(key, 2, names);
        Assert.Equal(new[] { (0, Slots.FileName(key, 0)), (1, Slots.FileName(key, 1)) },
                     got.ToArray());
    }

    [Fact] public void RestoreCandidatesRespectsSlotCount()
    {
        var key = Profiles.SlotKey("gguf-duo", false);
        var names = new[] { Slots.FileName(key, 0), Slots.FileName(key, 1) };
        Assert.Empty(Slots.RestoreCandidates(key, 0, names));
        Assert.Single(Slots.RestoreCandidates(key, 1, names));
    }

    [Fact] public void ToSaveFilters()
    {
        var got = Slots.ToSave(new[] { new SlotSaveInfo(2, false, 5000), new SlotSaveInfo(0, true, 9000), new SlotSaveInfo(1, false, 100) });
        Assert.Equal(new[] { 2 }, got);
    }
}