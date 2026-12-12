using Xunit;

namespace ModelRouter.Tests;

public class InferTests
{
    [Theory]
    [InlineData("", null)]
    // Canonical --alias resolves verbatim.
    [InlineData("llama-server --alias qwen3.8:IQ3_S-gsq-rco:1x256k", "qwen3.8:IQ3_S-gsq-rco:1x256k")]
    [InlineData("llama-server --alias=bonsai-2.5:PTQ1_0-mtp:6x64k", "bonsai-2.5:PTQ1_0-mtp:6x64k")]
    [InlineData("llama-server --alias qwen4:UD-IQ3_XXS:1x256k", "qwen4:UD-IQ3_XXS:1x256k")]
    [InlineData("llama-server --alias qwen4:GSQ-RCO-IQ3_XXS:2x192k", "qwen4:GSQ-RCO-IQ3_XXS:2x192k")]
    // Pre-migration aliases were cut, so a container carrying one cannot be
    // adopted onto a catalog id.
    [InlineData("llama-server --alias qwen3.8-gguf-max-low", null)]
    [InlineData("llama-server --alias=gguf-max", null)]
    [InlineData("llama-server --alias qwen3.8:IQ3_S-gsq-rco:max", null)]
    // A container with an unknown alias and no recognizable shape cannot be
    // identified: adopting it would risk restoring the wrong geometry.
    [InlineData("llama-server --alias=mystery-model", null)]
    // Shape heuristics, when no alias is present.
    [InlineData("Ternary-Bonsai --parallel 8 --ctx-size 262144", "bonsai-2.5:PTQ1_0-mtp:8x64k")]
    [InlineData("Ternary-Bonsai --parallel 6 --ctx-size 393216", "bonsai-2.5:PTQ1_0-mtp:6x64k")]
    [InlineData("Ternary-Bonsai --parallel 6 --ctx-size 786432", "bonsai-2.5:PTQ1_0-mtp:6x128k")]
    [InlineData("Ternary-Bonsai --parallel 3 --ctx-size 614400", "bonsai-2.5:PTQ1_0-mtp:3x200k")]
    [InlineData("Ternary-Bonsai --parallel 3 --ctx-size 262144", "bonsai-2.5:PTQ1_0-mtp:3x256k")]
    [InlineData("Ternary-Bonsai --ctx-size 262144 --mmproj", "bonsai-2.5:PTQ1_0-mtp:1x64k-vision")]
    [InlineData("Ternary-Bonsai --ctx-size 262144", "bonsai-2.5:PTQ1_0-mtp:1x256k")]
    [InlineData("llama-server --parallel 4 --ctx-size 131072", "qwen3.8:IQ3_S-gsq-rco:4x64k")]
    [InlineData("llama-server --parallel 2 --ctx-size 262144", "qwen3.8:IQ3_S-gsq-rco:2x128k")]
    [InlineData("llama-server --parallel 2 --ctx-size 196608", "qwen3.8:IQ3_S-gsq-rco:2x96k")]
    [InlineData("llama-server -c 262144 -m x", "qwen3.8:IQ3_S-gsq-rco:1x256k")]
    [InlineData("llama-server --ctx-size 131072 -m mtp.gguf", "qwen3.8:IQ3_S-gsq-rco:1x64k")]
    [InlineData("llama-server --ctx-size 131072 -m something", "qwen3.8:IQ3_S-gsq-rco:1x96k")]
    [InlineData("llama-server --ctx-size 65536 --mmproj", "qwen3.8:IQ3_S-gsq-rco:1x64k-vision")]
    [InlineData("no-recognizable-args", null)]
    public void InferProfileMatches(string args, string? profile) => Assert.Equal(profile, Infer.InferProfile(args));
}