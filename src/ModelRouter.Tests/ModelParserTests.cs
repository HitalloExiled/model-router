using Xunit;

namespace ModelRouter.Tests;

public class ModelParserTests
{
    [Theory]
    // Canonical ids: exact catalog lookup.
    [InlineData("qwen3.8:IQ3_S-gsq-rco:1x96k", "qwen3.8:IQ3_S-gsq-rco:1x96k", null)]
    [InlineData("qwen3.8:IQ3_S-gsq-rco:1x96k-xhigh", "qwen3.8:IQ3_S-gsq-rco:1x96k", "xhigh")]
    [InlineData("qwen3.8:IQ3_S-gsq-rco:1x64k", "qwen3.8:IQ3_S-gsq-rco:1x64k", null)]
    [InlineData("qwen3.8:IQ3_S-gsq-rco:1x200k", "qwen3.8:IQ3_S-gsq-rco:1x200k", null)]
    [InlineData("qwen3.8:IQ3_S-gsq-rco:2x96k-low", "qwen3.8:IQ3_S-gsq-rco:2x96k", "low")]
    [InlineData("qwen3.8:IQ3_S-gsq-rco:4x64k", "qwen3.8:IQ3_S-gsq-rco:4x64k", null)]
    [InlineData("qwen3.8:IQ3_S-gsq-rco:1x64k-vision", "qwen3.8:IQ3_S-gsq-rco:1x64k-vision", null)]
    [InlineData("bonsai-2.5:PTQ1_0-mtp:2x200k-high", "bonsai-2.5:PTQ1_0-mtp:2x200k", "high")]
    [InlineData("bonsai-2.5:PTQ1_0-mtp:3x256k-medium", "bonsai-2.5:PTQ1_0-mtp:3x256k", "medium")]
    [InlineData("bonsai-2.5:PTQ1_0-mtp:6x64k", "bonsai-2.5:PTQ1_0-mtp:6x64k", null)]
    [InlineData("bonsai-2.5:PTQ1_0-mtp:8x64k-xhigh", "bonsai-2.5:PTQ1_0-mtp:8x64k", "xhigh")]
    [InlineData("bonsai-2.5:PTQ1_0-mtp:1x64k-vision", "bonsai-2.5:PTQ1_0-mtp:1x64k-vision", null)]
    [InlineData("qwen4:UD-IQ4_XS:2x128k", "qwen4:UD-IQ4_XS:2x128k", null)]
    [InlineData("qwen4:UD-IQ4_XS:2x128k-high", "qwen4:UD-IQ4_XS:2x128k", "high")]
    [InlineData("qwen4:UD-IQ3_XXS:1x128k", "qwen4:UD-IQ3_XXS:1x128k", null)]
    [InlineData("qwen4:UD-IQ3_XXS:1x200k-low", "qwen4:UD-IQ3_XXS:1x200k", "low")]
    [InlineData("qwen4:UD-IQ3_XXS:1x256k-none", "qwen4:UD-IQ3_XXS:1x256k", "none")]
    [InlineData("qwen4:GSQ-RCO-IQ3_XXS:1x512k", "qwen4:GSQ-RCO-IQ3_XXS:1x512k", null)]
    [InlineData("qwen4:GSQ-RCO-IQ3_XXS:2x192k-medium", "qwen4:GSQ-RCO-IQ3_XXS:2x192k", "medium")]
    [InlineData("qwen4:GSQ-RCO-IQ3_XXS:3x128k", "qwen4:GSQ-RCO-IQ3_XXS:3x128k", null)]
    [InlineData("qwen4:GSQ-RCO-IQ3_XXS:4x128k-low", "qwen4:GSQ-RCO-IQ3_XXS:4x128k", "low")]
    // The old bare tier names and pre-catalog aliases were cut: they are unknown
    // ids now and land on the fallback (the effort suffix still applies).
    [InlineData("qwen3.8:IQ3_S-gsq-rco:range", ModelParser.FallbackId, null)]
    [InlineData("qwen3.8:IQ3_S-gsq-rco:quad128", ModelParser.FallbackId, null)]
    [InlineData("qwen3.8-gguf-range", ModelParser.FallbackId, null)]
    [InlineData("bonsai-2.5:PTQ1_0-mtp:trio200-low", ModelParser.FallbackId, "low")]
    [InlineData("bonsai-2.5-27b-quad128", ModelParser.FallbackId, null)]
    [InlineData("qwen4-35b-a3b-iq4xs-2x128k", ModelParser.FallbackId, null)]
    [InlineData("qwen4-35b-a3b-gsq-quad128", ModelParser.FallbackId, null)]
    // Unknown ids land on the documented fallback.
    [InlineData("mystery-model", ModelParser.FallbackId, null)]
    [InlineData("mystery-model-low", ModelParser.FallbackId, "low")]
    public void Parse(string model, string profile, string? effort)
    {
        var r = ModelParser.Parse(model);
        Assert.Equal(profile, r.Profile);
        Assert.Equal(effort, r.Effort);
    }

    [Fact]
    public void EveryCatalogIdParsesToItself()
    {
        foreach (var id in Profiles.ProfilesSet)
        {
            var r = ModelParser.Parse(id);
            Assert.Equal(id, r.Profile);
            Assert.Null(r.Effort);
            Assert.Equal(id, ModelParser.TryResolveId(id));
        }
    }

    [Fact]
    public void UnknownIdIsNotResolvedWithoutFallback()
    {
        Assert.Null(ModelParser.TryResolveId("qwen3.8:IQ3_S-gsq-rco:range"));
        Assert.Null(ModelParser.TryResolveId("gguf-max"));
    }
}