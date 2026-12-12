using ModelRouter.Configuration;
using Xunit;

namespace ModelRouter.Tests;

public class PathsTests
{
    private const string Home = "/home/u";

    private static RouterPaths Resolve(Dictionary<string, string?> env,
        string appBase = "/opt/router/bin", string home = Home)
        => RouterPaths.Resolve(k => env.TryGetValue(k, out var v) ? v : null, appBase, home);

    [Fact]
    public void DefaultsComeFromXdgDataHome()
    {
        var p = Resolve(new());
        Assert.Equal($"{Home}/.local/share/model-router", p.Root);
        Assert.Equal($"{p.Root}/cache", p.CacheDir);
        Assert.Equal($"{p.Root}/data", p.DataDir);
        Assert.Equal($"{p.Root}/models", p.ModelsDir);
        Assert.Equal($"{p.DataDir}/logs", p.LogDir);
        Assert.Equal($"{p.CacheDir}/slots", p.SlotDir);
        Assert.Equal($"{p.DataDir}/strata", p.StrataDir);
    }

    [Fact]
    public void XdgDataHomeIsHonored()
    {
        var p = Resolve(new() { ["XDG_DATA_HOME"] = "/data/xdg" });
        Assert.Equal("/data/xdg/model-router", p.Root);
        Assert.Equal("/data/xdg/model-router/models", p.ModelsDir);
    }

    [Fact]
    public void RelativeXdgDataHomeIsIgnored()
    {
        var p = Resolve(new() { ["XDG_DATA_HOME"] = "relative/dir" });
        Assert.Equal($"{Home}/.local/share/model-router", p.Root);
    }

    [Fact]
    public void OnlyRootIsEnough()
    {
        var p = Resolve(new() { ["MODEL_ROUTER_DIR"] = "/srv/model-router" });
        Assert.Equal("/srv/model-router", p.Root);
        Assert.Equal("/srv/model-router/cache", p.CacheDir);
        Assert.Equal("/srv/model-router/data", p.DataDir);
        Assert.Equal("/srv/model-router/models", p.ModelsDir);
        Assert.Equal("/srv/model-router/data/logs", p.LogDir);
        Assert.Equal("/srv/model-router/cache/slots", p.SlotDir);
        Assert.Equal("/srv/model-router/data/strata", p.StrataDir);
    }

    [Fact]
    public void RootTrailingSlashIsNormalized()
    {
        var p = Resolve(new() { ["MODEL_ROUTER_DIR"] = "/srv/model-router/" });
        Assert.Equal("/srv/model-router", p.Root);
        Assert.Equal("/srv/model-router/models", p.ModelsDir);
    }

    [Fact]
    public void EveryDirectoryHasItsOwnOverride()
    {
        var p = Resolve(new()
        {
            ["MODEL_ROUTER_DIR"] = "/srv/mr",
            ["MODEL_ROUTER_CACHE_DIR"] = "/mnt/cache",
            ["MODEL_ROUTER_DATA_DIR"] = "/mnt/data",
            ["MODEL_ROUTER_MODELS_DIR"] = "/mnt/models",
            ["MODEL_ROUTER_LOG_DIR"] = "/var/log/mr",
            ["MODEL_ROUTER_STRATA_DATA_DIR"] = "/mnt/strata",
        });
        Assert.Equal("/mnt/cache", p.CacheDir);
        Assert.Equal("/mnt/data", p.DataDir);
        Assert.Equal("/mnt/models", p.ModelsDir);
        Assert.Equal("/var/log/mr", p.LogDir);
        Assert.Equal("/mnt/cache/slots", p.SlotDir);
        Assert.Equal("/mnt/strata", p.StrataDir);
    }

    // Hard cut: the old slot override is not read. Slots always follow cache/.
    [Fact]
    public void LegacySlotDirIsIgnored()
    {
        var p = Resolve(new()
        {
            ["MODEL_ROUTER_DIR"] = "/srv/mr",
            ["MODEL_ROUTER_SLOT_DIR"] = "/mnt/slots",
        });
        Assert.Equal("/srv/mr/cache/slots", p.SlotDir);
    }

    [Fact]
    public void HomeTildeIsExpanded()
    {
        var p = Resolve(new() { ["MODEL_ROUTER_DIR"] = "~/state/router" });
        Assert.Equal($"{Home}/state/router", p.Root);
    }

    [Fact]
    public void BlankEnvironmentValueFallsBackToDefault()
    {
        var p = Resolve(new() { ["MODEL_ROUTER_DIR"] = "   " });
        Assert.Equal($"{Home}/.local/share/model-router", p.Root);
    }

    [Fact]
    public void InstallDirWalksUpToTheCheckout()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mr-install-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "launchers"));
            var appBase = Path.Combine(root, "src", "bin", "Release", "publish");
            Directory.CreateDirectory(appBase);
            var p = Resolve(new(), appBase, Home);
            Assert.Equal(Path.GetFullPath(root), p.InstallDir);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void InstallDirFallsBackToTheBinaryDirectory()
    {
        var appBase = Path.Combine(Path.GetTempPath(), $"mr-noinstall-{Guid.NewGuid():N}");
        var p = Resolve(new(), appBase, Home);
        Assert.Equal(Path.GetFullPath(appBase), p.InstallDir);
    }

    [Fact]
    public void NoEnvironmentMeansNothingUnderTheCheckout()
    {
        var appBase = "/repo/src/ModelRouter/bin/Release/net11.0/linux-x64/publish";
        var p = Resolve(new(), appBase, Home);
        Assert.DoesNotContain("/repo", p.Root);
        Assert.DoesNotContain("/repo", p.ModelsDir);
        Assert.DoesNotContain("/repo", p.SlotDir);
    }
}