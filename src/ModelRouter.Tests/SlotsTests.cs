using Xunit;

namespace ModelRouter.Tests;

public class SlotsTests
{
    private static readonly int[] SavedSlotIds = { 2 };

    // The old bug: 1x96k and 1x256k share the weights file, so a weights-only key
    // restored one geometry's dump into the other. The key must differ.
    [Fact] public void SameWeightsDifferentGeometryDifferentKey() =>
        Assert.NotEqual(Profiles.SlotKey("qwen3.8:IQ3_S-gsq-rco:1x96k", false), Profiles.SlotKey("qwen3.8:IQ3_S-gsq-rco:1x256k", false));

    [Fact] public void SlotKeyIsStable() =>
        Assert.Equal(Profiles.SlotKey("bonsai-2.5:PTQ1_0-mtp:4x128k", false),
                     Profiles.SlotKey("bonsai-2.5:PTQ1_0-mtp:4x128k", false));

    [Fact] public void DifferentFileDifferentKey() =>
        Assert.NotEqual(Profiles.SlotKey("qwen3.8:IQ3_S-gsq-rco:1x64k", false), Profiles.SlotKey("qwen3.8:IQ3_S-gsq-rco:1x96k", false));

    [Fact] public void FamiliesDiffer() =>
        Assert.NotEqual(Profiles.SlotKey("qwen3.8:IQ3_S-gsq-rco:1x96k", false),
                        Profiles.SlotKey("bonsai-2.5:PTQ1_0-mtp:3x200k", false));

    [Fact] public void MmprojIsPartOfTheKey() =>
        Assert.NotEqual(Profiles.SlotKey("bonsai-2.5:PTQ1_0-mtp:4x128k", false),
                        Profiles.SlotKey("bonsai-2.5:PTQ1_0-mtp:4x128k", true));

    [Fact] public void FallbackIsNamespaced()
    {
        var key = Profiles.SlotKey("bonsai-2.5:PTQ1_0-mtp:4x128k", false);
        Assert.StartsWith("fallback-bonsai-", key);
        Assert.DoesNotContain("/", key);
        Assert.DoesNotContain(" ", key);
    }

    [Fact] public void FileNameShape()
    {
        var key = Profiles.SlotKey("qwen3.8:IQ3_S-gsq-rco:2x96k", false);
        var n = Slots.FileName(key, 0);
        Assert.EndsWith("-slot0.bin", n);
        Assert.StartsWith(key, n);
        Assert.DoesNotContain("/", n);
    }

    [Fact] public void RestoreCandidates()
    {
        var key = Profiles.SlotKey("qwen3.8:IQ3_S-gsq-rco:2x96k", false);
        var other = Profiles.SlotKey("qwen3.8:IQ3_S-gsq-rco:4x64k", false);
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
        var key = Profiles.SlotKey("qwen3.8:IQ3_S-gsq-rco:2x96k", false);
        var names = new[] { Slots.FileName(key, 0), Slots.FileName(key, 1) };
        Assert.Empty(Slots.RestoreCandidates(key, 0, names));
        Assert.Single(Slots.RestoreCandidates(key, 1, names));
    }

    [Fact] public void ToSaveFilters()
    {
        var got = Slots.ToSave(new[] { new SlotSaveInfo(2, false, 5000), new SlotSaveInfo(0, true, 9000), new SlotSaveInfo(1, false, 100) });
        Assert.Equal(SavedSlotIds, got);
    }

    // A failed save may leave a truncated dump. Discard only when the attempt
    // created or rewrote the file; a failure before the write keeps the old one.
    [Fact] public void DiscardFailedSaveOnlyWhenTouched()
    {
        var t = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        Assert.True(Slots.DiscardFailedSave(null, t));
        Assert.True(Slots.DiscardFailedSave(t, t.AddSeconds(1)));
        Assert.False(Slots.DiscardFailedSave(t, t));
        Assert.False(Slots.DiscardFailedSave(t, null));
    }

    // Only a 400 is a definitive "this dump cannot restore here"; transient
    // errors (503 during shutdown, 429) must keep the file.
    [Fact] public void DiscardInvalidRestoreOnly400()
    {
        Assert.True(Slots.DiscardInvalidRestore(400));
        Assert.False(Slots.DiscardInvalidRestore(503));
        Assert.False(Slots.DiscardInvalidRestore(429));
        Assert.False(Slots.DiscardInvalidRestore(0));
    }

    [Fact] public void TryDeleteRemovesOnlyExisting()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mr-slots-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string name = "k-slot0.bin";
            string path = Path.Combine(dir, name);
            Assert.False(Slots.TryDelete(dir, name));
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            Assert.True(Slots.TryDelete(dir, name));
            Assert.False(File.Exists(path));
            Assert.False(Slots.TryDelete(dir, name));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // /health reports the cache footprint: only dumps count, a missing dir is
    // an empty cache rather than an error.
    [Fact] public void SummarizeCountsOnlyDumps()
    {
        Assert.Equal((0, 0L), Slots.Summarize(Path.Combine(Path.GetTempPath(), "mr-missing-" + Guid.NewGuid().ToString("N"))));
        string dir = Path.Combine(Path.GetTempPath(), "mr-slots-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "a-slot0.bin"), new byte[10]);
            File.WriteAllBytes(Path.Combine(dir, "b-slot1.bin"), new byte[5]);
            File.WriteAllText(Path.Combine(dir, "notes.txt"), "ignored");
            Assert.Equal((2, 15L), Slots.Summarize(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}