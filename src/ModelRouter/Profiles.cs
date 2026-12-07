using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace ModelRouter;

public static class Profiles
{
    // Weights file per tier. GGUF, Bonsai and Qwen4 are the families; NInfer
    // was dropped from main, so an unknown model falls back to the
    // general-purpose Qwen tier (gguf-range).
    public static readonly IReadOnlyDictionary<string, string> GgufFiles =
        new Dictionary<string, string>
        {
            ["gguf-speed"] = "Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf",
            ["gguf-range"] = "Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf",
            ["gguf-max"] = "Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf",
            ["gguf-duo"] = "Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf",
            ["gguf-duo128"] = "Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf",
            ["gguf-quad"] = "Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf",
            ["gguf-vision"] = "Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf",
            ["gguf-single200"] = "Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf",
        };

    public static readonly IReadOnlyDictionary<string, string> BonsaiFiles =
        new Dictionary<string, string>
        {
            ["bonsai-max"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-duo256"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-duo200"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-trio256"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-trio200"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-duo128"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-quad128"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-penta128"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-hexa128"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-hexa64"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-octo64"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
            ["bonsai-vision"] = "Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf",
        };

    // Qwen4-35B-A3B (Unsloth UD quants). One directory per quant under
    // Qwen4-35B-A3B/: the first shard is the GPU-visible body, the second is
    // the Engram (per_layer_token_embd) kept on CPU by the launcher's -ot.
    // iq4xs-2x128k is the default tier: 2 slots x 128K, q4_0 KV, with the
    // experts of 16 layers offloaded to the CPU (-ncmoe 16 + 2.5 GiB cache)
    // because 2x128K does not fit without it. The iq3xxs tiers trade quality
    // for long context and need no offload: 128K/200K/256K single-slot.
    public static readonly IReadOnlyDictionary<string, string> Qwen4Files =
        new Dictionary<string, string>
        {
            ["qwen4-iq4xs-2x128k"] = "Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf",
            ["qwen4-iq3xxs-128k"] = "Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf",
            ["qwen4-iq3xxs-200k"] = "Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf",
            ["qwen4-iq3xxs-256k"] = "Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf",
        };

    public static readonly IReadOnlyCollection<string> GgufAll =
        ["gguf-speed", "gguf-range", "gguf-max", "gguf-duo", "gguf-duo128",
         "gguf-quad", "gguf-vision", "gguf-single200"];

    public static readonly IReadOnlyCollection<string> BonsaiAll =
        ["bonsai-max", "bonsai-duo256", "bonsai-duo200", "bonsai-trio256",
         "bonsai-trio200",
         "bonsai-duo128", "bonsai-quad128", "bonsai-penta128", "bonsai-hexa128",
         "bonsai-hexa64", "bonsai-octo64", "bonsai-vision"];

    public static readonly IReadOnlyCollection<string> Qwen4All =
        ["qwen4-iq4xs-2x128k", "qwen4-iq3xxs-128k", "qwen4-iq3xxs-200k",
         "qwen4-iq3xxs-256k"];

    // Everything served by a llama.cpp-family image. No family gets an injected
    // reasoning budget (llama.cpp treats it as a hard sampler cap); effort is
    // template-only, see Effort.
    public static readonly IReadOnlyCollection<string> LlamaAll;

    // Tiers that can carry a vision encoder (all of them ship or can load one).
    public static readonly IReadOnlyCollection<string> VisionCapable;

    // Full set of known profiles (GGUF + Bonsai + Qwen4), mirrors python PROFILES.
    public static readonly IReadOnlyCollection<string> ProfilesSet;

    // Per-slot context window (a client sees one slot, not the whole pool).
    public static readonly IReadOnlyDictionary<string, int> Windows = new Dictionary<string, int>
    {
        ["gguf-speed"] = 65536, ["gguf-range"] = 98304, ["gguf-max"] = 262144,
        ["gguf-duo"] = 98304, ["gguf-duo128"] = 131072, ["gguf-quad"] = 65536,
        ["gguf-vision"] = 65536, ["gguf-single200"] = 204800,
        ["bonsai-max"] = 262144, ["bonsai-duo256"] = 262144,
        ["bonsai-duo200"] = 204800,
        ["bonsai-trio256"] = 262144, ["bonsai-trio200"] = 204800,
        ["bonsai-duo128"] = 131072, ["bonsai-quad128"] = 131072,
        ["bonsai-penta128"] = 131072, ["bonsai-hexa128"] = 131072,
        ["bonsai-hexa64"] = 65536,
        ["bonsai-octo64"] = 65536, ["bonsai-vision"] = 65536,
        ["qwen4-iq4xs-2x128k"] = 131072, ["qwen4-iq3xxs-128k"] = 131072,
        ["qwen4-iq3xxs-200k"] = 204800, ["qwen4-iq3xxs-256k"] = 262144,
    };

    // Parallel slots each profile boots with.
    public static readonly IReadOnlyDictionary<string, int> Slots = new Dictionary<string, int>
    {
        ["gguf-speed"] = 1, ["gguf-range"] = 1, ["gguf-max"] = 1,
        ["gguf-duo"] = 2, ["gguf-duo128"] = 2, ["gguf-quad"] = 4,
        ["gguf-vision"] = 1, ["gguf-single200"] = 1,
        ["bonsai-max"] = 1, ["bonsai-duo256"] = 2, ["bonsai-duo200"] = 2,
        ["bonsai-trio256"] = 3,
        ["bonsai-trio200"] = 3, ["bonsai-duo128"] = 2, ["bonsai-quad128"] = 4,
        ["bonsai-penta128"] = 5, ["bonsai-hexa128"] = 6, ["bonsai-hexa64"] = 6,
        ["bonsai-octo64"] = 8,
        ["bonsai-vision"] = 1,
        ["qwen4-iq4xs-2x128k"] = 2, ["qwen4-iq3xxs-128k"] = 1,
        ["qwen4-iq3xxs-200k"] = 1, ["qwen4-iq3xxs-256k"] = 1,
    };

    // Measured decode throughput (tok/s). Speed dominates write/edit.
    // Bonsai 2.5 numbers are the deployed MTP state (see the stack README):
    // decoding with MTP runs ~20-35% faster than the same tier without it.
    public static readonly IReadOnlyDictionary<string, int> Speed = new Dictionary<string, int>
    {
        ["gguf-speed"] = 65, ["gguf-single200"] = 65,
        ["gguf-range"] = 33, ["gguf-max"] = 33, ["gguf-duo"] = 33,
        ["gguf-duo128"] = 33, ["gguf-quad"] = 33, ["gguf-vision"] = 33,
        ["bonsai-max"] = 138, ["bonsai-duo256"] = 123, ["bonsai-duo200"] = 130,
        ["bonsai-trio256"] = 102, ["bonsai-trio200"] = 101,
        ["bonsai-duo128"] = 126, ["bonsai-quad128"] = 130,
        ["bonsai-penta128"] = 104, ["bonsai-hexa128"] = 104,
        // 6x64K + MTP: derived from octo64's measured 122 (same 64K slot and
        // MTP); not booted with MTP yet.
        ["bonsai-hexa64"] = 122,
        ["bonsai-octo64"] = 104, ["bonsai-vision"] = 135,
        // Qwen4 measured on the 4090 with MTP depth 1 (2026-12-05), short-prompt
        // decode; long-context decode is lower (see stacks/qwen4-stack notes).
        ["qwen4-iq4xs-2x128k"] = 143, ["qwen4-iq3xxs-128k"] = 186,
        ["qwen4-iq3xxs-200k"] = 183, ["qwen4-iq3xxs-256k"] = 135,
    };

    // Default image refs, kept here so the fallback slot key can include the
    // build without duplicating the pin in BackendManager.
    public const string DefaultLlamaImage =
        "ghcr.io/ggml-org/llama.cpp:server-cuda@sha256:ae96e52f8b2106ea82bad786ee2d08bb9b0a8c93403df9c27ae1bf065a118089";
    public const string DefaultBonsaiImage = "bonsai-llama-4090:sm89";
    // Qwen4 runs on a newer stock build than the gguf family: b12973 (revision
    // 59b7165). The bump was evaluated on Qwen3.8 and showed no gain, so the
    // gguf pin stays at b12464 and only this family uses b12973.
    public const string DefaultQwen4Image =
        "ghcr.io/ggml-org/llama.cpp@sha256:aeea46f3c9140f5d63c15a17a3386499980b60ad993b683a562a48417b037085";

    // family == python family(): returns "bonsai" | "gguf" | "qwen4" | null.
    public static string? Family(string profile) =>
        BonsaiAll.Contains(profile) ? "bonsai" :
        Qwen4All.Contains(profile) ? "qwen4" :
        GgufAll.Contains(profile) ? "gguf" : null;

    // Manual fallback for the launcher's --slot-key. A slot dump is valid only
    // for the geometry that produced it, so the key covers every input that
    // changes the KV layout or the saved state: weights, slots, per-slot ctx,
    // KV type, flash-attn, kv-unified, spec/MTP, mmproj and the build. The
    // "fallback-" namespace keeps it from ever matching a script key; mixing
    // the two would restore the wrong shape. The launcher remains the source
    // of truth when it can answer.
    public static string SlotKey(string profile, bool wantMmproj)
    {
        string family = Family(profile) ?? "x";
        int slots = Slots.TryGetValue(profile, out int s) ? s : 1;
        int window = Windows.TryGetValue(profile, out int w) ? w : 0;
        string kv = KvType(profile);
        string spec = Spec(profile);
        bool mmproj = wantMmproj || profile.EndsWith("-vision", StringComparison.Ordinal);
        string image = family == "bonsai"
            ? EnvOr("MODEL_ROUTER_BONSAI_IMAGE", DefaultBonsaiImage)
            : family == "qwen4"
                ? EnvOr("MODEL_ROUTER_QWEN4_IMAGE", DefaultQwen4Image)
                : EnvOr("MODEL_ROUTER_LLAMA_IMAGE", DefaultLlamaImage);
        string weights = GgufFiles.TryGetValue(profile, out var g) ? g
            : BonsaiFiles.TryGetValue(profile, out var b) ? b
            : Qwen4Files.TryGetValue(profile, out var q) ? q
            : profile;
        var off = Offload(profile);
        string src = string.Join('|',
            "fallback",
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
    private static (int Ncmoe, int CacheMib) Offload(string profile) => profile switch
    {
        "qwen4-iq4xs-2x128k" => (16, 2560),
        _ => (0, 0),
    };

    private static string EnvOr(string name, string fallback)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(v) ? fallback : v;
    }

    // Same defaults as the launchers; the env override is part of the key.
    private static string KvType(string profile)
    {
        if (Family(profile) == "bonsai")
            return EnvOr("MODEL_ROUTER_BONSAI_KV_TYPE",
                profile == "bonsai-vision" ? "q8_0" : "q4_0");
        if (Family(profile) == "qwen4")
            return "q4_0";
        return profile is "gguf-range" or "gguf-vision" ? "q8_0" : "q4_0";
    }

    // Speculative-decoding mode, mirroring the launchers' resolution.
    private static string Spec(string profile)
    {
        if (Family(profile) == "qwen4")
            return "draft-mtp:nmax=1";
        if (Family(profile) != "bonsai")
            return profile is "gguf-speed" or "gguf-single200"
                ? "draft-mtp:nmax=3" : "none";
        string mode = EnvOr("MODEL_ROUTER_BONSAI_MTP", "auto");
        if (mode == "auto")
            return MtpFits.Contains(profile) ? "on" : "off";
        return mode;
    }

    private static readonly HashSet<string> MtpFits =
    [
        "bonsai-max", "bonsai-duo256", "bonsai-duo200", "bonsai-duo128",
        "bonsai-quad128", "bonsai-hexa64", "bonsai-vision",
    ];

    static Profiles()
    {
        var all = new HashSet<string>(GgufAll).Union(BonsaiAll).Union(Qwen4All);
        LlamaAll = all.ToImmutableArray();
        VisionCapable = all.ToImmutableArray();
        ProfilesSet = all.ToImmutableArray();
    }
}
