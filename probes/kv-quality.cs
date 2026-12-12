// KV-cache quality/speed A/B probe: run once with the reference cache type,
// then again with the candidate and compare with E2E_REF. Everything is
// deterministic (temp 0, fixed seed, fixed filler), so the only difference
// between the two runs is the KV type under test.
//
// Env:
//   E2E_BASE   backend root (default http://127.0.0.1:8080, the llama-server
//              itself: /completion is not proxied by the router)
//   E2E_TAG    label written into the JSON (default "run")
//   E2E_LINES  filler lines for the ~100K prompts (default 6600)
//   E2E_SEED   sampler seed (default 1234)
//   E2E_OUT    output JSON (default /tmp/opencode/kv-quality-<tag>.json)
//   E2E_REF    reference JSON; prints the comparison report
//   E2E_DRY=1  print the plan and exit (compiles without a backend)

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

string baseUrl = (Environment.GetEnvironmentVariable("E2E_BASE") ?? "http://127.0.0.1:8080").TrimEnd('/');
string model = Environment.GetEnvironmentVariable("E2E_MODEL") ?? "bonsai-2.5:PTQ1_0-mtp:2x200k";
string tag = Environment.GetEnvironmentVariable("E2E_TAG") ?? "run";
int lines = int.Parse(Environment.GetEnvironmentVariable("E2E_LINES") ?? "6600");
int seed = int.Parse(Environment.GetEnvironmentVariable("E2E_SEED") ?? "1234");
int maxShort = int.Parse(Environment.GetEnvironmentVariable("E2E_MAX_SHORT") ?? "96");
int maxLong = int.Parse(Environment.GetEnvironmentVariable("E2E_MAX_LONG") ?? "200");
string outPath = Environment.GetEnvironmentVariable("E2E_OUT") ?? $"/tmp/opencode/kv-quality-{tag}.json";
string? refPath = Environment.GetEnvironmentVariable("E2E_REF");
bool dry = Environment.GetEnvironmentVariable("E2E_DRY") == "1";

string filler = string.Join("\n", Enumerable.Range(0, lines)
    .Select(i => $"line {i}: the quick brown fox jumps over the lazy dog"));

string[] shortPrompts =
{
    "47*89+123 =",
    "Write a C# method that reverses a string. Code only:\n```csharp\n",
    "Return a JSON object with keys a,b,c and values 1,2,3. JSON only:\n",
    "The first five primes greater than 100, comma-separated:",
    "Tool get_weather(city). User: 'weather in Paris?'. Tool call JSON only:\n",
    "In one sentence: what is a KV cache?",
};

if (dry)
{
    Console.WriteLine($"dry: base={baseUrl} lines={lines} seed={seed} maxShort={maxShort} maxLong={maxLong}");
    Console.WriteLine($"  out={outPath} ref={refPath ?? "(none)"}");
    Console.WriteLine($"  long greedy: {lines} filler lines + a 200-token list request (cold prefill)");
    Console.WriteLine("  needle: 3 codes at 10/50/90% of the filler, 2 nonces");
    Console.WriteLine("  logprob: 160 filler lines + a number list, n_probs=5, 32 tokens");
    for (int i = 0; i < shortPrompts.Length; i++)
    {
        string one = shortPrompts[i].Replace("\n", "\\n");
        Console.WriteLine($"  short[{i}] {one[..Math.Min(60, one.Length)]}");
    }
    return 0;
}

using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };

JsonObject PostRaw(string path, JsonObject body)
{
    using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}{path}")
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };
    using var resp = http.SendAsync(req).GetAwaiter().GetResult();
    string raw = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    if (!resp.IsSuccessStatusCode)
        throw new Exception($"{path} {(int)resp.StatusCode}: {raw[..Math.Min(300, raw.Length)]}");
    return JsonNode.Parse(raw)!.AsObject();
}

// Chat is the real workload and gives clean text with thinking disabled.
JsonObject Chat(string prompt, int maxTokens) => PostRaw("/v1/chat/completions", new JsonObject
{
    ["model"] = model,
    ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
    ["max_tokens"] = maxTokens,
    ["temperature"] = 0,
    ["seed"] = seed,
    ["top_k"] = 1,
    ["stream"] = false,
    ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
});

// Native /completion is only used for logprobs: the router does not proxy it,
// and n_probs gives the top-5 distribution per generated token.
JsonObject Completion(string prompt, int nPredict, int nProbs) => PostRaw("/completion", new JsonObject
{
    ["prompt"] = prompt,
    ["n_predict"] = nPredict,
    ["temperature"] = 0,
    ["seed"] = seed,
    ["top_k"] = 1,
    ["n_probs"] = nProbs,
});

JsonObject Timings(JsonObject r)
{
    var t = r["timings"]?.AsObject();
    return new JsonObject
    {
        ["prompt_n"] = t?["prompt_n"]?.GetValue<int>() ?? 0,
        ["prompt_ms"] = t?["prompt_ms"]?.GetValue<double>() ?? 0,
        ["prompt_ps"] = t?["prompt_per_second"]?.GetValue<double>() ?? 0,
        ["predicted_n"] = t?["predicted_n"]?.GetValue<int>() ?? 0,
        ["predicted_ps"] = t?["predicted_per_second"]?.GetValue<double>() ?? 0,
    };
}

string Text(JsonObject r)
{
    var choices = r["choices"]?.AsArray();
    var msg = choices is { Count: > 0 } ? choices[0]?["message"] : null;
    return msg?["content"]?.GetValue<string>() ?? "";
}

string Code(int nonce, int idx) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"needle-{seed}-{nonce}-{idx}")))[..32].ToLowerInvariant();

int FirstDiff(string a, string b)
{
    int n = Math.Min(a.Length, b.Length);
    for (int i = 0; i < n; i++) if (a[i] != b[i]) return i;
    return a.Length == b.Length ? -1 : n;
}

Console.WriteLine($"kv-quality [{tag}] base={baseUrl} lines={lines} seed={seed}");

// 1. Long greedy first: it is the cold-prefill measurement for the run.
var longResp = Chat(filler + "\n\nWrite a numbered list of 40 short sentences about a fox.", maxLong);
string longText = Text(longResp);
var longTimings = Timings(longResp);
Console.WriteLine($"  greedy_long: prompt={longTimings["prompt_n"]} prefill={longTimings["prompt_ps"]:F1} tok/s " +
                  $"({longTimings["prompt_ms"]:F0} ms) decode={longTimings["predicted_ps"]:F1} tok/s");

// 2. Needle recall at three depths. One long prompt with all three codes keeps
//    the cost at two requests while still testing 10/50/90%.
var needleResults = new JsonArray();
for (int nonce = 1; nonce <= 2; nonce++)
{
    string[] codes = { Code(nonce, 0), Code(nonce, 1), Code(nonce, 2) };
    var ls = filler.Split('\n').ToList();
    int[] at = { (int)(lines * 0.1), (int)(lines * 0.5), (int)(lines * 0.9) };
    for (int i = 0; i < 3; i++) ls.Insert(at[i] + i, $"The secret code number {i + 1} is {codes[i]}.");
    string prompt = string.Join("\n", ls) +
                    "\n\nList the three secret codes in order, comma-separated. Answer with the codes only.";
    var nr = Chat(prompt, 160);
    string answer = Text(nr);
    bool ok = codes.All(c => answer.Contains(c, StringComparison.OrdinalIgnoreCase));
    needleResults.Add((JsonNode)new JsonObject
    {
        ["nonce"] = nonce,
        ["codes"] = new JsonArray(codes.Select(c => (JsonNode)c!).ToArray()),
        ["answer"] = answer,
        ["ok"] = ok,
        ["timings"] = Timings(nr),
    });
    Console.WriteLine($"  needle nonce={nonce} ok={ok} answer={answer.Replace("\n", " ")[..Math.Min(90, answer.Length)]}");
}

// 3. Logprob divergence on a fixed continuation (top-5 per position).
var probResp = Completion(filler.Split('\n').Take(160).Aggregate((a, b) => a + "\n" + b) +
                    "\n\nList the numbers from 1 to 50, comma-separated: 1, 2,", 32, 5);
var logprobs = new JsonArray();
if (probResp["completion_probabilities"] is JsonArray probs)
{
    foreach (var p in probs)
    {
        var o = p!.AsObject();
        var top = new JsonArray();
        if (o["top_logprobs"] is JsonArray tl)
            foreach (var x in tl)
            {
                var xo = x!.AsObject();
                top.Add((JsonNode)new JsonObject
                {
                    ["token"] = xo["token"]?.GetValue<string>() ?? "",
                    ["logprob"] = xo["logprob"]?.GetValue<double>() ?? 0,
                });
            }
        logprobs.Add((JsonNode)new JsonObject
        {
            ["token"] = o["token"]?.GetValue<string>() ?? "",
            ["logprob"] = o["logprob"]?.GetValue<double>() ?? 0,
            ["top"] = top,
        });
    }
}
Console.WriteLine($"  logprob: {logprobs.Count} tokens, n_probs=5");

// 4. Six short greedy prompts: cheap correctness/divergence checks.
var shortResults = new JsonArray();
for (int i = 0; i < shortPrompts.Length; i++)
{
    var r = Chat(shortPrompts[i], maxShort);
    shortResults.Add((JsonNode)new JsonObject
    {
        ["id"] = i,
        ["prompt"] = shortPrompts[i],
        ["text"] = Text(r),
        ["timings"] = Timings(r),
    });
}

var result = new JsonObject
{
    ["tag"] = tag,
    ["model"] = model,
    ["base"] = baseUrl,
    ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
    ["lines"] = lines,
    ["seed"] = seed,
    ["greedy_long"] = new JsonObject { ["text"] = longText, ["timings"] = longTimings },
    ["needle"] = needleResults,
    ["logprob"] = logprobs,
    ["greedy_short"] = shortResults,
};
Directory.CreateDirectory(Path.GetDirectoryName(outPath) ?? ".");
File.WriteAllText(outPath, result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"written {outPath}");

if (refPath is null || !File.Exists(refPath))
    return 0;

// ---- comparison against the reference run ----
var refRoot = JsonNode.Parse(File.ReadAllText(refPath))!.AsObject();
Console.WriteLine();
Console.WriteLine($"compare vs {refPath} (ref tag={refRoot["tag"]})");

var refLongT = refRoot["greedy_long"]!["timings"]!.AsObject();
double rPre = refLongT["prompt_ps"]?.GetValue<double>() ?? 0;
double rDec = refLongT["predicted_ps"]?.GetValue<double>() ?? 0;
double cPre = longTimings["prompt_ps"]!.GetValue<double>();
double cDec = longTimings["predicted_ps"]!.GetValue<double>();
Console.WriteLine($"  prefill: ref {rPre:F1} -> {cPre:F1} tok/s ({Pct(cPre, rPre):+0.0;-0.0}%)");
Console.WriteLine($"  decode : ref {rDec:F1} -> {cDec:F1} tok/s ({Pct(cDec, rDec):+0.0;-0.0}%)");

string refLong = refRoot["greedy_long"]!["text"]!.GetValue<string>();
int dLong = FirstDiff(refLong, longText);
Console.WriteLine($"  greedy_long: {(dLong < 0 ? "same" : $"DIFF at char {dLong}")}");

var refNeedle = refRoot["needle"]!.AsArray();
int refOk = refNeedle.Count(n => n!["ok"]!.GetValue<bool>());
int curOk = needleResults.Count(n => n!["ok"]!.GetValue<bool>());
Console.WriteLine($"  needle: ref {refOk}/{refNeedle.Count} ok, now {curOk}/{needleResults.Count} ok");

int same = 0, total = 0;
var refShort = refRoot["greedy_short"]!.AsArray();
for (int i = 0; i < Math.Min(refShort.Count, shortResults.Count); i++)
{
    total++;
    string a = refShort[i]!["text"]!.GetValue<string>();
    string b = shortResults[i]!["text"]!.GetValue<string>();
    bool eq = a == b;
    if (eq) same++;
    Console.WriteLine($"  short[{i}]: {(eq ? "same" : $"DIFF at char {FirstDiff(a, b)}")}");
}
Console.WriteLine($"  greedy_short: {same}/{total} identical");

var refLp = refRoot["logprob"]!.AsArray();
int lpTotal = 0, top1 = 0;
double sumAbs = 0;
for (int i = 0; i < Math.Min(refLp.Count, logprobs.Count); i++)
{
    string a = refLp[i]!["token"]!.GetValue<string>();
    string b = logprobs[i]!["token"]!.GetValue<string>();
    lpTotal++;
    if (a == b) top1++;
    double la = refLp[i]!["logprob"]!.GetValue<double>();
    double lb = logprobs[i]!["logprob"]!.GetValue<double>();
    sumAbs += Math.Abs(la - lb);
}
if (lpTotal > 0)
    Console.WriteLine($"  logprob: top-1 {top1}/{lpTotal} ({(100.0 * top1 / lpTotal):F1}%), " +
                      $"mean |dlogprob| {sumAbs / lpTotal:F4}");

return 0;

static double Pct(double now, double reference) =>
    reference == 0 ? 0 : (now - reference) / reference * 100.0;