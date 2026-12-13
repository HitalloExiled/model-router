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

    // Every routed model (31). LlamaAll is the same set: all families run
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
    // build without duplicating the pin in BackendManager.
    public const string DefaultQwen38Image =
        "ghcr.io/ggml-org/llama.cpp:server-cuda@sha256:ae96e52f8b2106ea82bad786ee2d08bb9b0a8c93403df9c27ae1bf065a118089";
    public const string DefaultBonsaiImage = "bonsai-llama-4090:sm89";
    // Qwen4 runs on a newer stock build than qwen3.8: b12973 (revision
    // 59b7165). The bump was evaluated on Qwen3.8 and showed no gain, so the
    // qwen3.8 pin stays at b12464 and only this family uses b12973.
    public const string DefaultQwen4Image =
        "ghcr.io/ggml-org/llama.cpp@sha256:aeea46f3c9140f5d63c15a17a3386499980b60ad993b683a562a48417b037085";
    // Strata (optional engine, MODEL_ROUTER_INFERENCE_ENGINE=strata). Pinned by
    // tag because the image is the engine build itself; rollback is the same
    // tag field on MODEL_ROUTER_STRATA_IMAGE.
    public const string DefaultStrataImage = "ghcr.io/niko1221/strata:0.2.29-cuda13";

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
            ? EnvOr("MODEL_ROUTER_BONSAI_IMAGE", DefaultBonsaiImage)
            : family == ModelCatalog.Qwen4
                ? EnvOr("MODEL_ROUTER_QWEN4_IMAGE", DefaultQwen4Image)
                : EnvOr("MODEL_ROUTER_QWEN38_IMAGE", DefaultQwen38Image);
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