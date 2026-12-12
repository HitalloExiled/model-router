using System.Text;
using System.Text.Json.Nodes;

// Deterministic quality A/B for the Qwen4 family (and any chat backend).
//
// The battery is intentionally task-graded where it can be: numbers, JSON and
// an exact token are compared automatically, the bug review is checked for the
// right keywords, and everything is printed so a human can eyeball the rest.
// Temperature 0 + fixed seed, so two boots differ only by the weights.
//
// Env:
//   E2E_BASE    backend base URL (default http://127.0.0.1:18092)
//   E2E_MODEL   alias the launcher registered
//   E2E_TAG     label written into every record (default run)
//   E2E_EFFORT  off|xhigh (default off; xhigh sends enable_thinking + effort)
//   E2E_MAX_TOKENS  cap (default 4096, xhigh uses 8192)
//   E2E_OUT     JSONL output (default /tmp/opencode/quality-<tag>.jsonl)

string baseUrl = (Environment.GetEnvironmentVariable("E2E_BASE") ?? "http://127.0.0.1:18092").TrimEnd('/');
string model = Environment.GetEnvironmentVariable("E2E_MODEL") ?? "qwen4:GSQ-RCO-IQ3_XXS:2x128k";
string tag = Environment.GetEnvironmentVariable("E2E_TAG") ?? "run";
string effort = (Environment.GetEnvironmentVariable("E2E_EFFORT") ?? "off").ToLowerInvariant();
int maxTokens = int.Parse(Environment.GetEnvironmentVariable("E2E_MAX_TOKENS")
    ?? (effort == "off" ? "4096" : "8192"));
string outPath = Environment.GetEnvironmentVariable("E2E_OUT") ?? $"/tmp/opencode/quality-{tag}.jsonl";

if (effort is not ("off" or "xhigh"))
{
    Console.Error.WriteLine($"E2E_EFFORT must be off|xhigh (got {effort})");
    return 2;
}

var tasks = new List<Task>
{
    new("digitsum", "What is the sum of the decimal digits of 2^1000? Answer with the number only.",
        a => int.TryParse(LastInteger(a), out var n) && n == 1366),
    new("primes", "How many prime numbers are less than 100? Answer with the number only.",
        a => int.TryParse(LastInteger(a), out var n) && n == 25),
    new("merge", "Merge overlapping intervals: [[1,3],[2,6],[8,10],[15,18]]. Answer with only the JSON array.",
        a => NormalizeJson(a) == "[[1,6],[8,10],[15,18]]"),
    new("duration", "Convert 1h30m45s to seconds. Answer with the number only.",
        a => int.TryParse(LastInteger(a), out var n) && n == 5445),
    new("toolcall",
        "Call the tool get_weather for Paris in celsius. Answer with only a JSON object like " +
        "{\"name\":\"get_weather\",\"arguments\":{\"city\":\"...\",\"unit\":\"...\"}}.",
        a =>
        {
            var o = TryParseObject(a);
            var name = o?["name"]?.GetValue<string>() ?? "";
            var city = o?["arguments"]?["city"]?.GetValue<string>() ?? "";
            return name == "get_weather" && city.Equals("Paris", StringComparison.OrdinalIgnoreCase);
        }),
    new("bugreview",
        "Find the bug and give the corrected loop line, at most 40 words.\n" +
        "```csharp\nstatic int Sum(int[] a) { int s = 0; for (int i = 0; i <= a.Length; i++) s += a[i]; return s; }\n```",
        a =>
        {
            string x = a.Replace(" ", "").ToLowerInvariant();
            bool bounds = x.Contains("<a.length") || x.Contains("i<a.length") || x.Contains("i<a.len");
            bool saysWhy = a.Contains("out of range", StringComparison.OrdinalIgnoreCase)
                || a.Contains("out-of-range", StringComparison.OrdinalIgnoreCase)
                || a.Contains("IndexOutOfRange", StringComparison.OrdinalIgnoreCase)
                || a.Contains("fora do intervalo", StringComparison.OrdinalIgnoreCase);
            return bounds && saysWhy;
        }),
    new("compact",
        "Summarize in at most 35 words, keeping both numbers: \"The router keeps two 131072-token " +
        "slots warm and unloads the backend after 6 h idle. Restored slots skip the prefill: 93437 " +
        "tokens evaluated before, 548 after a growing-tail request.\"",
        a => WordCount(a) is > 0 and <= 40
             && (a.Contains("131072") || a.Contains("128K") || a.Contains("131k", StringComparison.OrdinalIgnoreCase))
             && (a.Contains("6 h") || a.Contains("6h") || a.Contains("six hours", StringComparison.OrdinalIgnoreCase))),
    new("exact", "Reply with exactly this token and nothing else: BLUE-FALCON-7391",
        a => a.Trim().Trim('"', '.', '`').Contains("BLUE-FALCON-7391", StringComparison.Ordinal)),
};

using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
using var writer = new StreamWriter(outPath, append: false) { AutoFlush = true };

Console.WriteLine($"tag={tag} effort={effort} model={model} base={baseUrl} max_tokens={maxTokens}");
int passed = 0;
foreach (var t in tasks)
{
    var body = new JsonObject
    {
        ["model"] = model,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = t.Prompt }),
        ["max_tokens"] = maxTokens,
        ["temperature"] = 0,
        ["seed"] = 1234,
        ["stream"] = false,
    };
    if (effort == "off")
        body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
    else
        body["chat_template_kwargs"] = new JsonObject
        {
            ["enable_thinking"] = true,
            ["reasoning_effort"] = effort,
        };

    using var resp = await http.PostAsync($"{baseUrl}/v1/chat/completions",
        new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
    string raw = await resp.Content.ReadAsStringAsync();
    JsonNode? n = null;
    try { n = JsonNode.Parse(raw); } catch { }
    string answer = n?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
    string reasoning = n?["choices"]?[0]?["message"]?["reasoning_content"]?.GetValue<string>() ?? "";
    string finish = n?["choices"]?[0]?["finish_reason"]?.GetValue<string>() ?? "";
    bool? ok = (int)resp.StatusCode == 200 ? t.Judge(answer) : null;
    if (ok == true) passed++;

    var rec = new JsonObject
    {
        ["tag"] = tag,
        ["effort"] = effort,
        ["model"] = model,
        ["task"] = t.Name,
        ["status"] = (int)resp.StatusCode,
        ["ok"] = ok,
        ["finish"] = finish,
        ["answer_chars"] = answer.Length,
        ["reasoning_chars"] = reasoning.Length,
        ["predicted_tokens"] = n?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0,
        ["predicted_tps"] = Round(n?["timings"]?["predicted_per_second"]?.GetValue<double>() ?? 0),
        ["answer"] = Truncate(answer, 500),
        ["reasoning_tail"] = reasoning.Length > 200 ? reasoning[^200..] : reasoning,
        ["error"] = (int)resp.StatusCode == 200 ? null : Truncate(raw, 200),
    };
    writer.WriteLine(rec.ToJsonString());
    Console.WriteLine($"{(ok == true ? "PASS" : ok == false ? "FAIL" : "ERR ")} {t.Name,-10} " +
        $"chars={answer.Length,-5} reasoning={reasoning.Length,-6} finish={finish,-10} " +
        $"answer={Truncate(answer.Replace('\n', ' '), 90)}");
}
Console.WriteLine($"score: {passed}/{tasks.Count}");
return passed == tasks.Count ? 0 : 1;

static double Round(double v) => Math.Round(v, 1);
static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

static string LastInteger(string s)
{
    // Last run of digits in the text; ignores thousands separators.
    string best = "";
    var cur = new StringBuilder();
    foreach (char c in s)
    {
        if (char.IsDigit(c)) { cur.Append(c); if (cur.Length > best.Length) best = cur.ToString(); }
        else cur.Clear();
    }
    return best;
}

static JsonObject? TryParseObject(string s)
{
    int i = s.IndexOf('{');
    int j = s.LastIndexOf('}');
    if (i < 0 || j <= i) return null;
    try { return JsonNode.Parse(s[i..(j + 1)]) as JsonObject; } catch { return null; }
}

static string NormalizeJson(string s)
{
    int i = s.IndexOf('[');
    int j = s.LastIndexOf(']');
    if (i < 0 || j <= i) return "";
    var o = JsonNode.Parse(s[i..(j + 1)]) as JsonArray;
    return o is null ? "" : o.ToJsonString();
}

static int WordCount(string s) =>
    s.Split(new[] { ' ', '\n', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries).Length;

sealed record Task(string Name, string Prompt, Func<string, bool> Judge);