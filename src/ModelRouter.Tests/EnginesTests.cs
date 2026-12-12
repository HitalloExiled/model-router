using Xunit;

namespace ModelRouter.Tests;

public class EnginesTests
{
    private const string Qwen4Gsq = "qwen4:GSQ-RCO-IQ3_XXS:2x192k";
    private const string Qwen4GsqLong = "qwen4:GSQ-RCO-IQ3_XXS:1x256k";
    private const string Qwen4Ud = "qwen4:UD-IQ3_XXS:1x256k";
    private const string Qwen38 = "qwen3.8:IQ3_S-gsq-rco:1x96k";
    private const string Bonsai = "bonsai-2.5:PTQ1_0-mtp:1x256k";

    [Theory]
    [InlineData(null, "llama.cpp")]
    [InlineData("", "llama.cpp")]
    [InlineData("  ", "llama.cpp")]
    [InlineData("llama.cpp", "llama.cpp")]
    [InlineData("LLAMA.CPP", "llama.cpp")]
    [InlineData("llamacpp", "llama.cpp")]
    public void ParseDefaultsToLlamaCpp(string? raw, string expected)
        => Assert.Equal(expected, Engines.Parse(raw));

    [Theory]
    [InlineData("strata")]
    [InlineData("STRATA")]
    [InlineData(" Strata ")]
    public void ParseStrataIsCaseInsensitive(string raw)
        => Assert.Equal(Engines.Strata, Engines.Parse(raw));

    [Theory]
    [InlineData("vllm")]
    [InlineData("strata2")]
    [InlineData("prism")]
    public void ParseUnknownValueFallsBackToLlamaCpp(string raw)
    {
        Assert.False(Engines.TryParse(raw, out _));
        Assert.Equal(Engines.LlamaCpp, Engines.Parse(raw));
    }

    [Fact]
    public void TryParseReportsKnownValues()
    {
        Assert.True(Engines.TryParse("llama.cpp", out var llama));
        Assert.Equal(Engines.LlamaCpp, llama);
        Assert.True(Engines.TryParse("strata", out var strata));
        Assert.Equal(Engines.Strata, strata);
    }

    [Theory]
    [InlineData(Qwen4Gsq, "llama.cpp")]
    [InlineData(Qwen38, "llama.cpp")]
    [InlineData(Bonsai, "prism")]
    [InlineData("not-a-model", "llama.cpp")]
    public void NativeEnginePerFamily(string profile, string expected)
        => Assert.Equal(expected, Engines.Native(Profiles.Family(profile)));

    [Fact]
    public void DefaultRequestKeepsNativeEngine()
    {
        var plan = Engines.Plan(Engines.LlamaCpp, Qwen4Gsq, null);
        Assert.Equal(Engines.LlamaCpp, plan.Effective);
        Assert.False(plan.FellBack);
        Assert.False(plan.IsStrata);
        Assert.Equal("engine=llama.cpp", plan.Describe());

        var bonsai = Engines.Plan(Engines.LlamaCpp, Bonsai, null);
        Assert.Equal(Engines.Prism, bonsai.Effective);
        Assert.False(bonsai.FellBack);
    }

    [Fact]
    public void StrataIsPlannedUntilItFails()
    {
        var plan = Engines.Plan(Engines.Strata, Qwen4Gsq, null);
        Assert.Equal(Engines.Strata, plan.Effective);
        Assert.True(plan.IsStrata);
        Assert.Null(plan.Fallback);
        Assert.Equal("engine=strata", plan.Describe());
    }

    [Fact]
    public void CachedIncompatibilityFallsBackToNativeWithReason()
    {
        const string reason = "architecture not supported (exit 4)";
        var qwen = Engines.Plan(Engines.Strata, Qwen38, reason);
        Assert.Equal(Engines.LlamaCpp, qwen.Effective);
        Assert.True(qwen.FellBack);
        Assert.Equal(reason, qwen.Fallback);

        var bonsai = Engines.Plan(Engines.Strata, Bonsai, reason);
        Assert.Equal(Engines.Prism, bonsai.Effective);
        Assert.True(bonsai.FellBack);
        Assert.Contains("requested=strata", bonsai.Describe());
        Assert.Contains("fallback=", bonsai.Describe());
    }

    [Fact]
    public void UnsupportedCacheIsPerFamilyAndVariant()
    {
        Engines.ClearUnsupported();
        try
        {
            Engines.MarkUnsupported(Qwen4Gsq, "exit 4");
            Assert.True(Engines.IsUnsupported(Qwen4Gsq));
            // Same weights, different context geometry: same cache entry.
            Assert.True(Engines.IsUnsupported(Qwen4GsqLong));
            Assert.Equal("exit 4", Engines.UnsupportedReason(Qwen4GsqLong));
            // A different variant of the same family is untouched.
            Assert.False(Engines.IsUnsupported(Qwen4Ud));
            Assert.False(Engines.IsUnsupported(Qwen38));
        }
        finally
        {
            Engines.ClearUnsupported();
        }
    }

    [Fact]
    public void RuntimePlanMatchesRequestedEngine()
    {
        var plan = Engines.Plan(Bonsai);
        Assert.Equal(Engines.Prism, plan.Native);
        if (Engines.RequestedStrata && !Engines.IsUnsupported(Bonsai))
            Assert.Equal(Engines.Strata, plan.Effective);
        else
            Assert.Equal(Engines.Prism, plan.Effective);
    }
}