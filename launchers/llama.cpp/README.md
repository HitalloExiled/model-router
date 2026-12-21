# llama.cpp

`serve.sh` runs the stock llama.cpp CUDA images for every family this engine
serves. The model is `<family>:<variant>:<tier>`, so the launcher file never
names one.

- `serve.sh` — launcher (qwen3.8, qwen4, muse-glimmer), VRAM gate, `--list`, `--slot-key`
- `check.sh` — syntax, profile/tier parsing, slot key and estimate/dry-run

Run `./check.sh` to validate without loading a model.

## qwen3.8

`llama-server` launcher for Qwen3.8-27B GSQ/RCO GGUF on RTX 4090 via Docker.

- `serve.sh` — profiles 1x64k/1x96k/1x200k/1x256k/2x96k/2x128k/4x64k/1x64k-vision, VRAM pre-flight gate
- `models/` — local `.gguf` artifacts (git-ignored)

Run `./check.sh` to validate.

## qwen3.8 engine history

The engine uses one pinned image for every family, described under the
[Runtime pin](#runtime-pin) below: `b13537` (revision `3e09b633`), named once
in `BackendManager` and `serve.sh`.

Rollback: `ghcr.io/ggml-org/llama.cpp:server-cuda-b12973` via
`MODEL_ROUTER_LLAMACPP_IMAGE` (and `b12375` before that).

A/B 2026-11-20 (b12464 vs b12375), same model/prompt, 3 runs per profile for 1x200k:
prefill 2461.8 → 2431.6 t/s (-1.2%), decode 89.1 → 88.5 (-0.7%), MTP 112/71 and
VRAM unchanged. Across 1x256k/2x96k/4x64k/1x64k-vision the deltas stayed within run-to-run
noise; slot save/restore 200/200 (cache_n 3,862), tool call and vision pass.
b12464 brings the jinja rendering cut (#32023), `server_slot_sched` refactor
(#32154), kv-cells removal scan (#32380), CUDA cooperative softmax (#28982) and
connection reuse after streaming (#30492).

### Evaluated and rejected: b12679 (2026-11-24)

b12679 (revision `af5c5834`) carried the recurrent-state fixes #31913 (sticky
NaN), #32434 (slot_sched for LoRA/recurrent) and #32137 (k-pool layout prefix),
plus ~200 commits. A/B against b12464 (1x200k, `mtp_n=3`, ~4.8K-token prompt
+ 128-token decode, 3 runs per boot, 2 boots per image) showed **no real gain**:
prefill 2566.6 → 2423.8 t/s (**-5.6%**), decode 85.8 → 84.0 (-2.1%, noise),
slot save/restore 4915/4915 vs 4914/4914, tool call and vision at parity. The
three fixes are latent (never observed in our traffic), so the bump is deferred
until a release brings a measurable win or one of those failure modes shows up.

## MTP draft depth

`1x64k` and `1x200k` share `mtp_n` (top of `serve.sh`). It is 3 as of
2026-11-20. The sweep below picked the depth (1x200k, 3 runs per depth,
sequential):

| n | decode t/s | vs n=2 | draft acceptance | VRAM |
|---|---|---|---|---|
| 1 | 77.6 | -11.8% | 76.4% | 19.4 GiB |
| 2 | 88.0 | — | 63.4% | 19.8 GiB |
| 3 | **92.1** | **+4.1%** | 57.1% | 19.9 GiB |
| 4 | 93.7 | +6.5% | 48.0% | 20.0 GiB |

n=4 gains only 1.7% over n=3 while acceptance drops 9 points and it costs
~100 MiB more, so the extra depth is paying for drafts that get rejected.

Decode drifts ±3% run to run, so the number to trust is the interleaved A/B
(n=2, n=3, n=2, n=3, ...), which also removes thermal/session drift:

| profile | n=2 | n=3 | paired delta | VRAM |
|---|---|---|---|---|
| 1x200k (200K) | 89.4 t/s | 96.0 t/s | **+6.7%** (+6.7/+8.0/+5.8 per cycle) | 19.95 → 20.06 GiB |
| 1x64k (64K) | 85.6 t/s | 94.5 t/s | **+10.4%** | 16.5 → 16.6 GiB |

Acceptance stays deterministic (140 drafts / 80 accepted on 1x200k, 112/71
at n=2); only wall-clock decode moves.

Rollback without editing the script: `-- --spec-draft-n-max 2` (extra args are
forwarded verbatim to llama-server).

Greedy output is deterministic *per depth* (5 runs: n=2 byte-identical, n=3
byte-identical) but flips between depths at near-ties: the first divergence
here is `n <= 1` vs `n == 0`, with a top-1/top-2 margin of 0.10-0.13 nats.
Different draft depth means different verification batch shapes, so the
reduction order changes and greedy argmax can flip. Both texts are valid; this
is not draft-token leakage.

## Prompt cache and the tool list

The server matches the cached prefix head-first, so the exact `tools` array is
part of the head. Measured on 1x200k with a 5-tool list:

| request | prompt_n | cache_n | prefill |
|---|---|---|---|
| same order, growing history | 453-494 | 490 → 1390 | ~360 ms |
| tools reversed | 2292 | 0 | 1035 ms |
| reversed again | 4 | 2288 | 81 ms |
| back to the original order | 453 | 1839 | 335 ms |

A reordered list costs one full re-prefill; repeating either order reuses.
The router forwards the body verbatim and does **not** canonicalize the array:
clients today send a stable order, and sorting would change what the model
sees for a case that has not been observed in real traffic. If a client is
seen shuffling tools mid-session, sort the list by name at the relay.

## qwen4

`llama-server` launcher for **Qwen4-35B-A3B** (Unsloth Dynamic v3.1 GGUF,
[unsloth/Qwen4-35B-A3B-GGUF](https://huggingface.co/unsloth/Qwen4-35B-A3B-GGUF),
plus the opt-in ISTA-DASLab GSQ-RCO quant) on an RTX 4090, via Docker.

- `--profile qwen4:<variant>:<tier>` (variants `UD-IQ4_XS`, `UD-IQ3_XXS`, `GSQ-RCO-IQ3_XXS`), VRAM pre-flight gate
- `check.sh` — launcher syntax, slot key and dry-run/estimate assertions
- `models/` layout under `MODEL_ROUTER_MODELS_DIR/Qwen4-35B-A3B/`, one directory per quant

Run `./check.sh` to validate without loading the model.

## The pack

Each Unsloth quant is two shards: part 1 is the GPU body, part 2 is the
**Engram** (`per_layer_token_embd`, ~11.5 GB) that llama.cpp auto-loads from
the same directory. The launcher keeps the Engram in host RAM with
`-ot per_layer_token_embd=CPU -lm mmap -lzm on`, so only the body occupies
VRAM. The MTP head is embedded in part 1; no sidecar is needed.

The GSQ quant uses the same two-shard shape, but its part 2 is a symlink into
`ngram/` that selects the Engram table (`-Q8_0.gguf` 21.8 GB or `-BF16.gguf`
41 GB); the symlink is the switch, and `--slot-key` resolves it (`stat -L`) so
a dump from one table is never restored onto the other.

The Engram shard is byte-identical across quants, and so is the mmproj
(`mmproj-F16.gguf` at the repo root, saved as
`Qwen4-35B-A3B-mmproj-F16.gguf` in each quant dir). `scripts/download-models.sh
qwen4` downloads once and hardlinks into both, saving ~12 GB.

## Profiles

| model id | slots × ctx | KV | expert offload | measured (MTP depth 1) |
|---|---|---|---|---|
| `qwen4:UD-IQ4_XS:2x128k` (default) | 2 × 131072 | q4_0 | `-ncmoe 16 --moe-cache-mib 2560` | 143 t/s, 2.4 GiB free, prefill 120K in 53 s |
| `qwen4:UD-IQ3_XXS:1x128k` | 1 × 131072 | q4_0 | none | 187 t/s, 3.3 GiB free |
| `qwen4:UD-IQ3_XXS:1x200k` | 1 × 204800 | q4_0 | none | 183 t/s, 2.2 GiB free |
| `qwen4:UD-IQ3_XXS:1x256k` | 1 × 262144 | q4_0 | none | 135 t/s, 1.6 GiB free |
| `qwen4:GSQ-RCO-IQ3_XXS:1x256k` (opt-in) | 1 × 262144 | q4_0 | none | 19.3 GiB used / ~4.7 GiB free, 80 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:1x384k` (opt-in) | 1 × 393216 | q4_0 | none | 21.3 GiB used / ~2.9 GiB free, 62 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:1x512k` (opt-in) | 1 × 524288 | q4_0 | none | 23.3 GiB used / 0.87 GiB free, 51 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:2x128k` (opt-in) | 2 × 131072 | q4_0 | none | 19.2 GiB used / ~4.9 GiB free, 110 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:2x192k` (opt-in) | 2 × 196608 | q4_0 | none | 21.0 GiB used / ~3.1 GiB free, 88 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:2x256k` (opt-in) | 2 × 262144 | q4_0 | none | 23.9 GiB used / ~0.26 GiB free, 132 t/s short decode |
| `qwen4:GSQ-RCO-IQ3_XXS:3x128k` (opt-in) | 3 × 131072 | q4_0 | none | 20.9 GiB used / ~3.1 GiB free, 121.8 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:4x128k` (opt-in) | 4 × 131072 | q4_0 | none | 22.6 GiB used / ~1.4 GiB free, 118 t/s |

Every GSQ split up to 524,288 total KV tokens is exposed; `5x128k` and
`4x160k` (655,360) fail to allocate compute buffers at load and are not tiers.

The only accepted id is `<family>:<variant>:<tier>`, with tier `<slots>x<window>k`.
The old bare names (`iq4xs-2x128k`, `gsq-iq3xxs-2x128k`, `gsq-quad128`,
`iq3xxs-128k/200k/256k`) were removed: the launcher exits 1 on one, and the
router sends an unknown id to the `qwen3.8:IQ3_S-gsq-rco:1x96k` fallback.

Long-context decode is lower than the short-prompt figure: IQ4_XS 2×128K
decodes ~84 t/s after a 120K prefill.

Offload rule (measured 2026-12-05): `-ncmoe` is used only where it buys slots
or context. IQ4_XS at 2×128K needs it: without offload a single 128K slot
leaves 116 MiB and dies during a 120K prefill, and 200K does not boot. The
IQ3_XXS tiers fit without it, so every expert stays on the GPU and decode is
not taxed. `-ncmoe 16` moves ~6.5 GiB of experts to the CPU and the 2.5 GiB
moe cache keeps the hot slices resident, costing ~25% decode; MTP depth 2 made
that tier slower (117 vs 144 t/s) and was rejected.

## Not adopted (measured 2026-12-07)

`--cache-reuse` and `-t` were measured in isolation on the
`qwen4:UD-IQ4_XS:2x128k` tier
(backend idle, bench-only slot dir, 93,450-token prompt, 3+3 runs per config,
strict medians). Neither is adopted: the launch line is unchanged.

`--cache-reuse` is rejected. The server logs
`cache_reuse is not supported by this context, it will be disabled`; Qwen4 is
hybrid recurrent (`qwen4exp.attention.recurrent_layers =
[True,True,True,False,True]`), so the KV cannot be truncated mid-prompt. A
mutated head or middle line still reprocesses all 93,437 tokens; only a growing
tail reuses (append: 92,934 cached, 548 processed, 0.5 s).

Tuning `-t` is a tie, so the llama.cpp default stays (`n_threads = 8`). Prefill
of ~93K tokens plus a 256-token forced decode (`ignore_eos`, no early stop), 6
runs at the default and 9 at `-t 24 --threads-batch 8` (every boot warms up
slow, so run 1 is dropped by using medians over all runs):

| config | prefill t/s (median) | decode t/s (median) | VRAM used |
|---|---|---|---|
| default `-t 8` | 2153 | 89.7 | 20,773 MiB |
| `-t 24 --threads-batch 8` | 2097 | 91.6 | 20,825 MiB |

That is -2.6% prefill / +2.2% decode, inside the ±3% noise band and far from
the 5% gate; `-t 16` and `-t 32` were no better. The apparent +20% decode seen
with short answers disappears once generation is forced to a fixed 256 tokens
(short completions inflate `predicted_per_second`). One of nine `-t 24` runs
refused the needle prompt; under the "any answer corruption rejects the flag"
rule that is a second, independent reason to leave the default.

Re-measure with `probes/cache-reuse.cs` (`E2E_SHIFT=none`, `E2E_IGNORE_EOS=1`,
`E2E_LINES=4500`) after any llama.cpp bump or geometry change.

`--estimate` discounts the offloaded experts and adds the moe cache.
`--slot-key` prints the boot-geometry identity (weights, Engram size, slots,
ctx/slot, KV, FA, kv-unified, MTP, mmproj, build, CPU-Engram layout and
offload); the router names dumps `<key>-slotN.bin` under
`MODEL_ROUTER_SLOT_CACHE_DIR` and restores only a matching key.

## GSQ-RCO IQ3_XXS, opt-in (measured 2026-12-08)

`GSQ-RCO-IQ3_XXS:2x128k` runs the
[ISTA-DASLab/Qwen4-35B-A3B-GSQ-RCO-GGUF](https://huggingface.co/ISTA-DASLab/Qwen4-35B-A3B-GSQ-RCO-GGUF)
quant: 15.54 GB body, no expert offload, MTP depth 1. At 2×128K it uses
19.1–19.3 GiB and leaves ~4.8 GiB free; 3×128K also boots (20.9–21.0 GiB,
3.1 GiB free, 121.8 t/s short decode). Throughput vs `UD-IQ4_XS:2x128k` at 93K and
~118K: prefill 5.0–5.2K vs 2.1K t/s (+127–147%) and decode 110–112 vs 84–88
t/s (+25–34%).

Quality (`probes/quality-suite.cs`, 338 items: 240 generated, 60 MMLU, 10 code
tasks executed against their tests, 28 benign token prompts; paired per item,
temp 0). `off` is the 310-item battery, `low` the 64-item production subset,
`ppl` the fixed corpus at `-c 2048 --chunks 8`:

| arm | off (310) | low (64) | ppl |
|---|---|---|---|
| `UD-IQ4_XS:2x128k` | 271 (87.4%) | 60/64 | 3.1071 ± 0.0719 |
| GSQ Q8_0 | 258 (83.2%) | 61/64 | 3.1184 ± 0.0719 |
| GSQ BF16 | 261 (84.2%) | 62/64 | 3.1175 ± 0.0719 |
| Qwen3.8 2x128k (reference) | 257 (82.9%) | 63/64 | — |

With thinking off, GSQ Q8_0 is −4.2 pp vs IQ4_XS (paired 95% CI −8.1…−0.6) and
BF16 −3.2 pp (−6.8…+0.3); at `low`, the router default for this family, it is a
tie. The benign token prompts separate the modes sharply: at `off` the GSQ
refuses or denies most of them (Q8_0 18/20 short, BF16 20/20; IQ4_XS 16/20),
while at `low` every Qwen4 arm delivers 16/20 and Qwen3.8 delivers 28/28.

Not adopted as the default: the pre-registered `off` non-inferiority gate
(−3 pp) is missed, and the `low` win sits inside a 64-item subset. The profile
stays opt-in; because the smaller body needs no offload, promoting it is a
one-line default change once real-session use confirms the tie. The Engram is
**Q8_0**: ppl and both batteries are within noise (0.03% ppl) and it halves
the download and the host-RAM footprint; BF16 is kept as a spare.

Caveats: the battery bypasses the router (no system prompt, no few-shot style;
identical prompts for every arm), the `low` subset is 64 items, and the 8 long
benign prompts are the only long-context refusal probe.

### Context/slot ceiling (measured 2026-12-08)

The binding constraint is total KV tokens, not the slot count: 524,288 q4_0
tokens fit, 655,360 do not. Measured on the 4090 with the desktop running, MTP
depth 1, one needle probe (`probes/kv-quality.cs`) at ~96–99% of the per-slot
window:

| geometry | total ctx | used / free | prefill | decode | needle |
|---|---|---|---|---|---|
| 2 × 131072 | 262,144 | 19.2 GiB / ~4.9 | ~5.1K t/s (93K) | 110–112 t/s (93–118K) | — |
| 3 × 131072 | 393,216 | 20.9 GiB / ~3.1 | — | 122 t/s short | — |
| **4 × 131072** | **524,288** | **22.6 GiB / ~1.4** | **4,932 t/s (126K)** | **118 t/s (126K)** | **2/2** |
| 2 × 196608 | 393,216 | 21.0 GiB / ~3.1 | 4,627 t/s (195K) | 88 t/s (195K) | 2/2 |
| 1 × 262144 | 262,144 | 19.4 GiB / ~4.7 | 4,299 t/s (252K) | 80 t/s (252K) | 2/2 |
| 1 × 393216 | 393,216 | 21.4 GiB / ~2.7 | 3,775 t/s (390K) | 62 t/s (390K) | 2/2 |
| 1 × 524288 | 524,288 | 23.4 GiB / ~0.7 | 3,356 t/s (518K) | 51 t/s (518K) | 2/2 |
| 5 × 131072 / 4 × 163840 | 655,360 | — | fails at model load (`cudaMalloc` ~627 MiB) | | |

Decode on the needle prompt (greedy, high MTP acceptance) was 118 t/s at 126K
in the 4-slot geometry; the lower figures are the fox-list prompt, whose
acceptance is worse. The ceiling is the same for any split of 524,288 tokens.
The per-slot context can go to 512K, but it costs the other slots: it is the
same total KV, with bigger compute buffers (23.4 GiB used, 0.7 GiB free).

Four-slot save/restore works: each dump is keyed by the geometry, restore takes
0.06–0.08 s per slot, and a continuation after restore evaluated only 4 tokens
(the restored prefix was in the cache). With a bench slot dir, 4 × ~235 MiB for
a 3.7K-token context, because the dump carries the fixed recurrent state.

The pre-flight estimate is recalibrated from these points: q4_0 KV costs
14 MiB/1k (was 20) and the overhead is 1024 MiB (was 1536). 4×128K now passes
(23,010 MiB + 512 reserve < 24,564 total) and 5×128K is refused (24,802 >
24,564). The same envelope reproduces every measured geometry within 1 GiB.

## muse-glimmer

**Muse Glimmer 1.5 30B** (Meta, Apache 2.0, dense multimodal
text/image/video→text) from
[unsloth/Muse-Glimmer-1.5-30B-GGUF](https://huggingface.co/unsloth/Muse-Glimmer-1.5-30B-GGUF).
It is the first family where vision is not an optional upgrade: every tier
loads the `mmproj-Q4_K_M` encoder (image **and** video), and there is no
text-only tier.

- `--profile muse-glimmer:<variant>:<tier>` (variant `UD-Q4_K_XL`)
- Weights `UD-Q4_K_XL` (14.6 GiB) + `mmproj Q4_K_M` (1.6 GiB) + the dflash2
  drafter (`dflash-…-Q4_K_M`, 1.75 GiB file, ~2.6 GiB resident) on the general
  tier only.
- Port default `18096` (`MODEL_ROUTER_MUSE_PORT`).
- `--top-k 64` (the model card; the other families run `--top-k 20`).
- The drafter is a second GGUF beside the weights: `--spec-type draft-dflash2
  --spec-draft-n-max 15 -md <file> -ngld 999`.

| model id | slots × ctx | KV | drafter | measured |
|---|---|---|---|---|
| `muse-glimmer:UD-Q4_K_XL:1x256k` | 1 × 262144 | q4_0 | dflash2 n=15 | 20,413 MiB, 129 t/s decode |
| `muse-glimmer:UD-Q4_K_XL:2x128k` | 2 × 131072 | q4_0 | dflash2 n=15 | same KV pool as 1x256k, `--no-kv-unified` |
| `muse-glimmer:UD-Q4_K_XL:1x512k-video` | 1 × 524288 | q4_0 | none | 21,300 MiB, 48 t/s decode |

`2x128k` is the two-session geometry: the 262,144-token pool of `1x256k` is
split into two per-slot arenas, so the launcher emits `--no-kv-unified` (the
same branch qwen3.8 uses for `slots > 1`). Prompt sharing between slots is
off in that mode; each session keeps its own KV. A single 5-minute 720p clip
(~78k tokens) still fits a 128K slot, so it is also a video tier, but only
one clip per request.

Drafter: 256K goes from 47–48 t/s to 114–149 t/s (2.6–2.7×) for ~2.6 GiB.
The video tier drops it deliberately: the ViT prefill dominates and the 1.75
GiB buy headroom on a 24 GiB card with the desktop running. At 512K the
drafter would put the tier at ~23.0 GiB and it still measured no gain on the
video path. All three tiers share the weights file; the tier picks the
geometry.

### Media: image and video

The encoder is loaded for every Muse tier by default (`--mmproj off` opts
out). The router's lazy vision upgrade is unchanged; Muse just never starts
without it.

Video is read through libmtmd and **only a data URL (base64) is verified
here**. In this build (b13537):

- **1200 frames per clip maximum, sampled at 4 fps** (`--video-fps` default
  4.0): a 5-minute clip is 1200 frames; anything longer is subsampled, not
  made more expensive. `--video-fps` does change the sampling rate, but the
  1200-frame cap still bounds the cost.
- Cost is **~18.5 tokens/frame at 640×360 and ~65 at 720p** (resolution
  pooling), i.e. ~74 tokens per second of 640×360 video. The 256
  tokens/frame figure is a ceiling that is never reached.
- Practical budget: **5 min 720p ≈ 78k prompt tokens**, prefilled in ~119 s
  at ~746 t/s; **two 5-min 720p clips ≈ 156k tokens in ~248 s**. That is why
  the video tier is 512K: two clips plus screenshots and conversation.
- **No audio.** Muse 1.5 does not listen; an audio track is ignored.
- `--image-max-tokens` does **not** affect video (it only raises the image
  budget; images default to 1024 tokens each).
- A local path or `file://` **fails** in this build (`ffprobe failed for
  '<buffer>'`), and so does a relative name with `--media-path`; the server
  reads the file into a non-seekable buffer. Only a data URL (or a real HTTP
  URL) works. The launcher allows private/LAN URLs with
  `--media-allow-private-urls`; the container→host direction was not
  reachable on this machine (firewalld), so data URL is the tested path.
- Video + `reasoning_effort=xhigh` (the default) spends its whole budget
  thinking and can return empty content; send `low` for video requests.

The router itself is media-agnostic: `Media.Has` already recognises
`video_url`/`input_video` and turns the mmproj on for the same tier. OpenCode
2.6.4 will not attach video to this provider (it requires a `generate-content`
route and a `video` capability it never discovers), so video is exercised
through the API, not the harness.

## Runtime pin

The CUDA image is pinned **by digest** in `BackendManager` and
`serve.sh`, one image for the whole engine:

    ghcr.io/ggml-org/llama.cpp@sha256:d940224284b7cff401b03b7b66e322ab76afbccfb09107d1a13f8e256ddface3

`b13537` (revision `3e09b633`), the first build whose `libmtmd` knows
`muse-glimmer-1.5`. The 2026-12-20 A/B measured no qwen4/qwen3.8 regression
(decode +5%/+3%, prefill equal, VRAM equal or lower), so the engine shares it.
Per-build `server-cuda-bXXXX` tags stopped at `b12429`; the digest is what
freezes the build. Override with `MODEL_ROUTER_LLAMACPP_IMAGE`.

## Artifacts

```
scripts/download-models.sh qwen4
```

with `MODEL_ROUTER_MODELS_DIR` pointing at the base
(`$MODEL_ROUTER_MODELS_DIR/Qwen4-35B-A3B/<variant>`). The router boots the tier
on demand; after `MODEL_ROUTER_IDLE_SEC` idle it saves the warm slots and stops
the container.

Muse Glimmer has its own target:

```
scripts/download-models.sh muse   # 3 files, ~19.2 GB, into
                                  # Muse-Glimmer-1.5-30B/UD-Q4_K_XL/
```

All three files carry a size and SHA-256 in the script. The weights are shared
by all three tiers; the drafter is unused by `1x512k-video` but is downloaded
because the general tiers need it.

The opt-in GSQ quant is not in that script yet. From
`ISTA-DASLab/Qwen4-35B-A3B-GSQ-RCO-GGUF` fetch the body
(`Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf`) and the Engram table
(`ngram/Qwen4-35B-A3B-ngram-Q8_0.gguf`, or `-BF16.gguf`), then create the
second-shard symlink and hardlink the shared mmproj into the quant directory:

```
cd GSQ-RCO-IQ3_XXS
ln -s ngram/Qwen4-35B-A3B-ngram-Q8_0.gguf \
      Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00002-of-00002.gguf
ln -f ../UD-IQ4_XS/Qwen4-35B-A3B-mmproj-F16.gguf .
```