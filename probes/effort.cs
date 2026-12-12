using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

// Effort probe: checks the router's tier policy, the tool-loop budget and the
// compaction override against a running router. reasoning_tokens is not
// reported by the backend, so reasoning_content length is the proxy.
//
//   E2E_BASE=http://127.0.0.1:18090 E2E_MODEL=bonsai-2.5:PTQ1_0-mtp:4x128k \
//   E2E_SAMPLES=3 dotnet run probes/effort.cs
string baseUrl = Environment.GetEnvironmentVariable("E2E_BASE") ?? "http://127.0.0.1:18090";
string model = Environment.GetEnvironmentVariable("E2E_MODEL") ?? "bonsai-2.5:PTQ1_0-mtp:4x128k";
int samples = int.TryParse(Environment.GetEnvironmentVariable("E2E_SAMPLES"), out var s) && s > 0 ? s : 3;
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
Console.WriteLine($"effort probe: model={model} base={baseUrl} samples={samples}");

var tools = new JsonArray(
    new JsonObject
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = "read_file",
            ["description"] = "Read a file from disk",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } },
                ["required"] = new JsonArray("path"),
            },
        },
    },
    new JsonObject
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = "grep",
            ["description"] = "Search file contents",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["pattern"] = new JsonObject { ["type"] = "string" } },
                ["required"] = new JsonArray("pattern"),
            },
        },
    });

const string review = """
    This method intermittently misbehaves under load. Find the root cause and give the minimal fix, then show the corrected method.

    ```csharp
    public sealed class Cache
    {
        private readonly Dictionary<string,string> _map = new();
        private readonly object _lock = new();

        public async Task<string> GetOrAddAsync(string key, Func<Task<string>> factory)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var v)) return v;
            }
            var value = await factory();
            lock (_lock) { _map[key] = value; }
            return value;
        }
    }
    ```
    """;

// The exact summary prompt OpenCode sends (one of the markers the router
// matches). Tools stay present in the real request, so this case keeps them.
const string compact = """
    Summarize what was done in this conversation. Write like a pull request description.
    - Describe the changes made, not the process
    - Do not mention running tests, builds, or other validation steps
    """;

const string toolPrompt =
    "Read the file /etc/hostname using the read_file tool and reply with only its contents.";

var cases = new (string Label, string Tier, string Prompt, int MaxTokens)[]
{
    ("none", "none", review, 8000),
    ("low", "low", review, 8000),
    ("medium", "medium", review, 8000),
    ("compact-low", "low", compact, 4000),
    ("compact-none", "none", compact, 4000),
    ("tool-none", "none", toolPrompt, 512),
    ("tool-low", "low", toolPrompt, 512),
};

foreach (var (label, tier, prompt, maxTokens) in cases)
{
    Console.WriteLine($"\n--- {label} (effort={tier}) ---");
    var walls = new List<double>();
    var completions = new List<int>();
    var reasons = new List<int>();
    int toolOk = 0, toolSeen = 0;
    for (int i = 1; i <= samples; i++)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
            ["tools"] = tools.DeepClone(),
            ["reasoning_effort"] = tier,
            ["max_tokens"] = maxTokens,
            ["stream"] = false,
        };
        var sw = Stopwatch.StartNew();
        var resp = await http.PostAsync($"{baseUrl}/v1/chat/completions",
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        string raw = await resp.Content.ReadAsStringAsync();
        sw.Stop();

        JsonNode? n = null;
        try { n = JsonNode.Parse(raw); } catch { }
        if (!resp.IsSuccessStatusCode)
        {
            Console.WriteLine($"#{i} status={(int)resp.StatusCode} {raw[..Math.Min(200, raw.Length)]}");
            continue;
        }
        int completion = n?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0;
        var msg = n?["choices"]?[0]?["message"];
        int reasoning = (msg?["reasoning_content"]?.GetValue<string>() ?? "").Length;
        string content = msg?["content"]?.GetValue<string>() ?? "";
        var calls = msg?["tool_calls"] as JsonArray;
        int callCount = calls?.Count ?? 0;
        bool valid = false;
        if (callCount == 1)
        {
            var fn = calls![0]?["function"];
            string name = fn?["name"]?.GetValue<string>() ?? "";
            string argJson = fn?["arguments"]?.GetValue<string>() ?? "";
            try { valid = name == "read_file" && JsonNode.Parse(argJson)?["path"] is not null; }
            catch { valid = false; }
        }
        if (callCount > 0) { toolSeen++; if (valid) toolOk++; }
        string finish = n?["choices"]?[0]?["finish_reason"]?.GetValue<string>() ?? "";
        walls.Add(sw.Elapsed.TotalSeconds);
        completions.Add(completion);
        reasons.Add(reasoning);
        Console.WriteLine($"#{i} {sw.Elapsed.TotalSeconds,6:F1}s compl={completion,5} reason={reasoning,6} " +
                          $"content={content.Length,5} calls={callCount} valid={(callCount > 0 ? valid : null)} finish={finish}");
    }
    if (walls.Count == 0) continue;
    static int Median(List<int> xs) => xs.OrderBy(x => x).ElementAt(xs.Count / 2);
    Console.WriteLine($"summary {label}: wall p50={walls.OrderBy(x => x).ElementAt(walls.Count / 2):F1}s " +
                      $"compl p50={Median(completions)} reason p50={Median(reasons)} " +
                      $"tool_ok={(toolSeen > 0 ? $"{toolOk}/{toolSeen}" : "n/a")}");
}