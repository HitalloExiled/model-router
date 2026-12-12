using System.Globalization;

namespace ModelRouter;

// Host-memory admission guard.
//
// The Strata engine plans its own RAM and, left alone, parked conversations can
// drive the host to a few hundred MiB free. The launcher now caps the container
// cgroup and hands the engine an explicit conversation-cache budget and RAM
// floor, but the router is the last line: it refuses new work before
// MemAvailable reaches the floor (4 GiB, never admissible) and unloads an idle
// backend to return to the target (8 GiB). The guard reads only /proc/meminfo,
// so it is engine-agnostic; llama.cpp rarely needs it but is covered too.
//
// Tuning (MiB): MODEL_ROUTER_MEM_WARN_MIB (default 8192) and
// MODEL_ROUTER_MEM_FLOOR_MIB (default 4096).
public static class MemoryGuard
{
    public static long WarnMib => EnvMib("MODEL_ROUTER_MEM_WARN_MIB", 8192);
    public static long FloorMib => EnvMib("MODEL_ROUTER_MEM_FLOOR_MIB", 4096);

    private static long _totalMib = -1;
    private static long _availableMib = -1;
    private static long _lowWaterMib = long.MaxValue;

    public static long TotalMib => Interlocked.Read(ref _totalMib);
    public static long AvailableMib => Interlocked.Read(ref _availableMib);

    // Lowest MemAvailable seen by this process; -1 before the first sample.
    public static long LowWaterMib
    {
        get
        {
            long v = Interlocked.Read(ref _lowWaterMib);
            return v == long.MaxValue ? -1 : v;
        }
    }

    public static bool BelowFloor => AvailableMib >= 0 && AvailableMib < FloorMib;

    // Read /proc/meminfo and update the low-water mark. Returns (total, available)
    // in MiB; (0, 0) when the file is unreadable. Cheap enough for the request
    // path (one small read).
    public static (long TotalMib, long AvailableMib) Sample()
    {
        long total = 0, available = 0;
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                    total = ParseKb(line);
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    available = ParseKb(line);
                if (total > 0 && available > 0) break;
            }
        }
        catch
        {
            return (0, 0);
        }
        if (total <= 0) return (0, 0);

        Interlocked.Exchange(ref _totalMib, total);
        Interlocked.Exchange(ref _availableMib, available);
        long low = Interlocked.Read(ref _lowWaterMib);
        while (available > 0 && available < low)
        {
            long prev = Interlocked.CompareExchange(ref _lowWaterMib, available, low);
            if (prev == low) break;
            low = prev;
        }
        return (total, available);
    }

    // The backend container's cgroup accounting, read from the id the launcher
    // writes (`--cidfile`). Current/peak include page cache; FloorMib is the
    // part the kernel cannot reclaim (anon + unevictable, i.e. mlocked model
    // pages), which is what a hard cgroup ceiling must stay above.
    public static ContainerMemory? Container(string cidFile)
    {
        string? cid;
        try
        {
            cid = File.Exists(cidFile) ? File.ReadAllText(cidFile).Trim() : null;
        }
        catch
        {
            return null;
        }
        if (string.IsNullOrEmpty(cid)) return null;

        string? dir = FindCgroup(cid);
        if (dir is null) return null;

        long current = ReadBytes(Path.Combine(dir, "memory.current")) / (1024 * 1024);
        long peak = ReadBytes(Path.Combine(dir, "memory.peak")) / (1024 * 1024);
        long anon = 0, unevictable = 0, shmem = 0;
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(dir, "memory.stat")))
            {
                int i = line.IndexOf(' ');
                if (i <= 0) continue;
                switch (line[..i])
                {
                    case "anon": anon = ParseLong(line[(i + 1)..]) / (1024 * 1024); break;
                    case "unevictable": unevictable = ParseLong(line[(i + 1)..]) / (1024 * 1024); break;
                    case "shmem": shmem = ParseLong(line[(i + 1)..]) / (1024 * 1024); break;
                }
            }
        }
        catch
        {
            return new ContainerMemory(current, peak, 0, shmem);
        }
        return new ContainerMemory(current, peak, anon + unevictable, shmem);
    }

    public sealed record ContainerMemory(long CurrentMib, long PeakMib, long FloorMib, long ShmemMib);

    private static long ReadBytes(string path)
    {
        try
        {
            return long.TryParse(File.ReadAllText(path).Trim(), out var v) ? v : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string? FindCgroup(string cid)
    {
        string[] candidates =
        [
            $"/sys/fs/cgroup/system.slice/docker-{cid}.scope",
            $"/sys/fs/cgroup/docker/{cid}",
            $"/sys/fs/cgroup/memory/docker/{cid}",
        ];
        foreach (var c in candidates)
            if (File.Exists(Path.Combine(c, "memory.current"))) return c;
        return null;
    }

    private static long ParseKb(string line)
    {
        int i = line.IndexOf(':');
        if (i < 0) return 0;
        return ParseLong(line[(i + 1)..]) / 1024;
    }

    private static long ParseLong(string raw)
    {
        var token = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return token.Length > 0
            && long.TryParse(token[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v : 0;
    }

    private static long EnvMib(string name, long def)
        => long.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : def;
}