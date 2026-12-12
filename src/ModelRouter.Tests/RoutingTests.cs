using System.Text.Json.Nodes;
using Xunit;

namespace ModelRouter.Tests;

public class RoutingTests
{
    [Fact] public void TextPlain()
    {
        var r = Routing.For(JsonNode.Parse("{\"model\":\"qwen3.8:IQ3_S-gsq-rco:1x96k\"}"));
        Assert.Equal("qwen3.8:IQ3_S-gsq-rco:1x96k", r.Profile);
        Assert.Null(r.Effort);
        Assert.False(r.WantMmproj);
        Assert.Empty(r.Notes);
    }
    [Fact] public void MediaKeepsTierWithMmproj()
    {
        var r = Routing.For(JsonNode.Parse("{\"model\":\"qwen3.8:IQ3_S-gsq-rco:1x256k\",\"messages\":[{\"content\":[{\"type\":\"image_url\"}]}]}"));
        Assert.Equal("qwen3.8:IQ3_S-gsq-rco:1x256k", r.Profile);
        Assert.True(r.WantMmproj);
        Assert.Contains("media wants mmproj", r.Notes);
    }
    [Fact] public void VisionTierBootsWithMmproj()
    {
        var r = Routing.For(JsonNode.Parse("{\"model\":\"bonsai-2.5:PTQ1_0-mtp:1x64k-vision\"}"));
        Assert.Equal("bonsai-2.5:PTQ1_0-mtp:1x64k-vision", r.Profile);
        Assert.True(r.WantMmproj);
    }
    [Fact] public void UnknownModelFallsBackTo1x96k()
    {
        var r = Routing.For(JsonNode.Parse("{\"model\":\"foo\"}"));
        Assert.Equal("qwen3.8:IQ3_S-gsq-rco:1x96k", r.Profile);
    }
    [Fact] public void OldAliasFallsBackWithEffort()
    {
        var r = Routing.For(JsonNode.Parse("{\"model\":\"qwen3.8-gguf-max-low\"}"));
        Assert.Equal(ModelParser.FallbackId, r.Profile);
        Assert.Equal("low", r.Effort);
    }
    [Fact] public void SameBackendStickyEncoder() => Assert.True(Routing.SameBackend(
        "bonsai-2.5:PTQ1_0-mtp:1x256k", true, "prism",
        "bonsai-2.5:PTQ1_0-mtp:1x256k", false, "prism"));
    [Fact] public void SameBackendNeedsMmproj() => Assert.False(Routing.SameBackend(
        "bonsai-2.5:PTQ1_0-mtp:1x256k", false, "prism",
        "bonsai-2.5:PTQ1_0-mtp:1x256k", true, "prism"));
    [Fact] public void SameBackendNeedsSameEngine() => Assert.False(Routing.SameBackend(
        "qwen4:UD-IQ4_XS:2x128k", false, "llama.cpp",
        "qwen4:UD-IQ4_XS:2x128k", false, "strata"));

    [Fact] public void StartMmprojKeepsEncoderAcrossSameFamilyTiers()
        => Assert.True(Routing.StartMmproj(true,
            "qwen4:GSQ-RCO-IQ3_XXS:2x192k", "qwen4:GSQ-RCO-IQ3_XXS:1x256k", false));

    [Fact] public void StartMmprojDropsEncoderAcrossFamilies()
        => Assert.False(Routing.StartMmproj(true,
            "qwen4:GSQ-RCO-IQ3_XXS:2x192k", "bonsai-2.5:PTQ1_0-mtp:1x256k", false));

    [Fact] public void StartMmprojHonorsMediaRequest()
        => Assert.True(Routing.StartMmproj(false,
            "qwen4:GSQ-RCO-IQ3_XXS:2x192k", "qwen4:GSQ-RCO-IQ3_XXS:1x256k", true));

    [Fact] public void StartMmprojDoesNotInventEncoder()
        => Assert.False(Routing.StartMmproj(false,
            "qwen4:GSQ-RCO-IQ3_XXS:2x192k", "qwen4:GSQ-RCO-IQ3_XXS:1x256k", false));

    [Fact] public void SaveSlotsSkippedOnTextToVisionSameTier()
        => Assert.False(Routing.SaveSlotsOnSwap(
            "qwen4:GSQ-RCO-IQ3_XXS:2x192k", false, "qwen4:GSQ-RCO-IQ3_XXS:2x192k", true));

    [Fact] public void SaveSlotsKeptOnTierChange()
        => Assert.True(Routing.SaveSlotsOnSwap(
            "qwen4:GSQ-RCO-IQ3_XXS:2x192k", false, "qwen4:GSQ-RCO-IQ3_XXS:1x256k", true));

    [Fact] public void SaveSlotsKeptOnPlainTextTurn()
        => Assert.True(Routing.SaveSlotsOnSwap(
            "qwen4:GSQ-RCO-IQ3_XXS:2x192k", false, "qwen4:GSQ-RCO-IQ3_XXS:2x192k", false));
}