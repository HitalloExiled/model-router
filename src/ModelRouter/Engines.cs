using System.Collections.Concurrent;
using ModelRouter.Configuration;

namespace ModelRouter;

// The engine dimension is orthogonal to the model profile. A profile says
// which weights and geometry to run; the engine says which runtime serves
// them. `MODEL_ROUTER_INFERENCE_ENGINE` requests one engine globally and never
// changes a model id: the tier stays `<family>:<variant>:Nx<K>`.
//
// Default is llama.cpp. `strata` is attempted for every family (there is no
// fixed support list: a model is supported when Strata boots it and answers a
// smoke request). When Strata cannot boot a model — an architecture it does
// not know is the fast-fail case — the caller records that here and the next
// plan resolves to the family's native engine (llama.cpp, or prism for Bonsai)
// with an explicit reason, never failing the request. The cache lives for the
// process lifetime: a transient failure (OOM/VRAM) must not be recorded, only
// a definitive "this engine cannot run these weights".
public sealed record EnginePlan(
    string Requested,
    string Effective,
    string Native,
    string? Fallback)
{
    public bool IsStrata => Effective == Engines.Strata;

    // True when the requested engine could not be used and the native engine
    // took over (cache hit today; a boot failure fills it).
    public bool FellBack => Fallback is not null;

    // One-line evidence for /health and the request log.
    public string Describe() => FellBack
        ? $"engine={Effective} requested={Requested} fallback={Fallback}"
        : $"engine={Effective}";
}

public static class Engines
{
    public const string LlamaCpp = "llama.cpp";
    public const string Prism = "prism";
    public const string Strata = "strata";

    // A launcher exit code reserved for "these weights are not supported by
    // this engine" (fast, definitive). Anything else is transient and must not
    // poison the cache.
    public const int ExitIncompatible = 4;

    private static readonly string RequestedEngine = InitRequested();

    // (family|variant) -> reason Strata cannot run it. One cache entry covers
    // every tier of the same weights: the architecture failure is per model,
    // not per context geometry.
    private static readonly ConcurrentDictionary<string, string> Unsupported =
        new(StringComparer.Ordinal);

    public static string Requested => RequestedEngine;
    public static bool RequestedStrata => RequestedEngine == Strata;

    private static string InitRequested()
    {
        string raw = Environment.GetEnvironmentVariable("MODEL_ROUTER_INFERENCE_ENGINE") ?? "";
        if (raw.Trim().Length > 0 && !TryParse(raw, out _))
            Console.Error.WriteLine(
                $"[router] unknown MODEL_ROUTER_INFERENCE_ENGINE='{raw.Trim()}', using {LlamaCpp}");
        return Parse(raw);
    }

    // Case-insensitive, whitespace-tolerant. Unknown values resolve to the
    // default (llama.cpp); TryParse reports whether the value was understood
    // so the caller can warn once at startup.
    public static bool TryParse(string? raw, out string engine)
    {
        string value = (raw ?? "").Trim().ToLowerInvariant();
        engine = LlamaCpp;
        switch (value)
        {
            case "":
            case "llama.cpp":
            case "llamacpp":
            case "llama":
                return true;
            case "strata":
                engine = Strata;
                return true;
            default:
                return false;
        }
    }

    public static string Parse(string? raw) => TryParse(raw, out string engine) ? engine : LlamaCpp;

    // The engine a model would run if Strata were not in play. Bonsai keeps its
    // own prism build; every other family runs llama.cpp.
    public static string Native(string? family) =>
        family == ModelCatalog.Bonsai ? Prism : LlamaCpp;

    // Effective engine for a profile. When Stratas is requested and the model
    // is not known-incompatible, Strata is planned; the boot path still falls
    // back if the attempt fails.
    public static EnginePlan Plan(string profile) =>
        Plan(RequestedEngine, profile, UnsupportedReason(profile));

    // Pure overload: same decision without touching process state.
    public static EnginePlan Plan(string requested, string profile, string? unsupportedReason)
    {
        string native = Native(Profiles.Family(profile));
        if (requested != Strata)
            return new EnginePlan(requested, native, native, null);
        if (unsupportedReason is not null)
            return new EnginePlan(requested, native, native, unsupportedReason);
        return new EnginePlan(requested, Strata, native, null);
    }

    // Cache identity for the incompatibility map: every tier of the same
    // weights shares one entry (the failure is per model, not per geometry).
    // Public so the boot path can key its per-process fallback the same way.
    public static string ModelKey(string profile)
    {
        if (Profiles.ById.TryGetValue(profile, out var spec))
            return $"{spec.Family}|{spec.Variant}";
        return profile;
    }

    public static string? UnsupportedReason(string profile)
        => Unsupported.TryGetValue(ModelKey(profile), out var reason) ? reason : null;

    public static bool IsUnsupported(string profile) => UnsupportedReason(profile) is not null;

    // Record a definitive incompatibility (launcher exit 4 / architecture
    // rejected before loading). Never call this for OOM, port races or a
    // timeout: those retry on the next request.
    public static void MarkUnsupported(string profile, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        Unsupported[ModelKey(profile)] = reason;
        Console.Error.WriteLine($"[router] strata cannot run {ModelKey(profile)}: {reason}");
    }

    // Tests and diagnostics (e.g. after pulling a newer image in a long-lived
    // process). Not called by the request path.
    public static void ClearUnsupported() => Unsupported.Clear();
}