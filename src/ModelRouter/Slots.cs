
namespace ModelRouter;

// Slot-cache helpers: a dump belongs to a boot geometry, not to a weights file.
// The key (launcher --slot-key or the namespaced Profiles.SlotKey fallback)
// covers weights, n_parallel, per-slot ctx, KV type, FA, kv-unified, spec, mmproj
// and build. Restoring a dump from a different geometry used to fail with
// n_stream mismatch, silently leaving the slot cold.
public static class Slots
{
    // Below this many tokens a re-prefill is cheaper than touching the disk.
    public static int SaveMin =>
        int.Parse(Environment.GetEnvironmentVariable("MODEL_ROUTER_SLOT_SAVE_MIN") ?? "2048");

    // Safe for the server's fs_validate_filename (no separators, no "..",
    // < 255 chars). The key already namespaces family and geometry.
    public static string FileName(string key, int slotId)
        => $"{key}-slot{slotId}.bin";

    // (slot id, filename) pairs to restore into a freshly booted profile.
    // Only slots the resolved boot geometry actually has are returned;
    // duplicate names collapse to their first occurrence (python dict.fromkeys).
    public static List<(int SlotId, string Name)> RestoreCandidates(
        string key, int nSlots, IEnumerable<string> names)
    {
        if (nSlots <= 0)
            return new List<(int, string)>();
        var wanted = new Dictionary<string, int>();
        for (int i = 0; i < nSlots; i++)
            wanted[FileName(key, i)] = i;
        var result = new List<(int SlotId, string Name)>();
        var seen = new HashSet<string>();
        foreach (var name in names)
        {
            if (!seen.Add(name)) continue;
            if (wanted.TryGetValue(name, out int id))
                result.Add((id, name));
        }
        return result;
    }

    // Slot ids worth persisting before a stop: idle and carrying a prompt.
    public static List<int> ToSave(IEnumerable<SlotSaveInfo>? slots)
    {
        var ids = new List<int>();
        if (slots is null) return ids;
        foreach (var s in slots)
        {
            if (s.Proc) continue;
            if ((s.PromptLen ?? 0) < SaveMin) continue;
            ids.Add(s.Id);
        }
        ids.Sort();
        return ids;
    }

    // A failed save can leave a truncated dump behind. Discard it only when the
    // attempt created or rewrote the file; a failure before the write starts
    // must not destroy the previous good dump. Pure.
    public static bool DiscardFailedSave(DateTime? beforeUtc, DateTime? afterUtc)
        => afterUtc is not null && (beforeUtc is null || afterUtc > beforeUtc);

    // A restore the server rejected as invalid (400) can never succeed for this
    // geometry: a truncated/foreign dump or a KV that cannot hold it. Dropping
    // it stops every boot from retrying the same broken file. 503/other
    // transient failures keep the dump. Pure.
    public static bool DiscardInvalidRestore(int statusCode) => statusCode == 400;

    // Unlink a dump (or a failed/partial one). Returns false when there was
    // nothing to delete or the unlink failed; never throws.
    public static bool TryDelete(string dir, string name, Action<string>? log = null)
    {
        try
        {
            string path = Path.Combine(dir, name);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            log?.Invoke($"slot cache discarded {name}");
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Decide which files to unlink to get under the cap (oldest first). Pure:
    // the caller does the unlink.
    public static List<string> PrunePlan(
        IEnumerable<(string Path, long Size, DateTime Mtime)> files,
        long capBytes,
        ISet<string> keep)
    {
        var list = files.ToList();
        long total = list.Sum(f => f.Size);
        var plan = new List<string>();
        if (total <= capBytes) return plan;
        foreach (var f in list.OrderBy(f => f.Mtime))
        {
            if (total <= capBytes) break;
            if (keep.Contains(Path.GetFileName(f.Path))) continue;
            plan.Add(f.Path);
            total -= f.Size;
        }
        return plan;
    }

    // Cache footprint for /health: dump count and total bytes. Read-only and
    // never throws; a missing dir is an empty cache, not an error.
    public static (int Files, long Bytes) Summarize(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return (0, 0);
            int files = 0;
            long bytes = 0;
            foreach (var path in Directory.GetFiles(dir, "*.bin"))
            {
                files++;
                bytes += new FileInfo(path).Length;
            }
            return (files, bytes);
        }
        catch (IOException) { return (0, 0); }
        catch (UnauthorizedAccessException) { return (0, 0); }
    }

    // Cap the cache dir, oldest first. Unlinking needs write on the directory,
    // not on the file, so root-owned dumps written by the container are fine.
    public static void Prune(string dir, long capBytes, ISet<string> keep, Action<string>? log = null)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var files = new List<(string, long, DateTime)>();
            foreach (var path in Directory.GetFiles(dir, "*.bin"))
            {
                var fi = new FileInfo(path);
                files.Add((path, fi.Length, fi.LastWriteTimeUtc));
            }
            foreach (var path in PrunePlan(files, capBytes, keep))
            {
                try
                {
                    File.Delete(path);
                    log?.Invoke($"slot cache pruned {Path.GetFileName(path)}");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public sealed record SlotSaveInfo(int Id, bool Proc, int? PromptLen);
