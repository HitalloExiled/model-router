using ModelRouter;
using Xunit;

public class ModelParserTests
{
    [Theory]
    [InlineData("qwen3.8-gguf", "gguf-range", null)]
    [InlineData("qwen3.8-gguf-speed", "gguf-speed", null)]
    [InlineData("qwen3.8-gguf-range-xhigh", "gguf-range", "xhigh")]
    [InlineData("qwen3.8-gguf-max", "gguf-max", null)]
    [InlineData("qwen3.8-gguf-duo", "gguf-duo", null)]
    [InlineData("qwen3.8-gguf-duo128-low", "gguf-duo128", "low")]
    [InlineData("qwen3.8-gguf-quad", "gguf-quad", null)]
    [InlineData("bonsai-2.5-27b-max", "bonsai-max", null)]
    [InlineData("bonsai-2.5-27b-duo256", "bonsai-duo256", null)]
    [InlineData("bonsai-2.5-27b-duo200", "bonsai-duo200", null)]
    [InlineData("bonsai-2.5-27b-duo200-high", "bonsai-duo200", "high")]
    [InlineData("bonsai-2.5-27b-trio256-medium", "bonsai-trio256", "medium")]
    [InlineData("bonsai-2.5-27b-trio200-low", "bonsai-trio200", "low")]
    [InlineData("bonsai-2.5-27b-quad128-low", "bonsai-quad128", "low")]
    [InlineData("bonsai-2.5-27b-hexa64", "bonsai-hexa64", null)]
    [InlineData("bonsai-2.5-27b-hexa64-high", "bonsai-hexa64", "high")]
    [InlineData("bonsai-2.5-27b-octo64-xhigh", "bonsai-octo64", "xhigh")]
    [InlineData("qwen4-35b-a3b-iq4xs-2x128k", "qwen4-iq4xs-2x128k", null)]
    [InlineData("qwen4-35b-a3b-iq4xs-2x128k-high", "qwen4-iq4xs-2x128k", "high")]
    [InlineData("qwen4-35b-a3b-iq4xs-64k", "qwen4-iq4xs-2x128k", null)]
    [InlineData("qwen4-35b-a3b-iq3xxs-128k", "qwen4-iq3xxs-128k", null)]
    [InlineData("qwen4-35b-a3b-iq3xxs-200k-low", "qwen4-iq3xxs-200k", "low")]
    [InlineData("qwen4-35b-a3b-iq3xxs-256k", "qwen4-iq3xxs-256k", null)]
    [InlineData("qwen4-35b-a3b-iq3xxs-256k-none", "qwen4-iq3xxs-256k", "none")]
    [InlineData("mystery-model", "gguf-range", null)]
    [InlineData("mystery-model-low", "gguf-range", "low")]
    public void Parse(string model, string profile, string? effort)
    {
        var r = ModelParser.Parse(model);
        Assert.Equal(profile, r.Profile);
        Assert.Equal(effort, r.Effort);
    }
}
