using System.Security.Cryptography;
using System.Text;
using ModelRouter.Configuration;

namespace ModelRouter;

// Routing tables keyed by the model id `<family>:<variant>:<tier>`. The values
// come from ModelCatalog (the single source of truth); this class only derives
// the lookups, the env-aware KV/spec resolution and the fallback slot key.
public static class Profiles
{
    public static readonly IReadOnlyList<ModelSpec> Specs = ModelCatalog.All;
    public static readonly IReadOnlyDictionary<string, ModelSpec> ById = ModelCatalog.ById;

    private static string[] IdsWhere(Func<ModelSpec, bool> pred) =>
        ModelCatalog.All.Where(pred).Select(s => s.Id).ToArray();

    public static readonly IReadOnlyCollection<string> Qwen38All =
        IdsWhere(s => s.Family == ModelCatalog.Qwen38);
    public static readonly IReadOnlyCollection<string> BonsaiAll =
        IdsWhere(s => s.Family == ModelCatalog.Bonsai);
    public static readonly IReadOnlyCollection<string> Qwen4All =
        IdsWhere(s => s.Family == ModelCatalog.Qwen4);
    public static readonly IReadOnlyCollection<string> MuseAll =
        IdsWhere(s => s.Family == ModelCatalog.MuseGlimmer);

    // Weights file per id, mirroring the launcher's per-tier file.
    public static readonly IReadOnlyDictionary<string, string> Qwen38Files =
        ModelCatalog.All.Where(s => s.Family == ModelCatalog.Qwen38)
            .ToDictionary(s => s.Id, s => s.WeightsFile, StringComparer.Ordinal);
    public static readonly IReadOnlyDictionary<string, string> BonsaiFiles =
        ModelCatalog.All.Where(s => s.Family == ModelCatalog.Bonsai)
            .ToDictionary(s => s.Id, s => s.WeightsFile, StringComparer.Ordinal);
    public static readonly IReadOnlyDictionary<string, string> Qwen4Files =
        ModelCatalog.All.Where(s => s.Family == ModelCatalog.Qwen4)
            .ToDictionary(s => s.Id, s => s.WeightsFile, StringComparer.Ordinal);
    public static readonly IReadOnlyDictionary<string, string> MuseFiles =
        ModelCatalog.All.Where(s => s.Family == ModelCatalog.MuseGlimmer)
            .ToDictionary(s => s.Id, s => s.WeightsFile, StringComparer.Ordinal);

    // Every routed model (35). LlamaAll is the same set: all families run
    // llama.cpp builds and none gets an injected reasoning budget.
    public static readonly IReadOnlyCollection<string> ProfilesSet =
        ModelCatalog.All.Select(s => s.Id).ToArray();
    public static readonly IReadOnlyCollection<string> LlamaAll = ProfilesSet;

    // Tiers that can carry a vision encoder (all of them ship or can load one).
    public static readonly IReadOnlyCollection<string> VisionCapable = ProfilesSet;

    // Per-slot context window (a client sees one slot, not the whole pool).
    public static readonly IReadOnlyDictionary<string, int> Windows =
        ModelCatalog.All.ToDictionary(s => s.Id, s => s.Window, StringComparer.Ordinal);

    // Parallel slots each profile boots with.
    public static readonly IReadOnlyDictionary<string, int> Slots =
        ModelCatalog.All.ToDictionary(s => s.Id, s => s.Slots, StringComparer.Ordinal);

    // Measured decode throughput (tok/s). Speed dominates write/edit.
    public static readonly IReadOnlyDictionary<string, int> Speed =
        ModelCatalog.All.ToDictionary(s => s.Id, s => s.Speed, StringComparer.Ordinal);

    // Default image refs, kept here so the fallback slot key can include the
    // build without duplicating the pin in BackendManager. One pin per engine:
    // llama.cpp serves qwen3.8, qwen4 and muse-glimmer with the same image.
    // b13537 (revision 3e09b633) is the first build whose libmtmd knows
    // muse-glimmer-1.5, and the 2026-12-20 A/B showed no regression on qwen4 or
    // qwen3.8 (decode +5%/+3%, prefill equal, VRAM equal or lower).
    public const string DefaultLlamaCppImage =
        "ghcr.io/ggml-org/llama.cpp@sha256:d940224284b7cff401b03b7b66e322ab76afbccfb09107d1a13f8e256ddface3";
    // prism is built locally from the PrismML fork; the tag is the GPU arch.
    public const string DefaultPrismImage = "prism:sm89";
    // Strata (optional engine, MODEL_ROUTER_INFERENCE_ENGINE=strata). Pinned by
    // tag because the image is the engine build itself; rollback is the same
    // tag field on MODEL_ROUTER_STRATA_IMAGE. 0.2.40 ships main engine 0.1.91
    // and the q4_lite shape engine 0.1.89; the Qwen4 GGUF route still uses
    // component:strata-q4-lite (q4_lite 0.1.89), not the main engine.
    public const string DefaultStrataImage = "ghcr.io/niko1221/strata:0.2.40-cuda13";

    // The model id's family alias, or null when the id is not catalogued.
    public static string? Family(string? profile) =>
        profile is not null && ById.TryGetValue(profile, out var s) ? s.Family : null;

    // Launcher file under launchers/<engine>/ (serve.sh for every engine), used
    // to pick the process to exec. Independent from the model identity.
    public static string? Launcher(string profile) =>
        ById.TryGetValue(profile, out var s) ? s.Launcher : null;

    // Strata validates the request `model` against its single internal id,
    // `<family-dir>-<variant>` lowercased (e.g. qwen4-35b-a3b-ud-iq4_xs). The
    // public model id stays the catalog id; only the upstream body is rewritten.
    public static string? StrataModelId(string profile) =>
        ById.TryGetValue(profile, out var s)
            ? $"{s.FamilyDir}-{s.Variant}".ToLowerInvariant()
            : null;

    // Vision tier: boots with the mmproj encoder by default.
    public static bool IsVisionDefault(string profile) =>
        ById.TryGetValue(profile, out var s) && s.VisionDefault;

    // Manual fallback for the launcher's --slot-key. A slot dump is valid only
    // for the geometry that produced it, so the key covers every input that
    // changes the KV layout or the saved state: weights, slots, per-slot ctx,
    // KV type, flash-attn, kv-unified, spec/MTP, mmproj and the build. The
    // "fallback-" namespace keeps it from ever matching a script key; mixing
    // the two would restore the wrong shape. The launcher remains the source
    // of truth when it can answer.
    public static string SlotKey(string profile, bool wantMmproj, string? engine = null)
    {
        // A dump is engine-specific even when the geometry matches: never let
        // llama.cpp and Strata share a key if the fallback path is ever used.
        engine ??= Engines.Plan(profile).Effective;
        string family = Family(profile) ?? "x";
        int slots = Slots.TryGetValue(profile, out int s) ? s : 1;
        int window = Windows.TryGetValue(profile, out int w) ? w : 0;
        string kv = KvType(profile);
        string spec = Spec(profile);
        bool mmproj = wantMmproj || IsVisionDefault(profile);
        string image = family == ModelCatalog.Bonsai
            ? EnvOr("MODEL_ROUTER_PRISM_IMAGE", DefaultPrismImage)
            : EnvOr("MODEL_ROUTER_LLAMACPP_IMAGE", DefaultLlamaCppImage);
        string weights = ById.TryGetValue(profile, out var spec0) ? spec0.WeightsFile : profile;
        var off = Offload(profile);
        string src = string.Join('|',
            "fallback",
            $"engine={engine}",
            $"family={family}",
            $"weights={weights}",
            $"slots={slots}",
            $"ctx={window}",
            $"kvk={kv}",
            $"kvv={kv}",
            "fa=on",
            $"kvunified={(slots <= 1 ? 1 : 0)}",
            $"spec={spec}",
            $"mmproj={(mmproj ? "on" : "off")}",
            $"build={image}",
            $"offload=ncmoe={off.Ncmoe}:cache={off.CacheMib}");
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(src));
        return $"fallback-{family}-{Convert.ToHexString(hash).ToLowerInvariant()[..10]}";
    }

    // Expert offload per tier, mirroring the launcher's per-profile flags.
    // Only the 2x128K IQ4_XS tier needs it: without -ncmoe the KV for two
    // 128K slots does not fit on the 24 GiB card.
    private static (int Ncmoe, int CacheMib) Offload(string profile) =>
        ById.TryGetValue(profile, out var s) ? (s.Ncmoe, s.MoeCacheMib) : (0, 0);

    private static string EnvOr(string name, string fallback)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(v) ? fallback : v;
    }

    // Same defaults as the launchers; the env override is part of the key.
    private static string KvType(string profile)
    {
        string catalogDefault = ById.TryGetValue(profile, out var s) ? s.KvType : "q4_0";
        if (Family(profile) == ModelCatalog.Bonsai)
            return EnvOr("MODEL_ROUTER_BONSAI_KV_TYPE", catalogDefault);
        return catalogDefault;
    }

    // Speculative-decoding mode, mirroring the launchers' resolution.
    private static string Spec(string profile)
    {
        if (!ById.TryGetValue(profile, out var s)) return "none";
        if (s.Family != ModelCatalog.Bonsai) return s.Spec;
        string mode = EnvOr("MODEL_ROUTER_BONSAI_MTP", "auto");
        if (mode == "auto") return s.MtpFits ? "on" : "off";
        return mode;
    }
}