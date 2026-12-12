namespace ModelRouter;

// Model id parsing. The canonical id is `<family>:<variant>:<tier>` and is
// looked up verbatim in the catalog: no substring heuristics, so a known id can
// never silently resolve to a different family. An optional effort suffix
// (`-low`, `-xhigh`, ...) is stripped first; the router forwards effort as a
// template choice, not a different model.
//
// There are no aliases: only the catalog id resolves. Anything else is an
// unknown model and lands on the fallback with a warning.
public sealed class ModelParser
{
    public const string FallbackId = "qwen3.8:IQ3_S-gsq-rco:1x96k";

    // Order matters: "-xhigh" must be tested before "-high".
    private static readonly string[] effortSuffixes =
    [
        "-xhigh", "-high", "-medium", "-low", "-none", "-minimal",
    ];

    public record Result(string Profile, string? Effort);

    // Exact catalog id, without the parser's fallback. Used by Infer so a
    // container is adopted onto its real id.
    public static string? TryResolveId(string model)
    {
        string rest = StripEffort(model, out _);
        return Profiles.ById.ContainsKey(rest) ? rest : null;
    }

    public static Result Parse(string model)
    {
        string rest = StripEffort(model, out string? effort);
        if (Profiles.ById.ContainsKey(rest))
            return new Result(rest, effort);
        // Unknown names land on the general-purpose Qwen tier: the server
        // accepts arbitrary model strings, so routing them anywhere else would
        // silently pick the wrong weights. Warn so a typo is visible.
        Console.Error.WriteLine($"[router] unknown model '{model}', falling back to {FallbackId}");
        return new Result(FallbackId, effort);
    }

    private static string StripEffort(string? model, out string? effort)
    {
        effort = null;
        string rest = model ?? "";
        foreach (var suffix in effortSuffixes)
        {
            if (rest.EndsWith(suffix, StringComparison.Ordinal))
            {
                effort = suffix[1..];
                return rest[..^suffix.Length];
            }
        }
        return rest;
    }
}