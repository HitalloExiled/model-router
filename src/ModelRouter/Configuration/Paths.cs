namespace ModelRouter.Configuration;

// Single source of truth for the router's persistent layout:
//
//   <Root>/cache/           derived state, safe to lose (KV slot dumps)
//   <Root>/data/            durable state (logs, Strata pack/vision, keys)
//   <Root>/models/          model weights (read-only to the router)
//
// Root comes from MODEL_ROUTER_DIR and is the DATA root, not the checkout.
// The checkout is InstallDir: MODEL_ROUTER_INSTALL_DIR, or the repository
// found by walking up from the binary. A normal install sets only
// MODEL_ROUTER_DIR; each directory keeps an individual override for debugging
// or for moving one piece to another disk.
//
// Resolution is pure (env access is a parameter) so it is testable without
// touching the process environment.
public sealed record RouterPaths(
    string Root,
    string CacheDir,
    string DataDir,
    string ModelsDir,
    string LogDir,
    string SlotDir,
    string StrataDir,
    string InstallDir)
{
    public static RouterPaths FromEnvironment(string appBaseDir)
        => Resolve(
            Environment.GetEnvironmentVariable,
            appBaseDir,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static RouterPaths Resolve(Func<string, string?> getenv, string appBaseDir, string home)
    {
        string? Env(string name)
        {
            var raw = getenv(name);
            if (raw is null) return null;
            raw = raw.Trim();
            return raw.Length == 0 ? null : raw;
        }

        // XDG_DATA_HOME must be absolute; a relative value is ignored by spec.
        var xdg = Env("XDG_DATA_HOME");
        if (xdg is not null && !Path.IsPathRooted(xdg)) xdg = null;

        var root = Normalize(
            Env("MODEL_ROUTER_DIR") ?? Path.Combine(xdg ?? Path.Combine(home, ".local", "share"), "model-router"),
            home);
        var cache = Normalize(Env("MODEL_ROUTER_CACHE_DIR") ?? Path.Combine(root, "cache"), home);
        var data = Normalize(Env("MODEL_ROUTER_DATA_DIR") ?? Path.Combine(root, "data"), home);
        var models = Normalize(Env("MODEL_ROUTER_MODELS_DIR") ?? Path.Combine(root, "models"), home);
        var logs = Normalize(Env("MODEL_ROUTER_LOG_DIR") ?? Path.Combine(data, "logs"), home);
        var slots = Normalize(Path.Combine(cache, "slots"), home);
        var strata = Normalize(Env("MODEL_ROUTER_STRATA_DATA_DIR") ?? Path.Combine(data, "strata"), home);
        var install = Normalize(Env("MODEL_ROUTER_INSTALL_DIR") ?? FindInstall(appBaseDir), home);
        return new(root, cache, data, models, logs, slots, strata, install);
    }

    // The checkout: walk up from the binary looking for the repository layout.
    // Same markers the router used before MODEL_ROUTER_DIR changed meaning.
    private static string FindInstall(string appBaseDir)
    {
        for (var dir = new DirectoryInfo(appBaseDir); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "launchers"))
                || File.Exists(Path.Combine(dir.FullName, "Makefile")))
                return dir.FullName;
        return appBaseDir;
    }

    private static string Normalize(string path, string home)
    {
        path = path.Trim();
        if (path == "~") path = home;
        else if (path.StartsWith("~/")) path = Path.Combine(home, path[2..]);
        var full = Path.GetFullPath(path);
        if (full.Length > 1)
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }
}