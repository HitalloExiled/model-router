using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

// Qwen4 prefill/cache-reuse benchmark.
//
// A prime request writes P into slot 0's prompt cache; the variant request
// then differs from P in one place (head, middle or an appended tail). With
// --cache-reuse the server may shift the KV past the divergence and only
// process the changed chunk; without it the tail is re-prefilled.
//
// Env:
//   E2E_BASE        backend base URL (default http://127.0.0.1:18092)
//   E2E_MODEL       alias the launcher registered (default qwen4:UD-IQ4_XS:2x128k)
//   E2E_SHIFT       none|append|head|mid (default mid)
//   E2E_RUNS        independent runs, each with its own salt (default 3)
//   E2E_LINES       filler lines in P (default 7000, ~100K tokens)
//   E2E_MAX_TOKENS  generation cap for the measured request (default 256;
//                   the probe uses 8 for the prime to save time)
//   E2E_OUT         optional JSONL file (also printed to stdout)

string baseUrl = (Environment.GetEnvironmentVariable("E2E_BASE") ?? "http://127.0.0.1:18092").TrimEnd('/');
string model = Environment.GetEnvironmentVariable("E2E_MODEL") ?? "qwen4:UD-IQ4_XS:2x128k";
string shift = (Environment.GetEnvironmentVariable("E2E_SHIFT") ?? "mid").ToLowerInvariant();
int runs = int.Parse(Environment.GetEnvironmentVariable("E2E_RUNS") ?? "3");
int lines = int.Parse(Environment.GetEnvironmentVariable("E2E_LINES") ?? "7000");
int maxTokens = int.Parse(Environment.GetEnvironmentVariable("E2E_MAX_TOKENS") ?? "256");
bool ignoreEos = (Environment.GetEnvironmentVariable("E2E_IGNORE_EOS") ?? "0") == "1";
string? outFile = Environment.GetEnvironmentVariable("E2E_OUT");

if (shift is not ("none" or "append" or "head" or "mid"))
{
    Console.Error.WriteLine($"E2E_SHIFT must be none|append|head|mid (got {shift})");
    return 2;
}

using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
using var outWriter = outFile is null ? null : new StreamWriter(outFile, append: false) { AutoFlush = true };

for (int run = 1; run <= runs; run++)
{
    string salt = $"run-{run}-{Environment.ProcessId}";
    var baseLines = BuildLines(salt, lines);
    var prime = await SendAsync(http, baseUrl, model, baseLines,
        needle: true, maxTokens: shift == "none" ? maxTokens : 8, ignoreEos);
    Emit(outWriter, shift, run, "prime", prime);
    if (shift == "none") continue;

    var variant = shift switch
    {
        "append" => baseLines.Concat(new[]
        {
            $"line {lines + 1}: an extra turn arrives while the prefix stays stable",
            $"line {lines + 2}: the session keeps growing at the tail",
        }).ToList(),
        "head" => Mutate(baseLines, 1),
        _ => Mutate(baseLines, baseLines.Count / 2),
    };
    var measured = await SendAsync(http, baseUrl, model, variant, needle: true, maxTokens: maxTokens, ignoreEos);
    Emit(outWriter, shift, run, "variant", measured);
}

return 0;

static List<string> BuildLines(string salt, int count)
{
    var lines = new List<string>(capacity: count + 4) { $"session salt {salt}" };
    for (int i = 0; i < count; i++)
        lines.Add($"line {i}: the quick brown fox jumps over the lazy dog near the river bank");
    return lines;
}

static List<string> Mutate(List<string> lines, int index)
{
    // Same length, different content: normal prefix reuse stops at the
    // mutation and re-prefills the tail; KV shifting can reuse the tail.
    var copy = new List<string>(lines);
    copy[index] = copy[index].Replace("quick brown fox", "quick brown cat");
    return copy;
}

static async Task<Measurement> SendAsync(HttpClient http, string baseUrl, string model,
    List<string> lines, bool needle, int maxTokens, bool ignoreEos = false)
{
    var content = new StringBuilder();
    foreach (var line in lines) content.Append(line).Append('\n');
    content.Append('\n');
    if (needle)
        content.Append("The secret code is BLUE-FALCON-7391.\n");
    content.Append("Reply with only the code word, if present.");
    var body = new JsonObject
    {
        ["model"] = model,
        ["messages"] = new JsonArray(new JsonObject
        {
            ["role"] = "user",
            ["content"] = content.ToString(),
        }),
        ["max_tokens"] = maxTokens,
        ["ignore_eos"] = ignoreEos,
        ["temperature"] = 0,
        ["seed"] = 1234,
        ["stream"] = false,
        ["cache_prompt"] = true,
        ["id_slot"] = 0,
        ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
    };
    var sw = Stopwatch.StartNew();
    using var resp = await http.PostAsync($"{baseUrl}/v1/chat/completions",
        new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
    string raw = await resp.Content.ReadAsStringAsync();
    sw.Stop();
    JsonNode? n = null;
    try { n = JsonNode.Parse(raw); } catch { }
    string answer = n?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
    return new Measurement(
        Status: (int)resp.StatusCode,
        WallMs: sw.Elapsed.TotalMilliseconds,
        PromptMs: n?["timings"]?["prompt_ms"]?.GetValue<double>() ?? 0,
        PromptTps: n?["timings"]?["prompt_per_second"]?.GetValue<double>() ?? 0,
        PredictedTps: n?["timings"]?["predicted_per_second"]?.GetValue<double>() ?? 0,
        PromptTokens: n?["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0,
        CachedTokens: n?["usage"]?["prompt_tokens_details"]?["cached_tokens"]?.GetValue<int>() ?? 0,
        PredictedTokens: n?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0,
        Needle: answer.Contains("BLUE-FALCON-7391", StringComparison.Ordinal),
        Answer: answer.Length > 60 ? answer[..60] : answer,
        Error: (int)resp.StatusCode == 200 ? null : Truncate(raw, 120));
}

static void Emit(StreamWriter? writer, string shift, int run, string phase, Measurement m)
{
    int processed = Math.Max(0, m.PromptTokens - m.CachedTokens);
    var obj = new JsonObject
    {
        ["shift"] = shift,
        ["run"] = run,
        ["phase"] = phase,
        ["status"] = m.Status,
        ["wall_ms"] = Math.Round(m.WallMs, 1),
        ["prompt_ms"] = Math.Round(m.PromptMs, 1),
        ["prompt_tps"] = Math.Round(m.PromptTps, 1),
        ["predicted_tps"] = Math.Round(m.PredictedTps, 1),
        ["prompt_tokens"] = m.PromptTokens,
        ["cached_tokens"] = m.CachedTokens,
        ["processed_tokens"] = processed,
        ["predicted_tokens"] = m.PredictedTokens,
        ["needle_ok"] = m.Needle,
        ["answer"] = m.Answer,
        ["error"] = m.Error,
    };
    string line = obj.ToJsonString();
    Console.WriteLine(line);
    writer?.WriteLine(line);
}

static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

sealed record Measurement(
    int Status, double WallMs, double PromptMs, double PromptTps, double PredictedTps,
    int PromptTokens, int CachedTokens, int PredictedTokens, bool Needle, string Answer,
    string? Error);