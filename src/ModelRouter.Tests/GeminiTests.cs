using System.Text;
using System.Text.Json.Nodes;
using ModelRouter.Chat;
using ModelRouter.Gemini;
using Xunit;

namespace ModelRouter.Tests;

public class GeminiTests
{
    [Fact] public void ParsePathWithColonModel()
    {
        Assert.True(GeminiTranslator.TryParsePath(
            "/v1beta/models/muse-glimmer:UD-Q4_K_XL:1x512k-video:streamGenerateContent",
            out var target));
        Assert.Equal("muse-glimmer:UD-Q4_K_XL:1x512k-video", target.Model);
        Assert.Equal("streamGenerateContent", target.Action);
    }

    [Fact] public void ParsePathV1AndEscaped()
    {
        Assert.True(GeminiTranslator.TryParsePath(
            "/v1/models/muse%2Dglimmer:UD-Q4_K_XL:1x512k-video:generateContent",
            out var target));
        Assert.Equal("muse-glimmer:UD-Q4_K_XL:1x512k-video", target.Model);
        Assert.Equal("generateContent", target.Action);
    }

    [Theory]
    [InlineData("/v1beta/models/no-action")]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1beta/models/:generateContent")]
    [InlineData("/v1beta/models/model:")]
    public void ParsePathInvalid(string path) =>
        Assert.False(GeminiTranslator.TryParsePath(path, out _));

    [Fact] public void RequestVideoAndThinking()
    {
        var gemini = (JsonObject)JsonNode.Parse("""
        {
          "systemInstruction": { "parts": [{ "text": "You are helpful." }] },
          "contents": [{
            "role": "user",
            "parts": [
              { "text": "describe the video" },
              { "inlineData": { "mimeType": "video/mp4", "data": "AAAA" } }
            ]
          }],
          "generationConfig": {
            "maxOutputTokens": 4096,
            "temperature": 0.2,
            "stopSequences": ["END"],
            "thinkingConfig": { "includeThoughts": true, "thinkingLevel": "low" }
          }
        }
        """)!;

        var chat = GeminiTranslator.ToChatRequest(gemini, "muse-glimmer:UD-Q4_K_XL:1x512k-video", stream: true);

        Assert.Equal("muse-glimmer:UD-Q4_K_XL:1x512k-video", (string)chat["model"]!);
        Assert.True((bool)chat["stream"]!);
        Assert.True((bool)chat["stream_options"]!["include_usage"]!);
        Assert.Equal("low", (string)chat["reasoning_effort"]!);
        Assert.Equal(4096.0, (double)chat["max_tokens"]!);
        Assert.Equal(0.2, (double)chat["temperature"]!);
        Assert.Equal("END", (string)chat["stop"]![0]!);

        var messages = chat["messages"]!.AsArray();
        Assert.Equal(2, messages.Count);
        Assert.Equal("system", (string)messages[0]!["role"]!);
        Assert.Equal("You are helpful.", (string)messages[0]!["content"]!);
        Assert.Equal("user", (string)messages[1]!["role"]!);
        var content = messages[1]!["content"]!.AsArray();
        Assert.Equal("text", (string)content[0]!["type"]!);
        Assert.Equal("describe the video", (string)content[0]!["text"]!);
        Assert.Equal("video_url", (string)content[1]!["type"]!);
        var videoUrl = (JsonObject)content[1]!["video_url"]!;
        Assert.Equal("data:video/mp4;base64,AAAA", (string)videoUrl["url"]!);
    }

    [Fact] public void RequestImageInlineAndFileData()
    {
        var gemini = (JsonObject)JsonNode.Parse("""
        {
          "contents": [
            { "role": "user", "parts": [
              { "inlineData": { "mimeType": "image/png", "data": "BBBB" } },
              { "fileData": { "mimeType": "video/webm", "fileUri": "https://example.test/v.webm" } }
            ] }
          ]
        }
        """)!;

        var chat = GeminiTranslator.ToChatRequest(gemini, "m", stream: false);
        Assert.False((bool)chat["stream"]!);
        Assert.Null(chat["stream_options"]);
        var content = chat["messages"]![0]!["content"]!.AsArray();
        Assert.Equal(2, content.Count);
        Assert.Equal("image_url", (string)content[0]!["type"]!);
        Assert.Equal("data:image/png;base64,BBBB", (string)content[0]!["image_url"]!["url"]!);
        Assert.Equal("video_url", (string)content[1]!["type"]!);
        Assert.Equal("https://example.test/v.webm", (string)content[1]!["video_url"]!["url"]!);
    }

    [Fact] public void RequestToolsAndToolHistory()
    {
        var gemini = (JsonObject)JsonNode.Parse("""
        {
          "contents": [
            { "role": "user", "parts": [{ "text": "find it" }] },
            { "role": "model", "parts": [
              { "functionCall": { "id": "c1", "name": "lookup", "args": { "q": "x" } } }
            ] },
            { "role": "user", "parts": [
              { "functionResponse": { "id": "c1", "name": "lookup", "response": { "result": "ok" } } }
            ] }
          ],
          "tools": [{
            "functionDeclarations": [{
              "name": "lookup",
              "description": "Look something up",
              "parametersJsonSchema": {
                "type": "object",
                "properties": { "q": { "type": "string" } }
              }
            }]
          }],
          "toolConfig": {
            "functionCallingConfig": { "mode": "ANY", "allowedFunctionNames": ["lookup"] }
          }
        }
        """)!;

        var chat = GeminiTranslator.ToChatRequest(gemini, "m", stream: true);

        var tools = chat["tools"]!.AsArray();
        Assert.Single(tools);
        Assert.Equal("function", (string)tools[0]!["type"]!);
        Assert.Equal("lookup", (string)tools[0]!["function"]!["name"]!);
        Assert.Equal("Look something up", (string)tools[0]!["function"]!["description"]!);
        Assert.Equal("object", (string)tools[0]!["function"]!["parameters"]!["type"]!);
        Assert.Equal("function", (string)chat["tool_choice"]!["type"]!);
        Assert.Equal("lookup", (string)chat["tool_choice"]!["function"]!["name"]!);

        var messages = chat["messages"]!.AsArray();
        Assert.Equal(3, messages.Count);
        Assert.Equal("assistant", (string)messages[1]!["role"]!);
        var toolCall = messages[1]!["tool_calls"]![0]!;
        Assert.Equal("c1", (string)toolCall["id"]!);
        Assert.Equal("lookup", (string)toolCall["function"]!["name"]!);
        var args = JsonNode.Parse((string)toolCall["function"]!["arguments"]!)!;
        Assert.Equal("x", (string)args["q"]!);
        Assert.Equal("tool", (string)messages[2]!["role"]!);
        Assert.Equal("c1", (string)messages[2]!["tool_call_id"]!);
        Assert.Equal("ok", (string)JsonNode.Parse((string)messages[2]!["content"]!)!["result"]!);
    }

    [Fact] public void RequestToolChoiceModes()
    {
        JsonObject Body(string mode, string? name = null) => (JsonObject)JsonNode.Parse(
            "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"hi\"}]}]," +
            "\"toolConfig\":{\"functionCallingConfig\":{\"mode\":\"" + mode + "\"" +
            (name is null ? "" : ",\"allowedFunctionNames\":[\"" + name + "\"]") + "}}}")!;

        var autoChat = GeminiTranslator.ToChatRequest(Body("AUTO"), "m", true);
        Assert.Equal("auto", (string)autoChat["tool_choice"]!);
        var noneChat = GeminiTranslator.ToChatRequest(Body("NONE"), "m", true);
        Assert.Equal("none", (string)noneChat["tool_choice"]!);
        var requiredChat = GeminiTranslator.ToChatRequest(Body("ANY"), "m", true);
        Assert.Equal("required", (string)requiredChat["tool_choice"]!);
    }

    [Theory]
    [InlineData("0", "none")]
    [InlineData("1024", "low")]
    [InlineData("4096", "medium")]
    [InlineData("16384", "high")]
    public void RequestThinkingBudgetMapsToEffort(string budget, string effort)
    {
        var gemini = (JsonObject)JsonNode.Parse(
            "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"hi\"}]}]," +
            "\"generationConfig\":{\"thinkingConfig\":{\"thinkingBudget\":" + budget + "}}}")!;
        var chat = GeminiTranslator.ToChatRequest(gemini, "m", true);
        Assert.Equal(effort, (string)chat["reasoning_effort"]!);
    }

    [Fact] public void RequestDynamicThinkingLeavesEffortUnset()
    {
        var gemini = (JsonObject)JsonNode.Parse(
            "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"hi\"}]}]," +
            "\"generationConfig\":{\"thinkingConfig\":{\"thinkingBudget\":-1}}}")!;
        var chat = GeminiTranslator.ToChatRequest(gemini, "m", true);
        Assert.Null(chat["reasoning_effort"]);
    }

    [Fact] public void RequestRoundTripsThroughChatProcessor()
    {
        var gemini = (JsonObject)JsonNode.Parse("""
        {
          "contents": [{ "role": "user", "parts": [
            { "text": "watch" },
            { "inlineData": { "mimeType": "video/mp4", "data": "AAAA" } }
          ] }],
          "generationConfig": { "thinkingConfig": { "thinkingLevel": "low" } }
        }
        """)!;
        var chat = GeminiTranslator.ToChatRequest(gemini, "muse-glimmer:UD-Q4_K_XL:1x512k-video", true);
        var plan = new ChatRequestProcessor().Process(
            "/v1/chat/completions", Encoding.UTF8.GetBytes(GeminiTranslator.Serialize(chat)));

        Assert.Equal("muse-glimmer:UD-Q4_K_XL:1x512k-video", plan.Profile);
        Assert.True(plan.WantMmproj);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(plan.Body))!;
        Assert.Equal("low", (string)decoded["reasoning_effort"]!);
        Assert.NotNull(plan.Effort);
    }

    [Fact] public void NonStreamResponse()
    {
        var openAi = (JsonObject)JsonNode.Parse("""
        {
          "id": "chatcmpl-1",
          "choices": [{
            "finish_reason": "length",
            "message": {
              "role": "assistant",
              "reasoning_content": "thinking",
              "content": "answer",
              "tool_calls": [{
                "id": "call_9",
                "type": "function",
                "function": { "name": "lookup", "arguments": "{\"q\":\"x\"}" }
              }]
            }
          }],
          "usage": {
            "prompt_tokens": 10,
            "completion_tokens": 7,
            "total_tokens": 17,
            "completion_tokens_details": { "reasoning_tokens": 2 },
            "prompt_tokens_details": { "cached_tokens": 3 }
          }
        }
        """)!;

        var result = GeminiTranslator.ToGeminiResponse(openAi, "model-x");
        Assert.Equal("chatcmpl-1", (string)result["responseId"]!);
        Assert.Equal("model-x", (string)result["modelVersion"]!);
        var candidate = result["candidates"]![0]!;
        Assert.Equal("MAX_TOKENS", (string)candidate["finishReason"]!);
        var parts = candidate["content"]!["parts"]!.AsArray();
        Assert.Equal(3, parts.Count);
        Assert.True((bool)parts[0]!["thought"]!);
        Assert.Equal("thinking", (string)parts[0]!["text"]!);
        Assert.Equal("answer", (string)parts[1]!["text"]!);
        var call = parts[2]!["functionCall"]!;
        Assert.Equal("call_9", (string)call["id"]!);
        Assert.Equal("lookup", (string)call["name"]!);
        Assert.Equal("x", (string)call["args"]!["q"]!);

        var usage = result["usageMetadata"]!;
        Assert.Equal(10L, (long)usage["promptTokenCount"]!);
        Assert.Equal(5L, (long)usage["candidatesTokenCount"]!);
        Assert.Equal(2L, (long)usage["thoughtsTokenCount"]!);
        Assert.Equal(17L, (long)usage["totalTokenCount"]!);
        Assert.Equal(3L, (long)usage["cachedContentTokenCount"]!);
    }

    [Fact] public void StreamTextReasoningAndFinish()
    {
        var translator = new GeminiStreamTranslator("model-x");
        var events = translator.Translate((JsonObject)JsonNode.Parse("""
        {
          "id": "resp-1",
          "model": "upstream-model",
          "choices": [{ "delta": { "reasoning_content": "plan" } }]
        }
        """)!);
        Assert.Single(events);
        Assert.Equal("resp-1", (string)events[0]["responseId"]!);
        var part = events[0]["candidates"]![0]!["content"]!["parts"]![0]!;
        Assert.True((bool)part["thought"]!);
        Assert.Equal("plan", (string)part["text"]!);

        events = translator.Translate((JsonObject)JsonNode.Parse(
            "{\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}")!);
        Assert.Single(events);
        part = events[0]["candidates"]![0]!["content"]!["parts"]![0]!;
        Assert.Equal("hello", (string)part["text"]!);

        events = translator.Translate((JsonObject)JsonNode.Parse("""
        {
          "choices": [{ "delta": {}, "finish_reason": "stop" }],
          "usage": { "prompt_tokens": 4, "completion_tokens": 2, "total_tokens": 6 }
        }
        """)!);
        Assert.Single(events);
        Assert.Equal("STOP", (string)events[0]["candidates"]![0]!["finishReason"]!);
        Assert.Equal(4L, (long)events[0]["usageMetadata"]!["promptTokenCount"]!);
        Assert.Empty(translator.Complete());
    }

    [Fact] public void StreamBuffersToolCallArguments()
    {
        var translator = new GeminiStreamTranslator("model-x");
        var first = translator.Translate((JsonObject)JsonNode.Parse("""
        {
          "choices": [{ "delta": { "tool_calls": [{
            "index": 0, "id": "call_a", "type": "function",
            "function": { "name": "lookup", "arguments": "{\"q\":" }
          }] } }]
        }
        """)!);
        Assert.Empty(first);

        var second = translator.Translate((JsonObject)JsonNode.Parse("""
        {
          "choices": [{ "delta": { "tool_calls": [{
            "index": 0, "function": { "arguments": "\"x\"}" }
          }] } }]
        }
        """)!);
        Assert.Empty(second);

        var done = translator.Translate((JsonObject)JsonNode.Parse(
            "{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}")!);
        Assert.Equal(2, done.Count);
        var call = done[0]["candidates"]![0]!["content"]!["parts"]![0]!["functionCall"]!;
        Assert.Equal("call_a", (string)call["id"]!);
        Assert.Equal("lookup", (string)call["name"]!);
        Assert.Equal("x", (string)call["args"]!["q"]!);
        Assert.Equal("STOP", (string)done[1]["candidates"]![0]!["finishReason"]!);
    }

    [Fact] public void StreamUsageOnlyChunkAndCompleteFallback()
    {
        var translator = new GeminiStreamTranslator("model-x");
        var events = translator.Translate((JsonObject)JsonNode.Parse(
            "{\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}")!);
        Assert.Single(events);
        Assert.Null(events[0]["usageMetadata"]);

        events = translator.Translate((JsonObject)JsonNode.Parse(
            "{\"choices\":[],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":4,\"total_tokens\":7}}")!);
        Assert.Single(events);
        Assert.Equal(3L, (long)events[0]["usageMetadata"]!["promptTokenCount"]!);
        Assert.Equal(4L, (long)events[0]["usageMetadata"]!["candidatesTokenCount"]!);

        // Stream that ends without finish_reason: Complete closes the turn.
        var fallback = new GeminiStreamTranslator("model-x");
        fallback.Translate((JsonObject)JsonNode.Parse(
            "{\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}")!);
        var complete = fallback.Complete();
        Assert.Single(complete);
        Assert.Equal("STOP", (string)complete[0]["candidates"]![0]!["finishReason"]!);
    }

    [Fact] public void ErrorBodiesUseGeminiShape()
    {
        var local = (JsonObject)JsonNode.Parse(
            Encoding.UTF8.GetString(GeminiTranslator.ErrorBody(503, "backend busy")))!;
        Assert.Equal(503, (int)local["error"]!["code"]!);
        Assert.Equal("backend busy", (string)local["error"]!["message"]!);
        Assert.Equal("UNAVAILABLE", (string)local["error"]!["status"]!);

        var upstream = (JsonObject)JsonNode.Parse(
            Encoding.UTF8.GetString(GeminiTranslator.ErrorBodyFromUpstream(429,
                Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"slow down\",\"code\":429}}")))!)!;
        Assert.Equal(429, (int)upstream["error"]!["code"]!);
        Assert.Equal("slow down", (string)upstream["error"]!["message"]!);
        Assert.Equal("RESOURCE_EXHAUSTED", (string)upstream["error"]!["status"]!);

        var routerError = (JsonObject)JsonNode.Parse(
            Encoding.UTF8.GetString(GeminiTranslator.ErrorBodyFromUpstream(503,
                Encoding.UTF8.GetBytes("{\"error\":\"model fighting\"}")))!)!;
        Assert.Equal(503, (int)routerError["error"]!["code"]!);
        Assert.Equal("model fighting", (string)routerError["error"]!["message"]!);
    }
}
