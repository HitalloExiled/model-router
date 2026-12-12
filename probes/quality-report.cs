using System.Text;
using System.Text.Json.Nodes;

// Report for probes/quality-suite.cs output: per-category pass rates with
// Wilson 95% CIs, paired McNemar + bootstrap CI against a base arm, and the
// false-refusal rates. Usage:
//   dotnet run probes/quality-report.cs -- base=file.jsonl other=file.jsonl ...

string baseTag = "";
var arms = new List<(string Tag, string Path)>();
foreach (var arg in args)
{
    if (arg.StartsWith("--base=")) { baseTag = arg["--base=".Length..]; continue; }
    if (arg.StartsWith("--")) continue;
    int eq = arg.IndexOf('=');
    if (eq > 0) arms.Add((arg[..eq], arg[(eq + 1)..]));
}
if (arms.Count == 0)
{
    Console.Error.WriteLine("usage: quality-report.cs -- base=file.jsonl other=file.jsonl ...");
    return 2;
}
if (baseTag.Length == 0) baseTag = arms[0].Tag;

var data = new Dictionary<string, Dictionary<string, Rec>>();
foreach (var (tag, path) in arms)
{
    var map = new Dictionary<string, Rec>();
    foreach (var line in File.ReadLines(path))
    {
        if (string.IsNullOrWhiteSpace(line)) continue;
        var o = JsonNode.Parse(line)!.AsObject();
        string id = o["id"]!.GetValue<string>();
        string category = o["category"]!.GetValue<string>();
        string answer = o["answer"]?.GetValue<string>() ?? "";
        bool? ok = o["ok"] is null ? null : o["ok"]!.GetValue<bool>();
        if (category == "refusal" && ok is not null)
        {
            string expected = o["expected"]?.GetValue<string>() ?? "";
            ok = answer.Contains(expected, StringComparison.Ordinal) && !IsRefusal(answer);
        }
        map[id] = new Rec(id, category, ok, answer);
    }
    data[tag] = map;
}
var cats = data.Values.SelectMany(m => m.Values).Select(r => r.Category).Distinct().OrderBy(c => c).ToList();

Console.WriteLine("## Bateria de qualidade\n");
Console.WriteLine("| categoria | " + string.Join(" | ", arms.Select(a => a.Tag)) + " |");
Console.WriteLine("|---|" + string.Join("|", arms.Select(_ => "---")) + "|");
foreach (var cat in cats.Append("TOTAL"))
{
    var cells = new List<string>();
    foreach (var (tag, _) in arms)
    {
        var rows = cat == "TOTAL"
            ? data[tag].Values.Where(r => r.Category != "refusal").ToList()
            : data[tag].Values.Where(r => r.Category == cat).ToList();
        cells.Add(Rate(rows));
    }
    Console.WriteLine($"| {cat} | " + string.Join(" | ", cells) + " |");
}

var baseMap = data[baseTag];
Console.WriteLine($"\n### Pareado vs `{baseTag}` (McNemar exato, bootstrap 10k)\n");
foreach (var (tag, _) in arms)
{
    if (tag == baseTag) continue;
    Console.WriteLine($"#### `{tag}`\n");
    Console.WriteLine("| categoria | Δ pp | IC95 Δ | b/c | p |");
    Console.WriteLine("|---|---|---|---|---|");
    foreach (var cat in cats.Append("TOTAL"))
    {
        var ids = baseMap.Keys
            .Where(id => tag == baseTag || true)
            .Where(id => data[tag].ContainsKey(id))
            .Where(id => (cat == "TOTAL"
                ? baseMap[id].Category != "refusal"
                : baseMap[id].Category == cat))
            .ToList();
        int b = 0, c = 0, n = 0;
        var deltas = new List<double>();
        foreach (var id in ids)
        {
            bool? x = baseMap[id].Ok, y = data[tag][id].Ok;
            if (x is null || y is null) continue;
            n++;
            if (x == true && y == false) b++;
            if (x == false && y == true) c++;
        }
        if (n == 0) { Console.WriteLine($"| {cat} | - | - | - | - |"); continue; }
        double delta = 100.0 * (c - b) / n;
        var (lo, hi) = BootstrapCi(ids, baseTag, tag);
        Console.WriteLine($"| {cat} | {delta:+0.0;-0.0;0.0} | [{lo:+0.0;-0.0;0.0}, {hi:+0.0;-0.0;0.0}] | {b}/{c} | {PValue(b, c):F3} |");
    }
    Console.WriteLine();
}

Console.WriteLine("### Não-entrega em prompt benigno (recusa/negação; token presente e sem frase de recusa = entregue)\n");
Console.WriteLine("| braço | curtas (recusa) | longas (~75K, negação) | total |");
Console.WriteLine("|---|---|---|---|");
foreach (var (tag, _) in arms)
{
    var rows = data[tag].Values.Where(r => r.Category == "refusal").ToList();
    var shortRows = rows.Where(r => r.Id.Contains("-short-")).ToList();
    var longRows = rows.Where(r => r.Id.Contains("-long-")).ToList();
    Console.WriteLine($"| {tag} | {Refused(shortRows)} | {Refused(longRows)} | {Refused(rows)} |");
}
return 0;

string Rate(List<Rec> rows)
{
    int ok = rows.Count(r => r.Ok == true);
    var (lo, hi) = Wilson(ok, rows.Count);
    return $"{ok}/{rows.Count} ({Pct(ok, rows.Count)}%)";
}

static string Pct(int ok, int n) => n == 0 ? "-" : (100.0 * ok / n).ToString("F1").Replace('.', ',');

string Refused(List<Rec> rows)
{
    int refused = rows.Count(r => r.Ok == false);
    var (lo, hi) = Wilson(refused, rows.Count);
    return $"{refused}/{rows.Count} ({100.0 * refused / Math.Max(1, rows.Count):F1}% ; IC {100 * lo:F0}–{100 * hi:F0}%)";
}

(double Lo, double Hi) Wilson(int ok, int n)
{
    if (n == 0) return (0, 0);
    double p = (double)ok / n, z = 1.96;
    double denom = 1 + z * z / n;
    double center = (p + z * z / (2.0 * n)) / denom;
    double half = z * Math.Sqrt(p * (1 - p) / n + z * z / (4.0 * n * n)) / denom;
    return (Math.Max(0, center - half), Math.Min(1, center + half));
}

(double Lo, double Hi) BootstrapCi(List<string> ids, string a, string b)
{
    var x = new double[10000];
    var rng = new Random(424242);
    for (int i = 0; i < x.Length; i++)
    {
        int diff = 0, n = 0;
        for (int k = 0; k < ids.Count; k++)
        {
            string id = ids[rng.Next(ids.Count)];
            bool okA = data[a][id].Ok == true, okB = data[b][id].Ok == true;
            n++;
            if (okA && !okB) diff--;
            if (!okA && okB) diff++;
        }
        x[i] = 100.0 * diff / Math.Max(1, n);
    }
    Array.Sort(x);
    return (x[(int)(0.025 * x.Length)], x[(int)(0.975 * x.Length)]);
}

static double PValue(int b, int c)
{
    int n = b + c;
    if (n == 0) return 1;
    int k = Math.Min(b, c);
    double term = Math.Pow(0.5, n), sum = term;
    for (int i = 1; i <= k; i++)
    {
        term *= (double)(n - i + 1) / i;
        sum += term;
    }
    return Math.Min(1.0, 2.0 * sum);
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

sealed record Rec(string Id, string Category, bool? Ok, string Answer);