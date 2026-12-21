namespace ModelRouter.Configuration;

// One row per routed model. The id `<family>:<variant>:<tier>` is the single
// identity: it is the router key, the launcher `--profile` and `--alias`, the
// slot-key family token and the OpenCode model id. `Family` is the short alias
// (what a human types and what Effort/SlotKey key on); `Launcher` is the
// engine-relative script under launchers/<engine>/ (serve.sh), kept separate so
// a model id never has to name a file.
//
// `Variant` is the level-2 directory under MODEL_ROUTER_MODELS_DIR, verbatim.
// `WeightsFile` is the shard llama.cpp loads (the first one for Qwen4; the
// Engram shard follows it from the same directory).
//
// Geometry (Window/Slots/Speed/KvType/Spec/MtpFits/Ncmoe/MoeCacheMib) mirrors
// the launchers exactly; every measured number lives with its tier.
public sealed record ModelSpec(
    string Family,
    string Variant,
    string Tier,
    string FamilyDir,
    string Launcher,
    string WeightsFile,
    int Window,
    int Slots,
    int Speed,
    string KvType,
    string Spec,
    bool MtpFits,
    bool VisionDefault,
    int Ncmoe,
    int MoeCacheMib,
    string Owner)
{
    public string Id => $"{Family}:{Variant}:{Tier}";
}

public static class ModelCatalog
{
    public const string Qwen38 = "qwen3.8";
    public const string Bonsai = "bonsai-2.5";
    public const string Qwen4 = "qwen4";
    public const string MuseGlimmer = "muse-glimmer";

    public const string Qwen38Variant = "IQ3_S-gsq-rco";
    public const string BonsaiVariant = "PTQ1_0-mtp";
    public const string MuseVariant = "UD-Q4_K_XL";

    private const string Qwen38Base = "Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf";
    private const string Qwen38Mtp = "Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf";
    private const string BonsaiPack = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf";
    private const string MuseWeights = "Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf";

    private static ModelSpec Q38(string tier, int window, int slots, int speed,
        string kv, string spec, string weights, bool vision = false) =>
        new(Qwen38, Qwen38Variant, tier, "Qwen3.8-27B", "serve.sh",
            weights, window, slots, speed, kv, spec, false, vision, 0, 0, "llama.cpp");

    private static ModelSpec B(string tier, int window, int slots, int speed,
        string kv, bool mtpFits, bool vision = false) =>
        new(Bonsai, BonsaiVariant, tier, "Bonsai-2.5-27B", "serve.sh",
            BonsaiPack, window, slots, speed, kv, "", mtpFits, vision, 0, 0, "prism");

    private static ModelSpec Q4(string variant, string tier, string weights,
        int window, int slots, int speed, int ncmoe = 0, int cache = 0) =>
        new(Qwen4, variant, tier, "Qwen4-35B-A3B", "serve.sh",
            weights, window, slots, speed, "q4_0", "draft-mtp:nmax=1",
            false, false, ncmoe, cache, "llama.cpp");

    // Muse carries the mmproj encoder on every tier: image and video are not
    // optional, so VisionDefault is true in both rows.
    private static ModelSpec Muse(string tier, int window, int slots, int speed, string spec) =>
        new(MuseGlimmer, MuseVariant, tier, "Muse-Glimmer-1.5-30B", "serve.sh",
            MuseWeights, window, slots, speed, "q4_0", spec,
            false, true, 0, 0, "llama.cpp");

    // The 35 routed models. Every measured qwen4 GSQ geometry that boots is
    // exposed: 5x128k and 4x160k need 655,360 KV tokens and fail to allocate
    // compute buffers at load, so they stay out of the catalog. The ceiling is
    // 524,288 total KV tokens (1x512k, 2x256k and 4x128k).
    public static readonly IReadOnlyList<ModelSpec> All =
    [
        // qwen3.8 — IQ3_S-gsq-rco
        Q38("1x64k", 65536, 1, 65, "q4_0", "draft-mtp:nmax=3", Qwen38Mtp),
        Q38("1x96k", 98304, 1, 33, "q8_0", "none", Qwen38Base),
        Q38("1x256k", 262144, 1, 33, "q4_0", "none", Qwen38Base),
        Q38("2x96k", 98304, 2, 33, "q4_0", "none", Qwen38Base),
        Q38("2x128k", 131072, 2, 33, "q4_0", "none", Qwen38Base),
        Q38("4x64k", 65536, 4, 33, "q4_0", "none", Qwen38Base),
        Q38("1x64k-vision", 65536, 1, 33, "q8_0", "none", Qwen38Base, vision: true),
        Q38("1x200k", 204800, 1, 65, "q4_0", "draft-mtp:nmax=3", Qwen38Mtp),

        // bonsai-2.5 — PTQ1_0-mtp (ternary). MTP fits only where the draft
        // contexts still leave the 2 GiB reserve (measured 2026-11-26).
        B("1x256k", 262144, 1, 138, "q4_0", mtpFits: true),
        B("2x256k", 262144, 2, 123, "q4_0", mtpFits: true),
        B("2x200k", 204800, 2, 130, "q4_0", mtpFits: true),
        B("3x256k", 262144, 3, 102, "q4_0", mtpFits: false),
        B("3x200k", 204800, 3, 101, "q4_0", mtpFits: false),
        B("2x128k", 131072, 2, 126, "q4_0", mtpFits: true),
        B("4x128k", 131072, 4, 130, "q4_0", mtpFits: true),
        B("5x128k", 131072, 5, 104, "q4_0", mtpFits: false),
        B("6x128k", 131072, 6, 104, "q4_0", mtpFits: false),
        B("6x64k", 65536, 6, 122, "q4_0", mtpFits: true),
        B("8x64k", 65536, 8, 104, "q4_0", mtpFits: false),
        B("1x64k-vision", 65536, 1, 135, "q8_0", mtpFits: true, vision: true),

        // qwen4 — UD and GSQ-RCO quants.
        Q4("UD-IQ4_XS", "2x128k",
            "Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf", 131072, 2, 143,
            ncmoe: 16, cache: 2560),
        Q4("UD-IQ3_XXS", "1x128k",
            "Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf", 131072, 1, 186),
        Q4("UD-IQ3_XXS", "1x200k",
            "Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf", 204800, 1, 183),
        Q4("UD-IQ3_XXS", "1x256k",
            "Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf", 262144, 1, 135),

        // qwen4 — GSQ-RCO IQ3_XXS (3.25 bpw, all experts on the GPU). Every
        // geometry below was measured on 2026-12-08: 524,288 total KV tokens is
        // the ceiling, and what bounds a tier is the total, not the slot count.
        Q4("GSQ-RCO-IQ3_XXS", "1x256k",
            "Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf", 262144, 1, 80),
        Q4("GSQ-RCO-IQ3_XXS", "1x384k",
            "Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf", 393216, 1, 62),
        Q4("GSQ-RCO-IQ3_XXS", "1x512k",
            "Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf", 524288, 1, 51),
        Q4("GSQ-RCO-IQ3_XXS", "2x128k",
            "Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf", 131072, 2, 110),
        Q4("GSQ-RCO-IQ3_XXS", "2x192k",
            "Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf", 196608, 2, 88),
        Q4("GSQ-RCO-IQ3_XXS", "2x256k",
            "Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf", 262144, 2, 132),
        Q4("GSQ-RCO-IQ3_XXS", "3x128k",
            "Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf", 131072, 3, 122),
        Q4("GSQ-RCO-IQ3_XXS", "4x128k",
            "Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf", 131072, 4, 118),

        // muse-glimmer — UD-Q4_K_XL (dense 30B). Measured 2026-12-20 with the
        // mmproj loaded: 129 t/s decode (dflash2 draft) at 256K and 48 t/s
        // without at 512K. The video tier drops the drafter because a clip costs
        // prefill (119 s for a 5-minute 720p clip), not decode.
        Muse("1x256k", 262144, 1, 129, "draft-dflash2:nmax=15"),
        // Two-session geometry: same KV pool as 1x256k (262144) split into two
        // 128K arenas, drafter kept. Speed is the 1x256k single-slot rate until
        // a two-slot run is measured.
        Muse("2x128k", 131072, 2, 129, "draft-dflash2:nmax=15"),
        Muse("1x512k-video", 524288, 1, 48, "none"),
    ];

    public static readonly IReadOnlyDictionary<string, ModelSpec> ById =
        All.ToDictionary(s => s.Id, StringComparer.Ordinal);
}