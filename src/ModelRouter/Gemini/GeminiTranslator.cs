using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelRouter.Gemini;

// Gemini generateContent/streamGenerateContent <-> OpenAI chat/completions.
// OpenCode refuses video attachments on chat-completions providers: the gate
// only accepts a generate-content route (Google package). The router already
// speaks OpenAI to the local engines, so the Gemini endpoint translates in
// both directions and keeps every feature (tools, reasoning, usage) on the
// existing chat path.
public static class GeminiTranslator
{
    public sealed record PathTarget(string Model, string Action);

    // Shared with RelayService/Effort to keep '+' and non-ASCII prompt text
    // raw instead of \uXXXX escapes.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> EffortLevels = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "minimal", "low", "medium", "high", "xhigh",
    };

    public static bool TryParsePath(string path, out PathTarget target)
    {
        target = new PathTarget("", "");
        const string betaPrefix = "/v1beta/models/";
        const string v1Prefix = "/v1/models/";
        string rest;
        if (path.StartsWith(betaPrefix, StringComparison.Ordinal))
            rest = path[betaPrefix.Length..];
        else if (path.StartsWith(v1Prefix, StringComparison.Ordinal))
            rest = path[v1Prefix.Length..];
        else
            return false;
        int colon = rest.LastIndexOf(':');
        if (colon <= 0 || colon == rest.Length - 1) return false;
        string model = Uri.UnescapeDataString(rest[..colon]);
        string action = Uri.UnescapeDataString(rest[(colon + 1)..]);
        if (model.Length == 0 || action.Length == 0) return false;
        target = new PathTarget(model, action);
        return true;
    }

    private static string Str(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static double? Num(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        return null;
    }

    public static string Serialize(JsonNode node) => node.ToJsonString(JsonOptions);

    // ---- request: Gemini -> OpenAI chat/completions ----

    public static JsonObject ToChatRequest(JsonObject gemini, string model, bool stream)
    {
        var chat = new JsonObject
        {
            ["model"] = model,
            ["stream"] = stream,
        };
        if (stream)
            chat["stream_options"] = new JsonObject { ["include_usage"] = true };
        chat["messages"] = ConvertContents(gemini);

        JsonArray? tools = ConvertTools(gemini);
        if (tools is { Count: > 0 }) chat["tools"] = tools;
        if (ConvertToolChoice(gemini) is { } toolChoice) chat["tool_choice"] = toolChoice;
        ApplyGenerationConfig(chat, gemini);
        if (gemini["reasoning_effort"] is JsonValue ev && ev.TryGetValue<string>(out var effort)
            && effort.Length > 0 && !chat.ContainsKey("reasoning_effort"))
            chat["reasoning_effort"] = effort;
        return chat;
    }

    private static JsonArray ConvertContents(JsonObject gemini)
    {
        var messages = new JsonArray();
        JsonObject? system = gemini["systemInstruction"] as JsonObject
            ?? gemini["system_instruction"] as JsonObject;
        if (system?["parts"] is JsonArray sysParts)
        {
            string text = string.Join("\n\n", TextParts(sysParts));
            if (text.Length > 0)
                messages.Add((JsonNode)new JsonObject { ["role"] = "system", ["content"] = text });
        }
        if (gemini["contents"] is not JsonArray contents)
            return messages;
        int callSeq = 0;
        foreach (var node in contents)
        {
            if (node is not JsonObject content) continue;
            if (content["parts"] is not JsonArray parts) continue;
            bool assistant = Str(content["role"]) == "model";
            AppendContent(messages, parts, assistant, ref callSeq);
        }
        return messages;
    }

    private static IEnumerable<string> TextParts(JsonArray parts)
    {
        foreach (var node in parts)
        {
            if (node is not JsonObject part) continue;
            if (part["thought"] is JsonValue tv && tv.TryGetValue<bool>(out var thought) && thought)
                continue;
            if (part["text"] is JsonValue text && text.TryGetValue<string>(out var s) && s.Length > 0)
                yield return s;
        }
    }

    private static void AppendContent(JsonArray messages, JsonArray parts, bool assistant, ref int callSeq)
    {
        var contentParts = new JsonArray();
        var textParts = new List<string>();
        var toolCalls = new JsonArray();
        var toolMessages = new List<JsonObject>();
        var mediaFollowUps = new List<JsonObject>();
        bool hasMedia = false;

        foreach (var node in parts)
        {
            if (node is not JsonObject part) continue;
            if (part["functionResponse"] is JsonObject fr)
            {
                AppendFunctionResponse(fr, toolMessages, mediaFollowUps);
                continue;
            }
            if (part["functionCall"] is JsonObject fc)
            {
                string id = Str(fc["id"]);
                if (id.Length == 0) id = $"call_{callSeq}";
                callSeq++;
                toolCalls.Add((JsonNode)new JsonObject
                {
                    ["id"] = id,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = Str(fc["name"]),
                        ["arguments"] = fc["args"] is { } args
                            ? args.ToJsonString(JsonOptions)
                            : "{}",
                    },
                });
                continue;
            }
            if (part["thought"] is JsonValue tv && tv.TryGetValue<bool>(out var thought) && thought)
                continue;
            if (part["text"] is JsonValue textNode && textNode.TryGetValue<string>(out var text))
            {
                if (text.Length == 0) continue;
                textParts.Add(text);
                contentParts.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text });
                continue;
            }
            if (part["inlineData"] is JsonObject inline)
            {
                if (InlineMediaPart(inline) is { } media)
                {
                    contentParts.Add((JsonNode)media);
                    hasMedia = true;
                }
                continue;
            }
            if (part["fileData"] is JsonObject fileData)
            {
                string mime = Str(fileData["mimeType"]);
                string uri = Str(fileData["fileUri"]);
                if (mime.Length > 0 && uri.Length > 0 && MediaPart(mime, uri) is { } media)
                {
                    contentParts.Add((JsonNode)media);
                    hasMedia = true;
                }
            }
        }

        if (assistant)
        {
            if (textParts.Count > 0 || toolCalls.Count > 0)
            {
                var msg = new JsonObject { ["role"] = "assistant" };
                if (textParts.Count > 0) msg["content"] = string.Join("\n", textParts);
                if (toolCalls.Count > 0) msg["tool_calls"] = toolCalls;
                messages.Add((JsonNode)msg);
            }
        }
        else if (textParts.Count > 0 || hasMedia)
        {
            var msg = new JsonObject { ["role"] = "user" };
            if (hasMedia)
                msg["content"] = contentParts;
            else
                msg["content"] = string.Join("\n", textParts);
            messages.Add((JsonNode)msg);
        }

        foreach (var toolMessage in toolMessages)
            messages.Add((JsonNode)toolMessage);
        if (mediaFollowUps.Count > 0)
        {
            var content = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = "Attached media from tool result:",
            });
            foreach (var media in mediaFollowUps)
                content.Add(media.DeepClone());
            messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = content });
        }
    }

    private static void AppendFunctionResponse(JsonObject fr,
        List<JsonObject> toolMessages, List<JsonObject> mediaFollowUps)
    {
        string id = Str(fr["id"]);
        if (id.Length == 0) id = Str(fr["name"]);
        if (id.Length == 0) id = "tool";
        JsonNode? response = fr["response"];
        string content = response switch
        {
            null => "",
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => response.ToJsonString(JsonOptions),
        };
        toolMessages.Add(new JsonObject
        {
            ["role"] = "tool",
            ["tool_call_id"] = id,
            ["content"] = content,
        });
        if (fr["parts"] is not JsonArray parts) return;
        foreach (var node in parts)
        {
            if (node is not JsonObject part) continue;
            if (part["inlineData"] is JsonObject inline && InlineMediaPart(inline) is { } media)
                mediaFollowUps.Add(media);
        }
    }

    private static JsonObject? InlineMediaPart(JsonObject inline)
    {
        string mime = Str(inline["mimeType"]);
        if (mime.Length == 0) mime = Str(inline["mime_type"]);
        string data = Str(inline["data"]);
        if (mime.Length == 0 || data.Length == 0) return null;
        return MediaPart(mime, $"data:{mime};base64,{data}");
    }

    private static JsonObject? MediaPart(string mime, string url)
    {
        if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            return new JsonObject
            {
                ["type"] = "video_url",
                ["video_url"] = new JsonObject { ["url"] = url },
            };
        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = url },
            };
        return null;
    }

    private static JsonArray? ConvertTools(JsonObject gemini)
    {
        if (gemini["tools"] is not JsonArray tools) return null;
        var converted = new JsonArray();
        foreach (var toolNode in tools)
        {
            if (toolNode is not JsonObject tool) continue;
            if (tool["functionDeclarations"] is not JsonArray decls) continue;
            foreach (var declNode in decls)
            {
                if (declNode is not JsonObject decl) continue;
                string name = Str(decl["name"]);
                if (name.Length == 0) continue;
                var function = new JsonObject { ["name"] = name };
                string description = Str(decl["description"]);
                if (description.Length > 0) function["description"] = description;
                JsonNode? parameters = decl["parametersJsonSchema"] ?? decl["parameters"];
                function["parameters"] = parameters is not null
                    ? parameters.DeepClone()
                    : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
                converted.Add((JsonNode)new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = function,
                });
            }
        }
        return converted;
    }

    private static JsonNode? ConvertToolChoice(JsonObject gemini)
    {
        if (gemini["toolConfig"] is not JsonObject config) return null;
        if (config["functionCallingConfig"] is not JsonObject calling) return null;
        string mode = Str(calling["mode"]).ToUpperInvariant();
        switch (mode)
        {
            case "NONE":
                return JsonValue.Create("none");
            case "AUTO":
                return JsonValue.Create("auto");
            case "ANY":
                if (calling["allowedFunctionNames"] is JsonArray names
                    && names.Count == 1
                    && names[0] is JsonValue nv
                    && nv.TryGetValue<string>(out var singleName)
                    && singleName.Length > 0)
                {
                    return new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = singleName },
                    };
                }
                return JsonValue.Create("required");
            default:
                return null;
        }
    }

    private static void ApplyGenerationConfig(JsonObject chat, JsonObject gemini)
    {
        if (gemini["generationConfig"] is not JsonObject gc) return;
        CopyNumber(gc, "maxOutputTokens", chat, "max_tokens");
        CopyNumber(gc, "temperature", chat, "temperature");
        CopyNumber(gc, "topP", chat, "top_p");
        CopyNumber(gc, "topK", chat, "top_k");
        CopyNumber(gc, "seed", chat, "seed");
        CopyNumber(gc, "presencePenalty", chat, "presence_penalty");
        CopyNumber(gc, "frequencyPenalty", chat, "frequency_penalty");
        if (gc["stopSequences"] is JsonArray stops && stops.Count > 0)
            chat["stop"] = stops.DeepClone();
        if (gc["thinkingConfig"] is JsonObject thinking
            && ThinkingToEffort(thinking) is { } effort)
            chat["reasoning_effort"] = effort;
    }

    private static void CopyNumber(JsonObject source, string from, JsonObject target, string to)
    {
        if (Num(source[from]) is { } value) target[to] = value;
    }

    private static string? ThinkingToEffort(JsonObject thinking)
    {
        string level = Str(thinking["thinkingLevel"]);
        if (level.Length > 0)
            return EffortLevels.Contains(level) ? level.ToLowerInvariant() : null;
        if (Num(thinking["thinkingBudget"]) is not { } budget) return null;
        if (budget < 0) return null; // dynamic thinking: leave the family default
        if (budget == 0) return "none";
        if (budget <= 2048) return "low";
        if (budget <= 8192) return "medium";
        return "high";
    }

    // ---- response: OpenAI -> Gemini ----

    public static JsonObject ToGeminiResponse(JsonObject openAi, string model)
    {
        var parts = new JsonArray();
        string finish = "";
        if (openAi["choices"] is JsonArray choices && choices.Count > 0
            && choices[0] is JsonObject choice)
        {
            finish = Str(choice["finish_reason"]);
            if (choice["message"] is JsonObject message)
            {
                string reasoning = Str(message["reasoning_content"]);
                if (reasoning.Length == 0) reasoning = Str(message["reasoning"]);
                if (reasoning.Length > 0)
                    parts.Add((JsonNode)new JsonObject { ["text"] = reasoning, ["thought"] = true });
                string content = Str(message["content"]);
                if (content.Length > 0)
                    parts.Add((JsonNode)new JsonObject { ["text"] = content });
                if (message["tool_calls"] is JsonArray toolCalls)
                {
                    int seq = 0;
                    foreach (var node in toolCalls)
                    {
                        if (node is JsonObject tc && ToolCallPart(tc, seq++) is { } part)
                            parts.Add((JsonNode)part);
                    }
                }
            }
        }
        var candidate = new JsonObject
        {
            ["index"] = 0,
            ["content"] = new JsonObject { ["role"] = "model", ["parts"] = parts },
            ["finishReason"] = MapFinishReason(finish),
        };
        var result = new JsonObject
        {
            ["candidates"] = new JsonArray(candidate),
            ["modelVersion"] = model,
        };
        string id = Str(openAi["id"]);
        if (id.Length > 0) result["responseId"] = id;
        if (openAi["usage"] is JsonObject usage)
            result["usageMetadata"] = MapUsage(usage);
        return result;
    }

    private static JsonObject? ToolCallPart(JsonObject tc, int seq)
    {
        if (tc["function"] is not JsonObject function) return null;
        string name = Str(function["name"]);
        if (name.Length == 0) return null;
        var call = new JsonObject
        {
            ["name"] = name,
            ["args"] = ParseArguments(Str(function["arguments"])),
        };
        string id = Str(tc["id"]);
        if (id.Length == 0) id = $"call_{seq}";
        call["id"] = id;
        return new JsonObject { ["functionCall"] = call };
    }

    private static JsonObject ParseArguments(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        try
        {
            if (JsonNode.Parse(raw) is JsonObject obj) return obj;
            if (JsonNode.Parse(raw) is { } other)
                return new JsonObject { ["value"] = other.DeepClone() };
        }
        catch
        {
            // Malformed argument JSON: return an empty object so the stream
            // still completes and the tool layer can report the bad input.
        }
        return new JsonObject();
    }

    public static string MapFinishReason(string? finish) => finish switch
    {
        "length" => "MAX_TOKENS",
        "content_filter" => "SAFETY",
        "recitation" => "RECITATION",
        _ => "STOP",
    };

    public static JsonObject MapUsage(JsonObject usage)
    {
        var result = new JsonObject();
        double? prompt = Num(usage["prompt_tokens"]) ?? Num(usage["input_tokens"]);
        double? completion = Num(usage["completion_tokens"]) ?? Num(usage["output_tokens"]);
        double? total = Num(usage["total_tokens"]);
        double? reasoning = null;
        if (usage["completion_tokens_details"] is JsonObject details)
            reasoning = Num(details["reasoning_tokens"]);
        double? cached = null;
        if (usage["prompt_tokens_details"] is JsonObject promptDetails)
            cached = Num(promptDetails["cached_tokens"]);

        if (prompt is not null) result["promptTokenCount"] = (long)prompt.Value;
        if (reasoning is > 0 && completion is not null)
        {
            result["candidatesTokenCount"] = (long)Math.Max(0, completion.Value - reasoning.Value);
            result["thoughtsTokenCount"] = (long)reasoning.Value;
        }
        else if (completion is not null)
        {
            result["candidatesTokenCount"] = (long)completion.Value;
        }
        if (total is not null)
            result["totalTokenCount"] = (long)total.Value;
        else if (prompt is not null && completion is not null)
            result["totalTokenCount"] = (long)(prompt.Value + completion.Value);
        if (cached is > 0) result["cachedContentTokenCount"] = (long)cached.Value;
        return result;
    }

    // ---- streaming: OpenAI SSE -> Gemini SSE ----

    public static async Task WriteStreamAsync(HttpContext ctx, HttpResponseMessage resp,
        string model, CancellationToken ct)
    {
        ctx.Response.ContentType = "text/event-stream";
        var translator = new GeminiStreamTranslator(model);
        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            bool errored = false;
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string payload = line[5..].Trim();
                if (payload.Length == 0) continue;
                if (payload == "[DONE]") break;
                JsonObject? chunk;
                try { chunk = JsonNode.Parse(payload) as JsonObject; }
                catch { continue; }
                if (chunk is null) continue;
                if (chunk["error"] is not null)
                {
                    byte[] error = ErrorBodyFromUpstream(502, Encoding.UTF8.GetBytes(chunk.ToJsonString(JsonOptions)));
                    await WriteEventAsync(ctx, Encoding.UTF8.GetString(error), ct);
                    errored = true;
                    break;
                }
                foreach (var ev in translator.Translate(chunk))
                    await WriteEventAsync(ctx, ev.ToJsonString(JsonOptions), ct);
            }
            if (!errored)
            {
                foreach (var ev in translator.Complete())
                    await WriteEventAsync(ctx, ev.ToJsonString(JsonOptions), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client gave up mid-stream.
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[gemini] stream error: {ex.Message}");
        }
    }

    public static async Task WriteJsonAsync(HttpContext ctx, HttpResponseMessage resp,
        string model, CancellationToken ct)
    {
        ctx.Response.ContentType = "application/json";
        try
        {
            string raw = await resp.Content.ReadAsStringAsync(ct);
            JsonObject? decoded;
            try { decoded = JsonNode.Parse(raw) as JsonObject; }
            catch { decoded = null; }
            if (decoded is null)
            {
                await ctx.Response.WriteAsync(
                    Encoding.UTF8.GetString(ErrorBody(502, "invalid upstream response")), ct);
                return;
            }
            if (decoded["error"] is not null)
            {
                await ctx.Response.WriteAsync(
                    Encoding.UTF8.GetString(ErrorBodyFromUpstream(502, Encoding.UTF8.GetBytes(raw))), ct);
                return;
            }
            JsonObject gemini = ToGeminiResponse(decoded, model);
            await ctx.Response.WriteAsync(gemini.ToJsonString(JsonOptions), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[gemini] json error: {ex.Message}");
        }
    }

    private static async Task WriteEventAsync(HttpContext ctx, string json, CancellationToken ct)
    {
        await ctx.Response.WriteAsync($"data: {json}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    // ---- errors ----

    public static byte[] ErrorBody(int status, string message)
    {
        var error = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = status,
                ["message"] = message,
                ["status"] = StatusName(status),
            },
        };
        return Encoding.UTF8.GetBytes(error.ToJsonString(JsonOptions));
    }

    public static byte[] ErrorBodyFromUpstream(int status, byte[] body)
    {
        string raw;
        try { raw = Encoding.UTF8.GetString(body); }
        catch { raw = ""; }
        string message = raw;
        int code = status;
        try
        {
            if (JsonNode.Parse(raw) is JsonObject obj)
            {
                JsonNode? error = obj["error"];
                if (error is JsonObject errorObj)
                {
                    string m = Str(errorObj["message"]);
                    if (m.Length > 0) message = m;
                    if (Num(errorObj["code"]) is { } c) code = (int)c;
                }
                else if (error is JsonValue ev && ev.TryGetValue<string>(out var es) && es.Length > 0)
                {
                    message = es;
                }
                else if (Str(obj["message"]) is { Length: > 0 } om)
                {
                    message = om;
                }
            }
        }
        catch
        {
            // Plain text upstream error.
        }
        if (string.IsNullOrWhiteSpace(message))
            message = $"upstream returned HTTP {status}";
        return ErrorBody(code, message);
    }

    private static string StatusName(int status) => status switch
    {
        400 => "INVALID_ARGUMENT",
        401 => "UNAUTHENTICATED",
        403 => "PERMISSION_DENIED",
        404 => "NOT_FOUND",
        429 => "RESOURCE_EXHAUSTED",
        500 => "INTERNAL",
        503 => "UNAVAILABLE",
        504 => "DEADLINE_EXCEEDED",
        _ => "UNKNOWN",
    };
}

public sealed class GeminiStreamTranslator
{
    private sealed class ToolCallAccumulator
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; } = new();
    }

    private readonly string _model;
    private readonly Dictionary<int, ToolCallAccumulator> _toolCalls = new();
    private readonly List<int> _toolOrder = new();
    private readonly List<JsonObject> _events = new();
    private string? _responseId;
    private string? _modelVersion;
    private JsonObject? _usage;
    private bool _finishSent;
    private int _generatedIds;

    public GeminiStreamTranslator(string model) => _model = model;

    public IReadOnlyList<JsonObject> Translate(JsonObject chunk)
    {
        _events.Clear();
        if (chunk["id"] is JsonValue idv && idv.TryGetValue<string>(out var id) && id.Length > 0)
            _responseId = id;
        if (chunk["model"] is JsonValue mv && mv.TryGetValue<string>(out var model) && model.Length > 0)
            _modelVersion = model;
        bool hasUsage = false;
        if (chunk["usage"] is JsonObject usageObj)
        {
            _usage = GeminiTranslator.MapUsage(usageObj);
            hasUsage = true;
        }

        bool finishHere = false;
        if (chunk["choices"] is JsonArray choices && choices.Count > 0
            && choices[0] is JsonObject choice)
        {
            if (choice["delta"] is JsonObject delta)
            {
                var parts = new JsonArray();
                string reasoning = Str(delta["reasoning_content"]);
                if (reasoning.Length == 0) reasoning = Str(delta["reasoning"]);
                if (reasoning.Length > 0)
                    parts.Add((JsonNode)new JsonObject { ["text"] = reasoning, ["thought"] = true });
                string content = Str(delta["content"]);
                if (content.Length > 0)
                    parts.Add((JsonNode)new JsonObject { ["text"] = content });
                if (delta["tool_calls"] is JsonArray toolCalls)
                    AccumulateToolCalls(toolCalls);
                if (parts.Count > 0)
                    EmitParts(parts);
            }
            string finish = Str(choice["finish_reason"]);
            if (finish.Length > 0)
            {
                JsonArray toolParts = TakeToolParts();
                if (toolParts.Count > 0)
                    EmitParts(toolParts);
                EmitFinish(GeminiTranslator.MapFinishReason(finish), includeUsage: true);
                finishHere = true;
            }
        }

        if (hasUsage && !finishHere && _usage is not null)
            EmitUsageOnly();

        return _events;
    }

    // Upstream streams can end without an explicit finish_reason (or after a
    // client-visible error). Flush pending tool calls and close the turn so
    // the Gemini adapter always sees a finish event.
    public IReadOnlyList<JsonObject> Complete()
    {
        _events.Clear();
        if (_finishSent) return _events;
        JsonArray toolParts = TakeToolParts();
        if (toolParts.Count > 0) EmitParts(toolParts);
        EmitFinish("STOP", includeUsage: true);
        return _events;
    }

    private static string Str(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private void AccumulateToolCalls(JsonArray toolCalls)
    {
        foreach (var node in toolCalls)
        {
            if (node is not JsonObject tc) continue;
            int index = 0;
            if (tc["index"] is JsonValue iv && iv.TryGetValue<int>(out var parsed)) index = parsed;
            else if (tc["index"] is JsonValue dv && dv.TryGetValue<double>(out var d)) index = (int)d;
            if (!_toolCalls.TryGetValue(index, out var acc))
            {
                acc = new ToolCallAccumulator();
                _toolCalls[index] = acc;
                _toolOrder.Add(index);
            }
            string id = Str(tc["id"]);
            if (id.Length > 0) acc.Id = id;
            if (tc["function"] is JsonObject function)
            {
                string name = Str(function["name"]);
                if (name.Length > 0 && acc.Name.Length == 0) acc.Name = name;
                if (function["arguments"] is JsonValue av && av.TryGetValue<string>(out var args))
                {
                    if (args.Length > 0) acc.Arguments.Append(args);
                }
                else if (function["arguments"] is JsonObject argsObj)
                {
                    acc.Arguments.Append(argsObj.ToJsonString());
                }
            }
        }
    }

    private JsonArray TakeToolParts()
    {
        var parts = new JsonArray();
        if (_toolCalls.Count == 0) return parts;
        foreach (int index in _toolOrder)
        {
            if (!_toolCalls.TryGetValue(index, out var acc)) continue;
            if (acc.Name.Length == 0) continue;
            string id = acc.Id;
            if (id.Length == 0) id = $"call_{_generatedIds++}";
            var call = new JsonObject
            {
                ["id"] = id,
                ["name"] = acc.Name,
                ["args"] = ParseToolArguments(acc.Arguments.ToString()),
            };
            parts.Add((JsonNode)new JsonObject { ["functionCall"] = call });
        }
        _toolCalls.Clear();
        _toolOrder.Clear();
        return parts;
    }

    private static JsonObject ParseToolArguments(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        try
        {
            if (JsonNode.Parse(raw) is JsonObject obj) return obj;
            if (JsonNode.Parse(raw) is { } other)
                return new JsonObject { ["value"] = other.DeepClone() };
        }
        catch
        {
            // Keep the turn streamable; an argument parse error surfaces at
            // the tool layer instead of breaking the SSE connection.
        }
        return new JsonObject();
    }

    private void EmitParts(JsonArray parts)
    {
        var candidate = new JsonObject
        {
            ["index"] = 0,
            ["content"] = new JsonObject { ["role"] = "model", ["parts"] = parts },
        };
        var ev = new JsonObject { ["candidates"] = new JsonArray(candidate) };
        AddMeta(ev);
        _events.Add(ev);
    }

    private void EmitFinish(string reason, bool includeUsage)
    {
        var candidate = new JsonObject
        {
            ["index"] = 0,
            ["finishReason"] = reason,
        };
        var ev = new JsonObject { ["candidates"] = new JsonArray(candidate) };
        if (includeUsage && _usage is not null)
            ev["usageMetadata"] = _usage.DeepClone();
        AddMeta(ev);
        _events.Add(ev);
        _finishSent = true;
    }

    private void EmitUsageOnly()
    {
        if (_usage is null) return;
        var ev = new JsonObject { ["usageMetadata"] = _usage.DeepClone() };
        AddMeta(ev);
        _events.Add(ev);
    }

    private void AddMeta(JsonObject ev)
    {
        ev["modelVersion"] = _modelVersion ?? _model;
        if (_responseId is not null) ev["responseId"] = _responseId;
        if (_model.Length == 0 && _modelVersion is not null) ev["modelVersion"] = _modelVersion;
    }
}
