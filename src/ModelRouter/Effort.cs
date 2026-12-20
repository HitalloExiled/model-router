using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelRouter.Configuration;

namespace ModelRouter;

public static class Effort
{
    private const string ChatPath = "/v1/chat/completions";
    private const string MessagesPath = "/v1/messages";
    private static readonly string[] budgetKeys = { "reasoning_budget_tokens", "thinking_budget_tokens" };

    // No family gets an injected reasoning budget: llama.cpp treats
    // reasoning_budget_tokens as a hard sampler cap (it forces the
    // end-of-thinking tag), and the sampler re-arms on a new think token, so
    // a cap can land mid-answer. The template effort is the only control; a
    // client-provided budget is forwarded as-is.

    // One concise example beats an abstract instruction. Prepended to the
    // client system (qwen3.8 low/medium). Bonsai keeps no style.
    public const string FEWSHOT_STYLE =
        "Example of the desired style:\n" +
        "Question: What is 17*24?\n" +
        "17*24 = 17*20 + 17*4 = 408.\n" +
        "408\n\n" +
        "Solve the next task in the same concise style: at most one sentence of " +
        "reasoning, then the answer on its own line, without labels.";

    public sealed record EffortPolicy(string Template);

    public sealed record EffortMeta(
        string? Effort,
        string? Origin,
        string? Template,
        object? Budget,
        bool ToolLoop = false,
        bool Style = false)
    {
        // One-line decision for the request log: what the client asked for,
        // which template was applied, where the budget came from and whether
        // the style/tool-loop tweaks fired. Null when effort was not touched,
        // so a plain request does not grow a meaningless tag.
        public string? Describe()
        {
            if (Effort is null && Template is null && !Style && !ToolLoop)
                return null;
            var parts = new List<string>
            {
                $"effort={Effort ?? "none"}"
                    + (Template is not null && Template != Effort ? $"->{Template}" : ""),
                $"origin={Origin ?? "-"}",
                $"budget={Budget?.ToString() ?? "none"}",
            };
            if (Style) parts.Add("style=on");
            if (ToolLoop) parts.Add("tool_loop=on");
            return string.Join(" ", parts);
        }
    }

    // Model family alias -> {tier: template reasoning_effort}. No tier carries a
    // token budget: the cap is what hard-cropped reasoning (qwen4 512/1536) and
    // can force the transition mid-answer. The template alone controls effort.
    private static readonly Dictionary<string, Dictionary<string, EffortPolicy>> policy = new()
    {
        [ModelCatalog.Qwen38] = new Dictionary<string, EffortPolicy>
        {
            ["none"] = new("none"),
            ["low"] = new("low"),
            ["medium"] = new("medium"),
            ["high"] = new("xhigh"),
            ["xhigh"] = new("xhigh"),
        },
        [ModelCatalog.Bonsai] = new Dictionary<string, EffortPolicy>
        {
            ["none"] = new("none"),
            // Keep low on the medium template. The template's own "low"
            // instruction ("keep your thinking brief") measured *more*
            // reasoning than medium (11.9k vs 4.0k chars, 2026-12-04).
            ["low"] = new("medium"),
            ["medium"] = new("medium"),
            ["high"] = new("xhigh"),
            ["xhigh"] = new("xhigh"),
        },
        // Qwen4's template accepts low/high/xhigh/off; `medium` is rejected
        // with HTTP 400/500, so it maps to the `high` template.
        [ModelCatalog.Qwen4] = new Dictionary<string, EffortPolicy>
        {
            ["none"] = new("none"),
            ["low"] = new("low"),
            ["medium"] = new("high"),
            ["high"] = new("xhigh"),
            ["xhigh"] = new("xhigh"),
        },
        // Muse's template accepts exactly low/medium/high/xhigh (anything else
        // raises inside the template) and has no off switch: a level it does not
        // know is dropped by the engine and the xhigh default returns.
        [ModelCatalog.MuseGlimmer] = new Dictionary<string, EffortPolicy>
        {
            ["none"] = new("low"),
            ["low"] = new("low"),
            ["medium"] = new("medium"),
            ["high"] = new("high"),
            ["xhigh"] = new("xhigh"),
        },
    };

    private static readonly Dictionary<string, Dictionary<string, string>> styles = new()
    {
        [ModelCatalog.Qwen38] = new Dictionary<string, string>
        {
            ["low"] = FEWSHOT_STYLE,
            ["medium"] = FEWSHOT_STYLE,
        },
    };

    private static readonly Dictionary<string, string> aliases = new() { ["minimal"] = "low" };

    // Families whose template has no off switch. Forwarding "none" would be
    // dropped by the engine (and the default strength would come back), so it
    // is replaced by the lowest strength instead.
    private static readonly HashSet<string> noThinkingOff = new() { ModelCatalog.MuseGlimmer };

    // Strata accepts only none/low/medium/high. xhigh is clamped to high, and
    // no few-shot style is injected: the engine's template is the control.
    private static readonly Dictionary<string, string> strataLevels = new()
    {
        ["none"] = "none",
        ["low"] = "low",
        ["medium"] = "medium",
        ["high"] = "high",
        ["xhigh"] = "high",
    };

    // Mirror python json.dumps(ensure_ascii=False): keep '+' and non-ASCII raw
    // instead of escaping them (\u002B, \u00e1) in the forwarded body.
    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // Unknown family falls back to the qwen3.8 table: effort like Qwen is the
    // safe default.
    public static EffortPolicy GetPolicy(string? family, string tier)
    {
        var table = family is not null && policy.TryGetValue(family, out var t) ? t : policy[ModelCatalog.Qwen38];
        return table.TryGetValue(tier, out var p) ? p : new EffortPolicy("medium");
    }

    private static bool Truthy(JsonNode? node)
    {
        if (node is null) return false;
        if (node is JsonArray a) return a.Count > 0;
        if (node is JsonObject o) return o.Count > 0;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s)) return s.Length > 0;
            if (v.TryGetValue<double>(out var d)) return d != 0;
            return true;
        }
        return false;
    }

    private static JsonNode? Clone(JsonNode? node)
        => node is null ? null : JsonNode.Parse(node.ToJsonString());

    private static string SafeString(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static JsonObject GetOrCreateObject(JsonObject obj, string key)
    {
        if (obj[key] is JsonObject existing) return existing;
        var created = new JsonObject();
        obj[key] = created;
        return created;
    }

    // ---- resolve_effort ----
    public static (string? effort, string? origin) Resolve(JsonNode? root, string? suffixEffort)
    {
        string effort = SafeString(root?["reasoning_effort"]);
        string origin = "client";
        if (string.IsNullOrWhiteSpace(effort))
        {
            var ctk = root?["chat_template_kwargs"];
            effort = ctk is JsonObject co ? SafeString(co["reasoning_effort"]) : "";
            origin = "client-kwargs";
        }
        if (string.IsNullOrWhiteSpace(effort))
        {
            effort = suffixEffort ?? "";
            origin = "suffix";
        }
        if (string.IsNullOrWhiteSpace(effort))
            return (null, null);
        string tier = effort.Trim().ToLowerInvariant();
        if (aliases.TryGetValue(tier, out var a) && a is not null)
            tier = a;
        return (tier, origin);
    }

    // ---- client_thinking_mode ----
    public static string? ThinkingMode(JsonNode? root, string path)
    {
        if (root is not JsonObject r) return null;
        if (path.StartsWith(MessagesPath) && r["thinking"] is JsonObject th)
        {
            string t = SafeString(th["type"]);
            if (t is "enabled" or "disabled") return t;
        }
        if (r["chat_template_kwargs"] is JsonObject ctk && ctk["enable_thinking"] is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b ? "enabled" : "disabled";
            if (v.TryGetValue<string>(out var s))
            {
                if (s == "false") return "disabled";
                if (s == "true") return "enabled";
            }
        }
        return null;
    }

    // ---- has_explicit_budget ----
    public static bool HasExplicitBudget(JsonNode? root, string path)
    {
        if (root is not JsonObject r) return false;
        foreach (var key in budgetKeys)
            if (r.ContainsKey(key)) return true;
        if (path.StartsWith(MessagesPath))
        {
            if (r["thinking"] is JsonObject th
                && SafeString(th["type"]) == "enabled"
                && th.ContainsKey("budget_tokens"))
                return true;
            if (r["extra_params"] is JsonObject ep)
                foreach (var key in budgetKeys)
                    if (ep.ContainsKey(key)) return true;
        }
        return false;
    }


    // ---- inject_style ----
    public static void InjectStyle(JsonObject decoded, string path, string style)
    {
        if (path.StartsWith(MessagesPath))
        {
            var system = decoded["system"];
            if (system is JsonArray arr)
            {
                var first = new JsonObject { ["type"] = "text", ["text"] = style };
                var newArr = new JsonArray(first);
                foreach (var item in arr) newArr.Add(Clone(item));
                decoded["system"] = newArr;
            }
            else if (system is JsonValue sv && sv.TryGetValue<string>(out var s) && s.Length > 0)
            {
                decoded["system"] = style + "\n\n" + s;
            }
            else
            {
                decoded["system"] = style;
            }
            return;
        }
        if (decoded["messages"] is not JsonArray messages) return;
        foreach (var msgNode in messages)
        {
            if (msgNode is not JsonObject msg || SafeString(msg["role"]) != "system") continue;
            var content = msg["content"];
            if (content is JsonArray contentArr)
            {
                var first = new JsonObject { ["type"] = "text", ["text"] = style };
                var newArr = new JsonArray(first);
                foreach (var item in contentArr) newArr.Add(Clone(item));
                msg["content"] = newArr;
            }
            else if (content is JsonValue cv && cv.TryGetValue<string>(out var cs) && cs.Length > 0)
            {
                msg["content"] = style + "\n\n" + cs;
            }
            else
            {
                msg["content"] = style;
            }
            return;
        }
        messages.Insert(0, new JsonObject { ["role"] = "system", ["content"] = style });
    }

    // ---- has_tool_context ----
    public static bool HasToolContext(JsonNode? root)
    {
        if (root is not JsonObject r) return false;
        if (Truthy(r["tools"])) return true;
        if (r["messages"] is JsonArray messages)
        {
            foreach (var msgNode in messages)
            {
                if (msgNode is not JsonObject msg) continue;
                string role = SafeString(msg["role"]);
                if (role is "tool" or "function") return true;
                if (msg["content"] is JsonArray parts)
                {
                    foreach (var part in parts)
                        if (part is JsonObject p && SafeString(p["type"]) is "tool_result" or "tool_use")
                            return true;
                }
            }
        }
        return false;
    }

    // ---- compaction detection ----
    // OpenCode compaction is an ordinary chat completion: it keeps the tool
    // list (so the cached prefix stays valid) and asks the model to summarize.
    // These are the prompts the harness sends; match on text so the summarizer
    // never spends a tool budget thinking.
    private static readonly string[] compactionMarkers =
    {
        "summarize what was done in this conversation",
        "you must summarize the conversation above",
        "update the existing checkpoint in the conversation above",
        "return only the updated markdown sections",
        // NOTE: do not match "serialized record of earlier conversation":
        // OpenCode injects that checkpoint header into every normal turn after
        // a compaction, so it would pin the rest of the session to none.
    };

    public static bool IsCompactionRequest(JsonNode? root)
    {
        if (root is not JsonObject r) return false;
        // Only the system and the last user message are the instruction. The
        // conversation history can quote a marker (e.g. a session discussing
        // compaction), and after a compaction the checkpoint header is part of
        // the history; scanning it all would pin normal turns to none.
        var sb = new StringBuilder();
        AppendText(sb, r["system"]);
        JsonObject? lastUser = null;
        if (r["messages"] is JsonArray messages)
        {
            foreach (var msgNode in messages)
            {
                if (msgNode is not JsonObject msg) continue;
                if (SafeString(msg["role"]) == "system")
                    AppendText(sb, msg["content"]);
                else if (SafeString(msg["role"]) == "user")
                    lastUser = msg;
            }
        }
        if (lastUser is not null) AppendText(sb, lastUser["content"]);
        string text = sb.ToString();
        foreach (var marker in compactionMarkers)
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    // Content is either a string or an array of parts ({type:"text",text:...}).
    private static void AppendText(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case JsonValue v when v.TryGetValue<string>(out var s):
                sb.Append('\n').Append(s);
                break;
            case JsonArray arr:
                foreach (var item in arr)
                    AppendText(sb, item is JsonObject part ? part["text"] : item);
                break;
        }
    }

    // ---- apply_effort_policy (mutates) ----
    private static bool ApplyEffortPolicy(JsonObject decoded, string path, string effort,
        string? family, ref EffortMeta meta, List<string> notes)
    {
        // No family gets a compaction override: the client's effort is kept
        // for the summary too. Forcing a distinct template for compaction
        // changes the head of the prompt (Qwen4 renders "Reasoning effort is
        // set to <effort>." as the first system tokens; measured 2026-12-08:
        // 223,607 tokens re-prefilled in 71.3 s for a prefix the slot already
        // held) and throws away the KV cache. IsCompactionRequest stays as a
        // pure detector for diagnostics, never as a policy input.
        var p = GetPolicy(family, effort);
        string template = p.Template;
        meta = meta with { Template = template };
        if (effort == "none" && noThinkingOff.Contains(family ?? ""))
        {
            notes.Add("no thinking-off in this template: effort none->low");
            effort = "low";
        }
        bool toolLoop = family == ModelCatalog.Bonsai && effort != "none" && HasToolContext(decoded);
        if (toolLoop) meta = meta with { ToolLoop = true };
        string? mode = ThinkingMode(decoded, path);
        if (mode == "disabled")
        {
            notes.Add("thinking disabled by client");
            return false;
        }
        if (effort == "none")
        {
            if (mode == "enabled")
            {
                notes.Add("thinking enabled by client");
                return false;
            }
            if (path.StartsWith(MessagesPath))
            {
                var ctk = GetOrCreateObject(decoded, "chat_template_kwargs");
                ctk["enable_thinking"] = false;
                ctk.Remove("reasoning_effort");
                decoded.Remove("reasoning_effort");
            }
            else
            {
                decoded["reasoning_effort"] = "none";
            }
            notes.Add("effort none");
            return true;
        }
        if (styles.TryGetValue(family ?? "", out var famStyle) && famStyle.TryGetValue(effort, out var style))
        {
            InjectStyle(decoded, path, style);
            meta = meta with { Style = true };
            notes.Add("style injected");
        }
        // No budget is injected for any family: a token cap hard-crops
        // reasoning and can force the transition mid-answer. The template
        // effort is the only control; a client-provided budget is kept.
        if (path.StartsWith(MessagesPath))
        {
            var ctk = GetOrCreateObject(decoded, "chat_template_kwargs");
            ctk["enable_thinking"] = true;
            ctk["reasoning_effort"] = template;
            decoded.Remove("reasoning_effort");
            notes.Add($"effort {effort}->{template}");
            if (HasExplicitBudget(decoded, path))
            {
                meta = meta with { Budget = "client" };
                notes.Add("budget kept from client");
            }
            return true;
        }
        decoded["reasoning_effort"] = template;
        notes.Add($"effort {effort}->{template}");
        if (HasExplicitBudget(decoded, path))
        {
            meta = meta with { Budget = "client" };
            notes.Add("budget kept from client");
        }
        return true;
    }

    // Strata's effort surface is narrower than the family templates: the level is
// passed through (xhigh -> high) and, on /v1/messages, carried by
// output_config.effort instead of chat_template_kwargs.reasoning_effort.
    private static bool ApplyStrataEffort(JsonObject decoded, string path, string effort,
        ref EffortMeta meta, List<string> notes)
    {
        string template = strataLevels.TryGetValue(effort, out var t) ? t : "medium";
        meta = meta with { Template = template };
        string? mode = ThinkingMode(decoded, path);
        if (mode == "disabled")
        {
            notes.Add("thinking disabled by client");
            return false;
        }
        if (effort == "none" && mode == "enabled")
        {
            notes.Add("thinking enabled by client");
            return false;
        }
        if (path.StartsWith(MessagesPath))
        {
            var output = GetOrCreateObject(decoded, "output_config");
            output["effort"] = template;
            if (decoded["chat_template_kwargs"] is JsonObject ctk)
                ctk.Remove("reasoning_effort");
            decoded.Remove("reasoning_effort");
        }
        else
        {
            decoded["reasoning_effort"] = template;
        }
        notes.Add(effort == template
            ? $"effort {effort} (strata)"
            : $"effort {effort}->{template} (strata)");
        if (HasExplicitBudget(decoded, path))
        {
            meta = meta with { Budget = "client" };
            notes.Add("budget kept from client");
        }
        return true;
    }

    // ---- normalize_chat_body (mutates, returns) ----
    public sealed record NormalizeResult(string Profile, byte[] NewBody, string Note, bool WantMmproj, EffortMeta Meta);

    public static NormalizeResult Normalize(string path, byte[]? body, Routing.RouteRequest? route = null,
        string? finalProfile = null, string? engine = null)
    {
        string json = body is { Length: > 0 } b ? Encoding.UTF8.GetString(b) : "{}";
        JsonObject decoded = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        Routing.RouteRequest r = route ?? Routing.For(decoded);
        string profile = finalProfile ?? r.Profile;
        // The effective engine decides the effort surface. Resolving from the
        // plan keeps this pure for tests; the request path passes it explicitly.
        if (engine is null && !string.IsNullOrEmpty(profile))
            engine = Engines.Plan(profile).Effective;
        var notes = new List<string>(r.Notes);
        bool modified = false;
        var meta = new EffortMeta(null, null, null, null, false);

        var (effort, origin) = Resolve(decoded, r.Effort);
        meta = meta with { Effort = effort, Origin = origin };
        if (effort is not null && !policy[ModelCatalog.Qwen38].ContainsKey(effort))
        {
            notes.Add($"ignored unsupported effort {effort}");
            if (path.StartsWith(ChatPath))
                decoded.Remove("reasoning_effort");
            else if (decoded["chat_template_kwargs"] is JsonObject ctk)
                ctk.Remove("reasoning_effort");
            modified = true;
            effort = null;
            meta = meta with { Effort = null };
        }
        string? family = Profiles.Family(profile);
        if (effort is not null)
        {
            bool changed = engine == Engines.Strata
                ? ApplyStrataEffort(decoded, path, effort, ref meta, notes)
                : ApplyEffortPolicy(decoded, path, effort, family, ref meta, notes);
            modified = modified || changed;
        }

        byte[] newBody = modified ? Encoding.UTF8.GetBytes(decoded.ToJsonString(jsonOptions)) : (body ?? Array.Empty<byte>());
        string note = notes.Count > 0 ? " (" + string.Join(", ", notes) + ")" : "";
        return new NormalizeResult(profile, newBody, note, r.WantMmproj, meta);
    }
}
