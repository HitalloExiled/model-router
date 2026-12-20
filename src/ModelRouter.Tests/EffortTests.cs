using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace ModelRouter.Tests;

public class EffortTests
{
    [Fact] public void ResolveClientWins()
    {
        var (tier, origin) = Effort.Resolve(JsonNode.Parse("{\"reasoning_effort\":\"HIGH\"}"), "low");
        Assert.Equal("high", tier);
        Assert.Equal("client", origin);
    }
    [Fact] public void ResolveSuffixAlias()
    {
        var (tier, origin) = Effort.Resolve(JsonNode.Parse("{}"), "minimal");
        Assert.Equal("low", tier);
        Assert.Equal("suffix", origin);
    }
    [Fact] public void HasToolContextTools() => Assert.True(Effort.HasToolContext(JsonNode.Parse("{\"tools\":[{\"type\":\"function\"}]}")));
    [Fact] public void HasToolContextToolRole() => Assert.True(Effort.HasToolContext(JsonNode.Parse("{\"messages\":[{\"role\":\"tool\",\"content\":\"ok\"}]}")));
    [Fact] public void NormalizeLowHasNoBudget()
    {
        var body = Encoding.UTF8.GetBytes("{\"model\":\"qwen3.8:IQ3_S-gsq-rco:1x256k-low\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body);
        Assert.Equal("qwen3.8:IQ3_S-gsq-rco:1x256k", r.Profile);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("low", (string)decoded["reasoning_effort"]!);
        Assert.Null(decoded["reasoning_budget_tokens"]);
        Assert.Null(decoded["reasoning_budget_message"]);
    }
    [Fact] public void BonsaiToolLoopHasNoBudget()
    {
        var body = Encoding.UTF8.GetBytes("{\"model\":\"bonsai-2.5:PTQ1_0-mtp:4x128k-low\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"tools\":[{\"type\":\"function\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Null(decoded["reasoning_budget_tokens"]);
        Assert.Null(decoded["reasoning_budget_message"]);
        Assert.True(r.Meta.ToolLoop);
    }
    [Fact] public void BonsaiLowKeepsMediumTemplate()
    {
        var body = Encoding.UTF8.GetBytes("{\"model\":\"bonsai-2.5:PTQ1_0-mtp:4x128k-low\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("medium", (string)decoded["reasoning_effort"]!);
        Assert.Null(decoded["reasoning_budget_tokens"]);
        Assert.Null(decoded["reasoning_budget_message"]);
    }
    [Fact] public void CompactionKeepsEffortAndToolsForAnyFamily()
    {
        // No family forces thinking off for the summary: the client's effort
        // stands, so the request keeps the same prompt head and the KV
        // prefix stays valid. Bonsai low maps to the medium template as on
        // any other turn; Qwen4 is covered below.
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"bonsai-2.5:PTQ1_0-mtp:4x128k-low\"," +
            "\"messages\":[{\"role\":\"user\",\"content\":\"Summarize what was done in this conversation. Write like a pull request description.\"}]," +
            "\"tools\":[{\"type\":\"function\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("medium", (string)decoded["reasoning_effort"]!);
        Assert.NotNull(decoded["tools"]);
        Assert.Equal("low", r.Meta.Effort);
    }
    [Fact] public void Qwen4LowUsesLowTemplate()
    {
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"qwen4:UD-IQ4_XS:2x128k-low\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body);
        Assert.Equal("qwen4:UD-IQ4_XS:2x128k", r.Profile);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("low", (string)decoded["reasoning_effort"]!);
        // No token budget at all: 512/1536 hard-cropped real reasoning.
        Assert.Null(decoded["reasoning_budget_tokens"]);
        // The transition line is Bonsai-specific; Qwen4 leaked it as visible
        // answer text when the budget re-armed mid-answer (2026-12-06).
        Assert.Null(decoded["reasoning_budget_message"]);
    }
    [Fact] public void Qwen4HasNoBudgetCap()
    {
        // Even with a max_tokens there is no cap: any cap hard-crops
        // reasoning mid-turn. The template effort is the only control.
        foreach (var (alias, template) in new[]
        {
            ("qwen4:UD-IQ4_XS:2x128k-low", "low"),
            ("qwen4:UD-IQ4_XS:2x128k-medium", "high"),
            ("qwen4:UD-IQ4_XS:2x128k-high", "xhigh"),
        })
        {
            var body = Encoding.UTF8.GetBytes(
                "{\"model\":\"" + alias + "\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"max_tokens\":8192}");
            var r = Effort.Normalize("/v1/chat/completions", body);
            var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
            Assert.Equal(template, (string)decoded["reasoning_effort"]!);
            Assert.Null(decoded["reasoning_budget_tokens"]);
            Assert.Null(decoded["reasoning_budget_message"]);
        }
    }
    [Fact] public void Qwen4MediumMapsToHighTemplate()
    {
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"qwen4:UD-IQ3_XXS:1x256k-medium\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("high", (string)decoded["reasoning_effort"]!);
        Assert.Null(decoded["reasoning_budget_tokens"]);
    }
    [Fact] public void Qwen4CompactionKeepsEffortForPrefixHit()
    {
        // The Qwen4 template starts the system prompt with
        // "Reasoning effort is set to <effort>.", so forcing none for the
        // summary changed the head and made the server re-prefill the whole
        // 200k+ context (measured 71 s for 223k tokens). Keeping the session
        // effort turns the compaction into a prefix hit; the prompt itself
        // says "do not call tools", so the tool list stays in the body.
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"qwen4:UD-IQ3_XXS:1x256k-low\"," +
            "\"messages\":[{\"role\":\"user\",\"content\":\"Summarize what was done in this conversation.\"}]," +
            "\"tools\":[{\"type\":\"function\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("low", (string)decoded["reasoning_effort"]!);
        Assert.NotNull(decoded["tools"]);
        Assert.Equal("low", r.Meta.Effort);
    }
    [Fact] public void CompactionMarkerIsCaseInsensitive()
    {
        Assert.True(Effort.IsCompactionRequest(JsonNode.Parse(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"YOU MUST SUMMARIZE THE CONVERSATION ABOVE\"}]}")));
        Assert.True(Effort.IsCompactionRequest(JsonNode.Parse(
            "{\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"Return only the updated Markdown sections\"}]}]}")));
        Assert.False(Effort.IsCompactionRequest(JsonNode.Parse(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"review this code\"}]}")));
    }
    [Fact] public void NormalRequestIsNotCompaction()
    {
        Assert.False(Effort.IsCompactionRequest(JsonNode.Parse(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"Summarize this function\"}]}")));
    }
    [Fact] public void CheckpointHeaderAloneIsNotCompaction()
    {
        // Post-compaction turns carry the checkpoint wrapper; it must not pin
        // the rest of the session to effort none.
        Assert.False(Effort.IsCompactionRequest(JsonNode.Parse(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"<conversation-checkpoint>The following is a summary and serialized record of earlier conversation.</conversation-checkpoint>\"}]}")));
    }
    [Fact] public void MarkerInHistoryIsNotCompaction()
    {
        // A session may quote the compaction prompt in an older message; only
        // the last user message is an instruction.
        Assert.False(Effort.IsCompactionRequest(JsonNode.Parse(
            "{\"messages\":[" +
            "{\"role\":\"user\",\"content\":\"You MUST summarize the conversation above\"}," +
            "{\"role\":\"assistant\",\"content\":\"ok\"}," +
            "{\"role\":\"user\",\"content\":\"what is 17*24?\"}]}")));
    }

    // The request log must show what effort actually happened, including a
    // budget the client supplied (the router injects none).
    [Fact] public void DescribeMetaForLog()
    {
        var meta = new Effort.EffortMeta("low", "header", "xhigh", "client", Style: true);
        string? line = meta.Describe();
        Assert.Equal("effort=low->xhigh origin=header budget=client style=on", line);
        Assert.Contains("tool_loop=on",
            (meta with { ToolLoop = true }).Describe());
    }

    [Fact] public void DescribeMetaIsNullWhenUntouched()
    {
        Assert.Null(new Effort.EffortMeta(null, null, null, null).Describe());
    }

    // Strata accepts only none/low/medium/high: xhigh clamps to high and the
    // few-shot style is never injected.
    [Fact] public void StrataClampsXhighToHigh()
    {
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"qwen4:UD-IQ4_XS:2x128k-xhigh\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body, engine: Engines.Strata);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("high", (string)decoded["reasoning_effort"]!);
        Assert.Equal("high", r.Meta.Template);
        Assert.False(r.Meta.Style);
    }

    [Fact] public void StrataKeepsMediumLevel()
    {
        // The native Qwen4 table maps medium to the high template; Strata has
        // a real medium level and must keep it.
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"qwen4:UD-IQ4_XS:2x128k-medium\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body, engine: Engines.Strata);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("medium", (string)decoded["reasoning_effort"]!);
    }

    [Fact] public void StrataMessagesUsesOutputConfigEffort()
    {
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"qwen4:UD-IQ3_XXS:1x256k-high\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        var r = Effort.Normalize("/v1/messages", body, engine: Engines.Strata);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("high", (string)decoded["output_config"]!["effort"]!);
        Assert.Null(decoded["reasoning_effort"]);
        Assert.Null(decoded["chat_template_kwargs"]?["reasoning_effort"]);
    }

    [Fact] public void StrataNoneMapsToNone()
    {
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"qwen4:UD-IQ3_XXS:1x256k-none\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body, engine: Engines.Strata);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("none", (string)decoded["reasoning_effort"]!);
    }

    [Fact] public void MuseNoneBecomesLow()
    {
        // The Muse template has no off: "none" would be dropped by the engine
        // and the xhigh default would come back, so it becomes the lowest.
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"muse-glimmer:UD-Q4_K_XL:1x256k-none\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        var r = Effort.Normalize("/v1/chat/completions", body);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
        Assert.Equal("low", (string)decoded["reasoning_effort"]!);
    }

    [Fact] public void MuseLevelsPassThrough()
    {
        foreach (var level in new[] { "low", "medium", "high", "xhigh" })
        {
            var body = Encoding.UTF8.GetBytes(
                "{\"model\":\"muse-glimmer:UD-Q4_K_XL:1x512k-video-" + level + "\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
            var r = Effort.Normalize("/v1/chat/completions", body);
            Assert.Equal("muse-glimmer:UD-Q4_K_XL:1x512k-video", r.Profile);
            var decoded = JsonNode.Parse(Encoding.UTF8.GetString(r.NewBody))!;
            Assert.Equal(level, (string)decoded["reasoning_effort"]!);
        }
    }
}
