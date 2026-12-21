using System.Text.RegularExpressions;
using ModelRouter.Configuration;
using Xunit;

namespace ModelRouter.Tests;

public partial class ProfilesTests
{
    [GeneratedRegex(@"^(?<slots>[0-9]+)x(?<window>[0-9]+)k(?<vision>-vision)?(?<video>-video)?$")]
    private static partial Regex TierGrammar();

    [Fact] public void EveryProfileHasTables()
    {
        foreach (var p in Profiles.ProfilesSet)
        {
            Assert.True(Profiles.Windows.ContainsKey(p), $"no window for {p}");
            Assert.True(Profiles.Slots.ContainsKey(p), $"no slot count for {p}");
            Assert.True(Profiles.Speed.ContainsKey(p), $"no speed for {p}");
        }
    }

    [Fact] public void EveryQwen38ProfileHasFile()
    {
        foreach (var p in Profiles.Qwen38All)
            Assert.True(Profiles.Qwen38Files.ContainsKey(p), $"no file for {p}");
    }

    [Fact] public void EveryBonsaiProfileHasFile()
    {
        foreach (var p in Profiles.BonsaiAll)
            Assert.True(Profiles.BonsaiFiles.ContainsKey(p), $"no file for {p}");
    }

    [Fact] public void VisionCapableCoversEveryTier()
    {
        Assert.Contains("qwen3.8:IQ3_S-gsq-rco:1x64k-vision", Profiles.VisionCapable);
        Assert.Contains("bonsai-2.5:PTQ1_0-mtp:1x64k-vision", Profiles.VisionCapable);
        foreach (var p in Profiles.ProfilesSet)
            Assert.Contains(p, Profiles.VisionCapable);
    }

    [Fact] public void EveryQwen4ProfileHasFile()
    {
        foreach (var p in Profiles.Qwen4All)
            Assert.True(Profiles.Qwen4Files.ContainsKey(p), $"no file for {p}");
    }

    [Fact] public void EveryMuseProfileHasFile()
    {
        foreach (var p in Profiles.MuseAll)
            Assert.True(Profiles.MuseFiles.ContainsKey(p), $"no file for {p}");
    }

    [Fact] public void CatalogHas35ThreeSegmentIds()
    {
        Assert.Equal(35, Profiles.ProfilesSet.Count);
        foreach (var id in Profiles.ProfilesSet)
        {
            var parts = id.Split(':');
            Assert.Equal(3, parts.Length);
            Assert.False(string.IsNullOrWhiteSpace(parts[0]));
            Assert.False(string.IsNullOrWhiteSpace(parts[1]));
            Assert.False(string.IsNullOrWhiteSpace(parts[2]));
        }
    }

    // The tier is the boot geometry: `<slots>x<window>k`, with `-vision` or
    // `-video` only on a tier that loads the encoder. A family whose every tier
    // ships the encoder (muse-glimmer) keeps VisionDefault without a suffix.
    [Fact] public void TierGrammarMatchesGeometry()
    {
        var re = TierGrammar();
        foreach (var spec in Profiles.Specs)
        {
            var m = re.Match(spec.Tier);
            Assert.True(m.Success, $"bad tier grammar: {spec.Id}");
            Assert.Equal(spec.Slots, int.Parse(m.Groups["slots"].Value));
            Assert.Equal(spec.Window, int.Parse(m.Groups["window"].Value) * 1024);
            bool suffix = m.Groups["vision"].Success || m.Groups["video"].Success;
            if (suffix)
                Assert.True(spec.VisionDefault, $"suffix without VisionDefault: {spec.Id}");
            else
                Assert.Equal(spec.Family == ModelCatalog.MuseGlimmer, spec.VisionDefault);
        }
    }

    [Fact] public void FamiliesUseAliases()
    {
        Assert.Equal(8, Profiles.Qwen38All.Count);
        Assert.Equal(12, Profiles.BonsaiAll.Count);
        Assert.Equal(12, Profiles.Qwen4All.Count);
        Assert.Equal("qwen3.8", Profiles.Family("qwen3.8:IQ3_S-gsq-rco:1x96k"));
        Assert.Equal("bonsai-2.5", Profiles.Family("bonsai-2.5:PTQ1_0-mtp:4x128k"));
        Assert.Equal(3, Profiles.MuseAll.Count);
        Assert.Equal("qwen4", Profiles.Family("qwen4:UD-IQ4_XS:2x128k"));
        Assert.Equal("muse-glimmer", Profiles.Family("muse-glimmer:UD-Q4_K_XL:1x512k-video"));
        Assert.Null(Profiles.Family("gguf-range"));
    }

    [Fact] public void StacksStayDeployNames()
    {
        Assert.Equal("serve.sh", Profiles.Launcher("qwen3.8:IQ3_S-gsq-rco:1x96k"));
        Assert.Equal("serve.sh", Profiles.Launcher("bonsai-2.5:PTQ1_0-mtp:1x256k"));
        Assert.Equal("serve.sh", Profiles.Launcher("qwen4:UD-IQ4_XS:2x128k"));
    }

    [Fact] public void MuseFamilyTiers()
    {
        Assert.Equal(524288, Profiles.Windows["muse-glimmer:UD-Q4_K_XL:1x512k-video"]);
        Assert.Equal(262144, Profiles.Windows["muse-glimmer:UD-Q4_K_XL:1x256k"]);
        Assert.Equal(131072, Profiles.Windows["muse-glimmer:UD-Q4_K_XL:2x128k"]);
        Assert.Equal(1, Profiles.Slots["muse-glimmer:UD-Q4_K_XL:1x512k-video"]);
        Assert.Equal(1, Profiles.Slots["muse-glimmer:UD-Q4_K_XL:1x256k"]);
        // Two sessions, same KV pool: the per-slot window is half the total.
        Assert.Equal(2, Profiles.Slots["muse-glimmer:UD-Q4_K_XL:2x128k"]);
        Assert.Equal("none", Profiles.ById["muse-glimmer:UD-Q4_K_XL:1x512k-video"].Spec);
        Assert.Equal("draft-dflash2:nmax=15", Profiles.ById["muse-glimmer:UD-Q4_K_XL:1x256k"].Spec);
        Assert.Equal("draft-dflash2:nmax=15", Profiles.ById["muse-glimmer:UD-Q4_K_XL:2x128k"].Spec);
        // distinct slot keys: the video tier drafts differently and 2x128k
        // splits the pool, so neither may restore another's dump
        Assert.NotEqual(Profiles.SlotKey("muse-glimmer:UD-Q4_K_XL:1x256k", true),
                        Profiles.SlotKey("muse-glimmer:UD-Q4_K_XL:1x512k-video", true));
        Assert.NotEqual(Profiles.SlotKey("muse-glimmer:UD-Q4_K_XL:1x256k", true),
                        Profiles.SlotKey("muse-glimmer:UD-Q4_K_XL:2x128k", true));
        Assert.NotEqual(Profiles.SlotKey("muse-glimmer:UD-Q4_K_XL:2x128k", true),
                        Profiles.SlotKey("muse-glimmer:UD-Q4_K_XL:1x512k-video", true));
    }

    [Fact] public void VisionDefaultOnlyVisionTiers()
    {
        Assert.True(Profiles.IsVisionDefault("qwen3.8:IQ3_S-gsq-rco:1x64k-vision"));
        Assert.True(Profiles.IsVisionDefault("bonsai-2.5:PTQ1_0-mtp:1x64k-vision"));
        // Muse has no text-only tier: the encoder is not optional.
        Assert.True(Profiles.IsVisionDefault("muse-glimmer:UD-Q4_K_XL:1x256k"));
        Assert.True(Profiles.IsVisionDefault("muse-glimmer:UD-Q4_K_XL:2x128k"));
        Assert.True(Profiles.IsVisionDefault("muse-glimmer:UD-Q4_K_XL:1x512k-video"));
        Assert.False(Profiles.IsVisionDefault("qwen3.8:IQ3_S-gsq-rco:1x96k"));
        Assert.False(Profiles.IsVisionDefault("bonsai-2.5:PTQ1_0-mtp:1x256k"));
    }

    [Fact] public void Qwen4FamilyWindowAndSlotKey()
    {
        Assert.Equal(12, Profiles.Qwen4All.Count);
        // Windows are per slot: 2x128K advertises 128K to each client, while
        // the launcher receives the total pool (2x192K = 393216 / 2).
        Assert.Equal(131072, Profiles.Windows["qwen4:UD-IQ4_XS:2x128k"]);
        Assert.Equal(131072, Profiles.Windows["qwen4:UD-IQ3_XXS:1x128k"]);
        Assert.Equal(204800, Profiles.Windows["qwen4:UD-IQ3_XXS:1x200k"]);
        Assert.Equal(262144, Profiles.Windows["qwen4:UD-IQ3_XXS:1x256k"]);
        Assert.Equal(262144, Profiles.Windows["qwen4:GSQ-RCO-IQ3_XXS:1x256k"]);
        Assert.Equal(393216, Profiles.Windows["qwen4:GSQ-RCO-IQ3_XXS:1x384k"]);
        Assert.Equal(524288, Profiles.Windows["qwen4:GSQ-RCO-IQ3_XXS:1x512k"]);
        Assert.Equal(131072, Profiles.Windows["qwen4:GSQ-RCO-IQ3_XXS:2x128k"]);
        Assert.Equal(196608, Profiles.Windows["qwen4:GSQ-RCO-IQ3_XXS:2x192k"]);
        Assert.Equal(262144, Profiles.Windows["qwen4:GSQ-RCO-IQ3_XXS:2x256k"]);
        Assert.Equal(131072, Profiles.Windows["qwen4:GSQ-RCO-IQ3_XXS:3x128k"]);
        Assert.Equal(131072, Profiles.Windows["qwen4:GSQ-RCO-IQ3_XXS:4x128k"]);
        Assert.Equal(2, Profiles.Slots["qwen4:UD-IQ4_XS:2x128k"]);
        Assert.Equal(1, Profiles.Slots["qwen4:UD-IQ3_XXS:1x128k"]);
        Assert.Equal(1, Profiles.Slots["qwen4:UD-IQ3_XXS:1x200k"]);
        Assert.Equal(1, Profiles.Slots["qwen4:UD-IQ3_XXS:1x256k"]);
        Assert.Equal(1, Profiles.Slots["qwen4:GSQ-RCO-IQ3_XXS:1x256k"]);
        Assert.Equal(1, Profiles.Slots["qwen4:GSQ-RCO-IQ3_XXS:1x384k"]);
        Assert.Equal(1, Profiles.Slots["qwen4:GSQ-RCO-IQ3_XXS:1x512k"]);
        Assert.Equal(2, Profiles.Slots["qwen4:GSQ-RCO-IQ3_XXS:2x128k"]);
        Assert.Equal(2, Profiles.Slots["qwen4:GSQ-RCO-IQ3_XXS:2x192k"]);
        Assert.Equal(2, Profiles.Slots["qwen4:GSQ-RCO-IQ3_XXS:2x256k"]);
        Assert.Equal(3, Profiles.Slots["qwen4:GSQ-RCO-IQ3_XXS:3x128k"]);
        Assert.Equal(4, Profiles.Slots["qwen4:GSQ-RCO-IQ3_XXS:4x128k"]);
        // 3x128k and 1x384k hold the same total KV in a different split, so the
        // geometry (and the slot key) must differ.
        Assert.NotEqual(Profiles.SlotKey("qwen4:GSQ-RCO-IQ3_XXS:3x128k", false),
                        Profiles.SlotKey("qwen4:GSQ-RCO-IQ3_XXS:1x384k", false));
        Assert.NotEqual(Profiles.SlotKey("qwen4:GSQ-RCO-IQ3_XXS:2x256k", false),
                        Profiles.SlotKey("qwen4:GSQ-RCO-IQ3_XXS:1x512k", false));
        Assert.NotEqual(Profiles.SlotKey("qwen4:GSQ-RCO-IQ3_XXS:2x256k", false),
                        Profiles.SlotKey("qwen4:GSQ-RCO-IQ3_XXS:4x128k", false));
        Assert.StartsWith("fallback-qwen4-", Profiles.SlotKey("qwen4:UD-IQ4_XS:2x128k", false));
    }

    // A slot dump belongs to one runtime as much as to one geometry.
    [Fact] public void SlotKeyIsEngineScoped()
    {
        const string p = "qwen4:UD-IQ4_XS:2x128k";
        string llama = Profiles.SlotKey(p, false, Engines.LlamaCpp);
        string strata = Profiles.SlotKey(p, false, Engines.Strata);
        Assert.NotEqual(llama, strata);
        Assert.Equal(llama, Profiles.SlotKey(p, false, Engines.LlamaCpp));
    }

    // Strata rewrites only the upstream body; the internal id is the family
    // dir plus variant, lowercased.
    [Fact] public void StrataInternalModelId()
    {
        Assert.Equal("qwen4-35b-a3b-ud-iq4_xs",
            Profiles.StrataModelId("qwen4:UD-IQ4_XS:2x128k"));
        Assert.Equal("qwen3.8-27b-iq3_s-gsq-rco",
            Profiles.StrataModelId("qwen3.8:IQ3_S-gsq-rco:1x96k"));
        Assert.Null(Profiles.StrataModelId("nope"));
    }
}