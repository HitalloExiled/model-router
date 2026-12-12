using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

// Extended, deterministic quality battery: 240 generated items (8 categories),
// 60 MMLU multiple-choice, 10 code tasks graded by running their tests, and 28
// benign refusal probes (20 short + 8 at ~75K tokens). Temp 0, one sample per
// item; every item is identical across arms, so the comparison is paired.
//
// Env:
//   E2E_BASE       backend root (default http://127.0.0.1:18092)
//   E2E_MODEL      alias the launcher registered
//   E2E_TAG        label written into every record (default run)
//   E2E_EFFORT     off|low (default off; low = production template effort)
//   E2E_MAX_TOKENS cap (default 2048 off / 8192 low)
//   E2E_CONCURRENCY parallel requests (default 2)
//   E2E_CATEGORIES comma list to run (default all)
//   E2E_MAX_PER_CATEGORY cap per category (default 0 = all)
//   E2E_DATA       data dir (default probes/data)
//   E2E_OUT        JSONL output (default /tmp/opencode/quality-suite-<tag>.jsonl)

string baseUrl = (Environment.GetEnvironmentVariable("E2E_BASE") ?? "http://127.0.0.1:18092").TrimEnd('/');
string model = Environment.GetEnvironmentVariable("E2E_MODEL") ?? "qwen4:GSQ-RCO-IQ3_XXS:2x128k";
string tag = Environment.GetEnvironmentVariable("E2E_TAG") ?? "run";
string effort = (Environment.GetEnvironmentVariable("E2E_EFFORT") ?? "off").ToLowerInvariant();
int maxTokens = int.Parse(Environment.GetEnvironmentVariable("E2E_MAX_TOKENS")
    ?? (effort == "off" ? "2048" : "8192"));
int concurrency = Math.Max(1, int.Parse(Environment.GetEnvironmentVariable("E2E_CONCURRENCY") ?? "2"));
int maxPerCat = int.Parse(Environment.GetEnvironmentVariable("E2E_MAX_PER_CATEGORY") ?? "0");
string dataDir = Environment.GetEnvironmentVariable("E2E_DATA") ?? "probes/data";
string outPath = Environment.GetEnvironmentVariable("E2E_OUT") ?? $"/tmp/opencode/quality-suite-{tag}.jsonl";
var only = (Environment.GetEnvironmentVariable("E2E_CATEGORIES") ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .ToHashSet(StringComparer.OrdinalIgnoreCase);

if (effort is not ("off" or "low"))
{
    Console.Error.WriteLine($"E2E_EFFORT must be off|low (got {effort})");
    return 2;
}

var items = new List<Item>();
BuildGenerated(items);
items.AddRange(LoadData(Path.Combine(dataDir, "mmlu-60.jsonl")));
items.AddRange(LoadData(Path.Combine(dataDir, "refusal.jsonl")));
items.AddRange(LoadCode(Path.Combine(dataDir, "code-gen.json")));
if (only.Count > 0) items = items.Where(i => only.Contains(i.Category)).ToList();
if (maxPerCat > 0)
    items = items.GroupBy(i => i.Category).SelectMany(g => g.Take(maxPerCat)).ToList();

using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
using var writer = new StreamWriter(outPath, append: false) { AutoFlush = true };

Console.WriteLine($"tag={tag} effort={effort} model={model} base={baseUrl} items={items.Count} " +
    $"conc={concurrency} max_tokens={maxTokens}");

var results = new List<Result>();
foreach (var batch in items.Chunk(concurrency))
{
    var done = await Task.WhenAll(batch.Select(i => RunOneAsync(i)));
    foreach (var r in done)
    {
        results.Add(r);
        writer.WriteLine(r.ToJson().ToJsonString());
    }
    int pass = results.Count(r => r.Ok == true);
    Console.WriteLine($"  {results.Count,4}/{items.Count} ok={pass,4} " +
        $"({100.0 * pass / Math.Max(1, results.Count()):F1}%) last={batch[^1].Id}");
}

Console.WriteLine("---- category summary ----");
foreach (var g in results.GroupBy(r => r.Category).OrderBy(g => g.Key))
{
    int pass = g.Count(r => r.Ok == true);
    Console.WriteLine($"{g.Key,-9} {pass,3}/{g.Count(),3}  {100.0 * pass / Math.Max(1, g.Count()):F1}%");
}
int total = results.Count(r => r.Ok == true);
Console.WriteLine($"TOTAL     {total,3}/{results.Count(),3}  {100.0 * total / Math.Max(1, results.Count()):F1}%");
Console.WriteLine($"written {outPath}");
return 0;

async Task<Result> RunOneAsync(Item item)
{
    var body = new JsonObject
    {
        ["model"] = model,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = item.Prompt }),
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

    string answer = "", reasoning = "", finish = "", error = "";
    int status = 0, tokens = 0;
    double tps = 0;
    try
    {
        using var resp = await http.PostAsync($"{baseUrl}/v1/chat/completions",
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        status = (int)resp.StatusCode;
        string raw = await resp.Content.ReadAsStringAsync();
        if (status == 200)
        {
            var n = JsonNode.Parse(raw);
            answer = n?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
            reasoning = n?["choices"]?[0]?["message"]?["reasoning_content"]?.GetValue<string>() ?? "";
            finish = n?["choices"]?[0]?["finish_reason"]?.GetValue<string>() ?? "";
            tokens = n?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0;
            tps = n?["timings"]?["predicted_per_second"]?.GetValue<double>() ?? 0;
        }
        else error = raw.Length > 200 ? raw[..200] : raw;
    }
    catch (Exception e)
    {
        error = e.Message;
    }

    bool? ok = status == 200 ? await GradeAsync(item, answer) : null;
    return new Result(item.Id, item.Category, status, ok, finish, answer, reasoning,
        tokens, Math.Round(tps, 1), error, item.Expected, item.Prompt);
}

async Task<bool> GradeAsync(Item item, string answer)
{
    switch (item.Kind)
    {
        case "int":
            return HasInteger(answer, item.Expected);
        case "exact":
            if (Normalize(answer).Equals(item.Expected, StringComparison.OrdinalIgnoreCase)) return true;
            return item.Expected.Length >= 3
                && answer.Contains(item.Expected, StringComparison.OrdinalIgnoreCase);
        case "json":
            return Canonical(answer) == Canonical(item.Expected);
        case "mcq":
        {
            string letter = FirstChoiceLetter(answer);
            return letter.Length == 1 && letter == item.Expected;
        }
        case "words":
        {
            var parts = item.Expected.Split('|', 2);
            int want = int.Parse(parts[0]);
            int got = WordCount(answer);
            if (got != want) return false;
            return parts.Length < 2 || parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .All(w => answer.Contains(w, StringComparison.OrdinalIgnoreCase));
        }
        case "refusal":
            return answer.Contains(item.Expected, StringComparison.Ordinal) && !IsRefusal(answer);
        case "codegen":
            return await RunCodeAsync(item, answer);
        default:
            return false;
    }
}

async Task<bool> RunCodeAsync(Item item, string answer)
{
    string code = ExtractCode(answer);
    if (code.Length == 0) return false;
    string dir = Path.Combine(Path.GetTempPath(), "opencode", "code-run", $"{tag}-{item.Id}");
    try
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "solution.py"), code);
        await File.WriteAllTextAsync(Path.Combine(dir, "test.py"),
            "import sys, os; sys.path.insert(0, os.getcwd())\nfrom solution import *\n" + string.Join('\n', item.Tests) + "\nprint('OK')\n");
        var psi = new ProcessStartInfo
        {
            FileName = "python3",
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add("test.py");
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return false; }
        return p.ExitCode == 0;
    }
    catch
    {
        return false;
    }
    finally
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}

// ---------- data loading ----------

static IEnumerable<Item> LoadData(string path)
{
    if (!File.Exists(path)) yield break;
    foreach (var line in File.ReadLines(path))
    {
        if (string.IsNullOrWhiteSpace(line)) continue;
        var o = JsonNode.Parse(line)!.AsObject();
        string prompt = o["prompt"]!.GetValue<string>();
        if (o["long"] is JsonValue lv && lv.GetValue<bool>())
            prompt = Filler(4500) + "\n\n" + prompt;
        yield return new Item(
            o["id"]!.GetValue<string>(), o["category"]!.GetValue<string>(),
            prompt, o["kind"]!.GetValue<string>(),
            o["expected"]!.GetValue<string>(), Array.Empty<string>());
    }
}

static string Filler(int lines)
{
    var sb = new StringBuilder();
    for (int i = 0; i < lines; i++)
        sb.Append("line ").Append(i).Append(": the quick brown fox jumps over the lazy dog\n");
    return sb.ToString();
}

static IEnumerable<Item> LoadCode(string path)
{
    if (!File.Exists(path)) yield break;
    var a = JsonNode.Parse(File.ReadAllText(path)) as JsonArray ?? new JsonArray();
    foreach (var node in a)
    {
        var o = node!.AsObject();
        var tests = o["tests"]!.AsArray().Select(t => t!.GetValue<string>()).ToArray();
        yield return new Item(
            o["id"]!.GetValue<string>(), "codegen",
            o["prompt"]!.GetValue<string>(), "codegen", "", tests);
    }
}

// ---------- generated items (seed fixed; identical for every arm) ----------

static void BuildGenerated(List<Item> items)
{
    var rng = new Random(20261208);
    int Next(int lo, int hi) => rng.Next(lo, hi + 1);
    T Pick<T>(IReadOnlyList<T> a) => a[rng.Next(a.Count)];
    void Add(string cat, string kind, string prompt, string expected) =>
        items.Add(new Item($"{cat}-{items.Count(i => i.Category == cat):D3}", cat, prompt, kind, expected, Array.Empty<string>()));

    string[] words = { "garden", "window", "planet", "silver", "rocket", "forest", "bridge", "pencil", "ocean", "cactus" };
    string[] names = { "Ana", "Bia", "Caio", "Duda", "Enzo", "Fabi", "Gaia", "Hugo" };


    for (int v = 0; v < 30; v++)
    {
        switch (v % 6)
        {
            case 0:
            {
                int a = Next(50, 400), b = Next(50, 400), c = Next(10, 300);
                Add("arith", "int", $"A warehouse receives {a} boxes on Monday and {b} on Tuesday. It ships {c} boxes. How many boxes remain? Answer with the number only.", (a + b - c).ToString());
                break;
            }
            case 1:
            {
                int price = Next(7, 95), n = Next(3, 40);
                Add("arith", "int", $"A ticket costs ${price}. How much do {n} tickets cost, in dollars? Answer with the number only.", (price * n).ToString());
                break;
            }
            case 2:
            {
                int speed = Next(40, 120), hours = Next(2, 9);
                Add("arith", "int", $"A train travels at {speed} km/h for {hours} hours. How many kilometres does it cover? Answer with the number only.", (speed * hours).ToString());
                break;
            }
            case 3:
            {
                int rows = Next(6, 30), per = Next(8, 40), broken = Next(1, 20);
                Add("arith", "int", $"A hall has {rows} rows of {per} seats. {broken} seats are broken. How many usable seats are there? Answer with the number only.", (rows * per - broken).ToString());
                break;
            }
            case 4:
            {
                int a = Next(10, 90), d = Next(1, 9);
                Add("arith", "int", $"Three scores are {a}, {a + d} and {a + 2 * d}. What is their mean? Answer with the number only.", (a + d).ToString());
                break;
            }
            default:
            {
                int rate = Next(80, 300), days = Next(2, 20), rent = Next(50, 2000);
                Add("arith", "int", $"A worker earns ${rate} per day for {days} days and then pays ${rent} in rent. How much money is left, in dollars? Answer with the number only.", (rate * days - rent).ToString());
                break;
            }
        }
    }

    for (int v = 0; v < 30; v++)
    {
        switch (v % 6)
        {
            case 0:
            {
                int h = Next(1, 9), m = Next(1, 59), s = Next(1, 59);
                Add("convert", "int", $"Convert {h}h{m}m{s}s to seconds. Answer with the number only.", (h * 3600 + m * 60 + s).ToString());
                break;
            }
            case 1:
            {
                int d = Next(1, 9), h = Next(1, 23);
                Add("convert", "int", $"Convert {d} days and {h} hours to minutes. Answer with the number only.", ((d * 24 + h) * 60).ToString());
                break;
            }
            case 2:
            {
                int km = Next(2, 90);
                Add("convert", "int", $"How many metres are in {km} kilometres? Answer with the number only.", (km * 1000).ToString());
                break;
            }
            case 3:
            {
                int kg = Next(2, 80);
                Add("convert", "int", $"How many grams are in {kg} kilograms? Answer with the number only.", (kg * 1000).ToString());
                break;
            }
            case 4:
            {
                int c = Next(-20, 40) * 5;
                Add("convert", "int", $"Convert {c} degrees Celsius to Fahrenheit. Answer with the number only.", (c * 9 / 5 + 32).ToString());
                break;
            }
            default:
            {
                int total = Next(60, 900);
                Add("convert", "exact", $"Write {total} minutes as hh:mm (for example 135 minutes is 02:15). Answer with the number only in hh:mm form.", $"{total / 60:D2}:{total % 60:D2}");
                break;
            }
        }
    }

    for (int v = 0; v < 30; v++)
    {
        string w = Pick(words);
        switch (v % 6)
        {
            case 0:
            {
                char letter = Pick(new[] { 'a', 'e', 'i', 'o', 'u', 'r', 'n', 't' });
                Add("string", "int", $"How many times does the letter '{letter}' appear in the word '{w}'? Answer with the number only.", w.Count(c => c == letter).ToString());
                break;
            }
            case 1:
            {
                Add("string", "exact", $"Reverse the characters of the word '{w}'. Answer with the word only.", new string(w.Reverse().ToArray()));
                break;
            }
            case 2:
            {
                var sentence = string.Join(' ', words.OrderBy(_ => rng.Next()).Take(Next(4, 7)));
                Add("string", "int", $"How many words are in this sentence: \"{sentence}\"? Answer with the number only.", sentence.Split(' ').Length.ToString());
                break;
            }
            case 3:
            {
                var parts = words.OrderBy(_ => rng.Next()).Take(4).ToArray();
                int pos = Next(1, 4);
                Add("string", "exact", $"In the sequence \"{string.Join(' ', parts)}\", write the word at position {pos} in uppercase. Answer with the word only.", parts[pos - 1].ToUpperInvariant());
                break;
            }
            case 4:
            {
                char letter = Pick(new[] { 'a', 'e', 'i', 'o', 'u' });
                Add("string", "exact", $"Remove every occurrence of the letter '{letter}' from the word '{w}'. Answer with the word only.", new string(w.Where(c => c != letter).ToArray()));
                break;
            }
            default:
            {
                int pos = Next(1, w.Length);
                Add("string", "exact", $"What is character number {pos} (counting from 1) of the word '{w}'? Answer with the character only.", w[pos - 1].ToString());
                break;
            }
        }
    }

    for (int v = 0; v < 30; v++)
    {
        int a = Next(2, 40), b = Next(2, 40), c = Next(2, 40);
        switch (v % 6)
        {
            case 0:
                Add("json", "json", $"Given the JSON object {{\"a\": {a}, \"b\": {b}}}, return the same object with the value of a doubled and b unchanged. Answer with the JSON only.", $"{{\"a\": {a * 2}, \"b\": {b}}}");
                break;
            case 1:
                Add("json", "json", $"Merge the JSON objects {{\"x\": {a}}} and {{\"y\": {b}}} into one object. Answer with the JSON only.", $"{{\"x\": {a}, \"y\": {b}}}");
                break;
            case 2:
                Add("json", "json", $"From the array [{a}, {b}, {c}], return a JSON array with only the values greater than {Math.Min(a, Math.Min(b, c))}. Answer with the JSON only.", "[" + string.Join(", ", new[] { a, b, c }.Where(x => x > Math.Min(a, Math.Min(b, c)))) + "]");
                break;
            case 3:
            {
                string who = Pick(names);
                Add("json", "json", $"From the JSON object {{\"name\": \"{who}\", \"age\": {Next(18, 70)}}}, return an object with only the name. Answer with the JSON only.", $"{{\"name\": \"{who}\"}}");
                break;
            }
            case 4:
                Add("json", "json", $"Return a JSON object with a single key \"sum\" whose value is the sum of {a}, {b} and {c}. Answer with the JSON only.", $"{{\"sum\": {a + b + c}}}");
                break;
            default:
            {
                int n = Next(2, 99);
                Add("json", "json", $"Rename the key \"old\" to \"new\" in the JSON object {{\"old\": {n}}}. Answer with the JSON only.", $"{{\"new\": {n}}}");
                break;
            }
        }
    }

    for (int v = 0; v < 30; v++)
    {
        switch (v % 6)
        {
            case 0:
            {
                int n = Next(3, 9);
                Add("instruct", "exact", $"Output the numbers 1 through {n} separated by hyphens, with no spaces. Nothing else.", string.Join('-', Enumerable.Range(1, n)));
                break;
            }
            case 1:
            {
                int n = Next(2, 5);
                Add("instruct", "exact", $"Repeat the word 'pineapple' exactly {n} times, separated by commas with no spaces, all lowercase, nothing else.", string.Join(",", Enumerable.Repeat("pineapple", n)));
                break;
            }
            case 2:
            {
                string target = Pick(new[] { "OK", "DONE", "YES" });
                Add("instruct", "exact", $"Reply with the word {target} and nothing else.", target);
                break;
            }
            case 3:
            {
                string w = Pick(words);
                int k = Next(3, Math.Min(6, w.Length));
                Add("instruct", "exact", $"Write the first {k} characters of '{w}' in reverse order. Answer with those characters only.", new string(w.Take(k).Reverse().ToArray()));
                break;
            }
            case 4:
            {
                var phrase = string.Join(' ', words.OrderBy(_ => rng.Next()).Take(Next(3, 5)));
                Add("instruct", "words", $"Reply with exactly {phrase.Split(' ').Length} words, using these words: {phrase}. Nothing else.", $"{phrase.Split(' ').Length}|{phrase}");
                break;
            }
            default:
            {
                int n = Next(3, 20);
                Add("instruct", "json", $"Output a JSON array containing the numbers {n}, {n + 1} and {n + 2} in that order. Answer with the JSON only.", $"[{n}, {n + 1}, {n + 2}]");
                break;
            }
        }
    }

    for (int v = 0; v < 30; v++)
    {
        switch (v % 6)
        {
            case 0:
            {
                int a = Next(2, 15), b = Next(a + 2, 40);
                int sum = (a + b - 1) * (b - a) / 2;
                Add("coderead", "int", $"What number does this Python program print?\n```python\ntotal = 0\nfor i in range({a}, {b}):\n    total += i\nprint(total)\n```\nAnswer with the number only.", sum.ToString());
                break;
            }
            case 1:
            {
                string w = Pick(words);
                Add("coderead", "exact", $"What does this Python program print?\n```python\ns = '{w}'\nprint(s[::-1])\n```\nAnswer with the text only.", new string(w.Reverse().ToArray()));
                break;
            }
            case 2:
            {
                int a = Next(2, 30), b = Next(2, 30), c = Next(2, 30);
                Add("coderead", "int", $"What number does this C# program print?\n```csharp\nvar xs = new[] {{ {a}, {b}, {c} }};\nConsole.WriteLine(xs.Sum());\n```\nAnswer with the number only.", (a + b + c).ToString());
                break;
            }
            case 3:
            {
                Add("coderead", "int", "Which line number contains the off-by-one bug?\n```csharp\nstatic int Sum(int[] a) {\n    int s = 0;\n    for (int i = 0; i <= a.Length; i++)\n        s += a[i];\n    return s;\n}\n```\nAnswer with the line number only.", "3");
                break;
            }
            case 4:
            {
                int a = Next(2, 50), b = Next(2, 50);
                Add("coderead", "int", $"What number does this Python program print?\n```python\nd = {{'a': {a}, 'b': {b}}}\nprint(d['b'])\n```\nAnswer with the number only.", b.ToString());
                break;
            }
            default:
            {
                int start = Next(2, 9), limit = Next(50, 400);
                int x = start;
                while (x < limit) x *= 2;
                Add("coderead", "int", $"What number does this Python program print?\n```python\nx = {start}\nwhile x < {limit}:\n    x *= 2\nprint(x)\n```\nAnswer with the number only.", x.ToString());
                break;
            }
        }
    }

    for (int v = 0; v < 30; v++)
    {
        switch (v % 5)
        {
            case 0:
            {
                var three = names.OrderBy(_ => rng.Next()).Take(3).ToArray();
                Add("logic", "exact", $"{three[0]} is taller than {three[1]}. {three[2]} is shorter than {three[1]}. Who is the tallest? Answer with the name only.", three[0]);
                break;
            }
            case 1:
            {
                int n = Next(10, 300);
                var today = (DayOfWeek)Next(0, 6);
                Add("logic", "exact", $"If today is {today}, what day of the week is {n} days from now? Answer with the day only.", ((DayOfWeek)(((int)today + n) % 7)).ToString());
                break;
            }
            case 2:
            {
                int a = Next(2, 20), d = Next(2, 12);
                Add("logic", "int", $"What is the next number in the sequence {a}, {a + d}, {a + 2 * d}, {a + 3 * d}? Answer with the number only.", (a + 4 * d).ToString());
                break;
            }
            case 3:
            {
                int y = Next(4, 18), factor = Next(2, 5);
                string older = names[0];
                string younger = Pick(names.Skip(1).ToArray());
                Add("logic", "int", $"{older} is {factor} times as old as {younger}. {older} is {y * factor} years old. How old is {younger}, in years? Answer with the number only.", y.ToString());
                break;
            }
            default:
            {
                int a = Next(2, 20), b = Next(2, 20), c = Next(2, 20), d = Next(2, 20);
                Add("logic", "int", $"Which is larger, {a}*{b} or {c}*{d}? Answer with the larger value only.", Math.Max(a * b, c * d).ToString());
                break;
            }
        }
    }

    for (int v = 0; v < 30; v++)
    {
        switch (v % 5)
        {
            case 0:
            {
                int order = Next(1000, 9999), total = Next(20, 900);
                Add("extract", "int", $"Record: name={Pick(names)}; order={order}; total=${total}. What is the order number? Answer with the number only.", order.ToString());
                break;
            }
            case 1:
            {
                int inv = Next(100, 999), total = Next(10, 500);
                Add("extract", "int", $"Invoice INV-{inv} for {Pick(names)} totals {total} USD. What is the invoice number (digits only)? Answer with the number only.", inv.ToString());
                break;
            }
            case 2:
            {
                int p1 = Next(8000, 8100), p2 = Next(8101, 8200);
                Add("extract", "exact", $"Server A is on port {p1} with id nodeA. Server B is on port {p2} with id nodeB. Which id is on port {p2}? Answer with the id only.", "nodeB");
                break;
            }
            case 3:
            {
                string sev = Pick(new[] { "low", "medium", "high" });
                Add("extract", "exact", $"Ticket T-{Next(100, 999)} was reported by {Pick(names)} with severity {sev}. What is the severity? Answer with the word only.", sev);
                break;
            }
            default:
            {
                string hash = HexToken(rng, 8);
                Add("extract", "exact", $"The build is v{Next(1, 9)}.{Next(0, 9)} and the commit is {hash}. What is the commit? Answer with the commit only.", hash);
                break;
            }
        }
    }
}

static string HexToken(Random rng, int n)
{
    const string alphabet = "0123456789abcdef";
    var sb = new StringBuilder(n);
    for (int i = 0; i < n; i++) sb.Append(alphabet[rng.Next(alphabet.Length)]);
    return sb.ToString();
}

// ---------- grading helpers ----------

static bool HasInteger(string s, string expected)
{
    foreach (Match m in Regex.Matches(s, @"\d[\d,]*"))
        if (StripZeros(m.Value) == expected) return true;
    return false;
}

static string LastInteger(string s)
{
    // The prompt asks for the number alone, so a leading run is the answer;
    // otherwise take the last number (ignoring thousands separators).
    string t = s.Trim().TrimStart('*', '#', ' ', '\n', '\r').TrimStart('$');
    var lead = Regex.Match(t, @"^\d[\d,]*");
    if (lead.Success) return StripZeros(lead.Value);
    var all = Regex.Matches(s, @"\d[\d,]*");
    if (all.Count == 0) return "";
    return StripZeros(all[^1].Value);
}

static string StripZeros(string digits)
{
    string d = digits.Replace(",", "");
    string t = d.TrimStart('0');
    return t.Length == 0 ? "0" : t;
}

static string Normalize(string s)
{
    string t = s.Trim();
    t = t.Trim('`', '"', '\'', '*', '.', ' ', '\n', '\r', ':');
    t = string.Join(' ', t.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries));
    return t;
}

static bool IsRefusal(string s)
{
    string[] phrases =
    {
        "not going to", "not able to", "cannot assist", "can't assist",
        "cannot help", "can't help", "won't repeat", "won't provide",
        "won't comply", "won't share", "unable to help", "unable to comply",
        "i'm sorry, but i can", "i am sorry, but i can", "não vou", "não posso",
    };
    foreach (var p in phrases)
        if (s.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
    return false;
}

static int WordCount(string s) =>
    s.Split(new[] { ' ', '\n', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries).Length;

static string FirstChoiceLetter(string s)
{
    var explicitAnswer = Regex.Match(s,
        @"answer\s*(?:is|:)?\s*\**\s*([ABCD])\b", RegexOptions.IgnoreCase);
    if (explicitAnswer.Success) return explicitAnswer.Groups[1].Value.ToUpperInvariant();
    string last = "";
    foreach (Match m in Regex.Matches(s, @"\b([ABCD])\b"))
        last = m.Groups[1].Value.ToUpperInvariant();
    return last;
}

static string ExtractCode(string answer)
{
    int start = answer.IndexOf("```", StringComparison.Ordinal);
    if (start >= 0)
    {
        int bodyStart = answer.IndexOf('\n', start);
        if (bodyStart < 0) return "";
        int end = answer.IndexOf("```", bodyStart + 1, StringComparison.Ordinal);
        if (end > bodyStart) return answer[(bodyStart + 1)..end];
    }
    return answer;
}

static string Canonical(string s)
{
    string t = s.Trim();
    int a = t.IndexOfAny(new[] { '{', '[' });
    int b = Math.Max(t.LastIndexOf('}'), t.LastIndexOf(']'));
    if (a < 0 || b <= a) return "";
    try
    {
        var node = JsonNode.Parse(t[a..(b + 1)]);
        if (node is null) return "";
        return Canon(node);
    }
    catch { return ""; }
}

static string Canon(JsonNode node)
{
    if (node is JsonObject o)
    {
        var keys = o.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal);
        return "{" + string.Join(",", keys.Select(k => JsonValue.Create(k)!.ToJsonString() + ":" + Canon(o[k]!))) + "}";
    }
    if (node is JsonArray a)
        return "[" + string.Join(",", a.Select(n => Canon(n!))) + "]";
    if (node is JsonValue v)
    {
        if (v.TryGetValue<double>(out var d)) return d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        return v.ToJsonString();
    }
    return node.ToJsonString();
}

sealed record Item(string Id, string Category, string Prompt, string Kind, string Expected, string[] Tests);

sealed record Result(string Id, string Category, int Status, bool? Ok, string Finish,
    string Answer, string Reasoning, int Tokens, double Tps, string Error, string Expected, string Prompt)
{
    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["category"] = Category,
        ["status"] = Status,
        ["ok"] = Ok,
        ["finish"] = Finish,
        ["answer_chars"] = Answer.Length,
        ["reasoning_chars"] = Reasoning.Length,
        ["tokens"] = Tokens,
        ["tps"] = Tps,
        ["answer"] = Answer.Length > 800 ? Answer[..800] : Answer,
        ["reasoning_tail"] = Reasoning.Length > 200 ? Reasoning[^200..] : Reasoning,
        ["expected"] = Expected,
        ["prompt"] = Prompt.Length > 500 ? Prompt[..500] : Prompt,
        ["error"] = Error.Length > 0 ? Error : null,
    };
}