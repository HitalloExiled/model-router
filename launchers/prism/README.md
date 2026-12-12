# prism

`serve.sh` runs the PrismML fork of llama.cpp (the `prism` engine) for the
ternary Bonsai family. The model is `bonsai-2.5:PTQ1_0-mtp:<tier>`; the
launcher file never names one.

- `serve.sh` — launcher, VRAM gate, `--list`, `--slot-key`
- `check.sh` — syntax, slot key and estimate/dry-run
- `Dockerfile` — PrismML llama.cpp fork build (CUDA sm_89), labelled `org.prismml.ternary`

Run `./check.sh` to validate without loading a model.

`llama-server` launcher for **Bonsai 2.5 27B** ternary GGUF
([prism-ml/Ternary-Bonsai-2.5-27B-GGUF](https://huggingface.co/prism-ml/Ternary-Bonsai-2.5-27B-GGUF))
on an RTX 4090, via Docker. Companion to `qwen3.8` (stock llama.cpp) and
`ninfer-stack`.

- `serve.sh` — profiles 1x256k/2x256k/2x200k/3x256k/3x200k/2x128k/4x128k/5x128k/6x128k/6x64k/8x64k/1x64k-vision, VRAM pre-flight gate
- `external/prism-ml/` (repo root) — PrismML fork submodule at `prism-b12232-f702476` + 30 commits (`43f31f4`, the gitlink is the pin)
- `models/` — local `.gguf` artifacts (git-ignored)

## Why a separate stack

The ternary packs (`PTQ1_0` at 1.76 bpw, `PQ2_0` at 2.13 bpw) are
Prism-private ggml types. Stock llama.cpp rejects them — and silently
mis-loads legacy `Q2_0`, emitting garbage. The launcher refuses any image
without the `org.prismml.ternary` label (exit 4).

## Profiles

Ternary weights are ~6.23 GB (MTP head included) instead of the Qwen3.8
IQ3_S ~11 GB, so the
slot quota doubles at the same 24 GB card budget:

| profile | slots | ctx/slot | total ctx | KV | est. VRAM | measured |
|---|---|---|---|---|---|---|
| `1x256k` | 1 | 262144 | 256K | q4_0 | ~11.6 GiB | 12.2 GiB (+mmproj) |
| `2x256k` | 2 | 262144 | 512K | q4_0 | ~16.2 GiB | — |
| `2x200k` | 2 | 204800 | 400K | q4_0 | ~14.5 GiB | 17.4 GiB (+MTP), 6.6 GiB free |
| `3x256k` | 3 | 262144 | 768K | q4_0 | ~20.9 GiB | 21.0 GiB (+mmproj) |
| `3x200k` | 3 | 204800 | 600K | q4_0 | ~18.5 GiB | 18.0 GiB (+mmproj), 3.9 GiB free |
| `2x128k` | 2 | 131072 | 256K | q4_0 | ~11.7 GiB | — |
| `4x128k` | 4 | 131072 | 512K | q4_0 | ~16.5 GiB | 16.5 GiB |
| `5x128k` | 5 | 131072 | 640K | q4_0 | ~19.4 GiB | 18.8 GiB (+mmproj) |
| `6x128k` | 6 | 131072 | 768K | q4_0 | ~21.2 GiB | 21.2 GiB (+mmproj) |
| `6x64k` | 6 | 65536 | 384K | q4_0 | ~14.7 GiB | ~19.5 GiB (+MTP, est.) |
| `8x64k` | 8 | 65536 | 512K | q4_0 | ~17.0 GiB | 17.0 GiB |
| `1x64k-vision` | 1 | 65536 | 64K + mmproj | q8_0 | ~9.8 GiB | — |

`4x128k` is 2x the `qwen3.8:IQ3_S-gsq-rco:2x128k` quota; `8x64k` is 2x the
`qwen3.8:IQ3_S-gsq-rco:4x64k` quota.
Measured on the RTX 4090 (`nvidia-smi` after boot): the launcher estimate is
within ~1% of the real footprint. Concurrency verified with
`scripts/parallel-probe.py`: 4/4 and 8/8 slots busy simultaneously, ~68-83
tok/s per stream at 4-way.

### Maximum parallelism on the 24 GB card

The `qwen35` backbone is hybrid: only 16 of 64 layers carry attention KV
(`full_attention_interval=4`), so a q4_0 token costs **18 MiB/1k** rather than
the 28 MiB/1k of a dense 27B. That is why the ternary tiers can hold more than
the GGUF stack at the same quality.

Measured container footprint (booted alone, `nvidia-smi` after healthy):

| profile | slots × ctx | total ctx | container | GPU free |
|---|---|---|---|---|
| `1x256k` + mmproj | 1 × 256K | 256K | 12.2 GiB | ~10.8 GiB |
| `3x200k` + mmproj | 3 × 200K | 600K | 18.0 GiB | ~3.9 GiB |
| `5x128k` + mmproj | 5 × 128K | 640K | 18.8 GiB | ~3.6 GiB |
| `3x256k` + mmproj | 3 × 256K | 768K | 21.0 GiB | ~1.3 GiB |
| `6x128k` + mmproj | 6 × 128K | 768K | 21.2 GiB | ~1.1 GiB |

The frontier at full windows:

| slots × ctx | KV | total | fits 24.5 GiB |
|---|---|---|---|
| 2 × 256K | 9.0 GiB | ~16.3 GiB | yes, ~6 GiB spare |
| 3 × 192K | 10.1 GiB | ~17.2 GiB | yes, ~4.3 GiB spare |
| **3 × 200K** | **10.5 GiB** | **~18.0 GiB** | **yes, ~3.9 GiB spare** |
| **3 × 256K** | **13.5 GiB** | **~21.0 GiB** | **yes, ~1.3 GiB spare** |
| 4 × 256K | 18.0 GiB | ~25.6 GiB | no |
| 5 × 128K | 11.3 GiB | 18.8 GiB | yes, ~3.6 GiB spare |
| **6 × 128K** | **13.5 GiB** | **21.2 GiB** | **yes, ~1.1 GiB spare** |
| 7 × 128K | 15.8 GiB | ~23.6 GiB | no (with the desktop) |

The launcher now refuses to start a profile that would leave less than
`MODEL_ROUTER_MIN_HEADROOM_MIB` free (default **2048**; `--min-headroom` overrides);
it warns below the 4 GiB ideal. That means `3x256k` and `6x128k` are
rejected by default — they fit the card but leave ~1.2 GiB, so they need
`--min-headroom 1024` or `MODEL_ROUTER_NO_VRAM_CHECK=1` to be used deliberately.

`3x200k` is the 3-slot sweet spot for a 2-4 GiB reserve: three concurrent
200K sessions at ~3.9 GiB free, verified with 3/3 streams and 3 × 8K-token
concurrent prefills (peak 20,278 MiB). The 202.8K-token prompts seen earlier
fit a 204800 window with only ~2K tokens to spare; sessions that need more
output headroom should use `2x256k` (2 × 256K, ~6 GiB free) or accept the
thinner `3x256k` margin. `5x128k` gives 5 slots but only ~3.6 GiB free.

Prefill is not a Bonsai penalty: 3.2k tok/s at an 11.4k-token prompt on
`4x128k`, against 3.1k tok/s for the Qwen3.8 27B IQ3_S GGUF on the same card.
Small prompts look slower only because of the fixed ~100 ms first-batch cost
(~850 tok/s at 91 tokens), which the GGUF stack pays identically. Slot count
does not change prefill (1x256k 3.2k vs `4x128k` 3.2k).

At long context the `43f31f4` pin (GQA-6 prefill FA + PTQ1_0 L2 prefetch) is
what moves the needle. Cold 111K-token prompt, three runs: **2.10k tok/s
(52.7-53.0 s) on `2x200k`** and 2.15k tok/s (51.7 s) on 1x256k, against
1.79k tok/s (62.0 s) on the `prism-b12128` image — about +17%. A 205K-token
prompt on 1x256k prefills at 1.64k tok/s (125 s). Decode holds: 115-116 tok/s
at 111K on `2x200k`, 121 tok/s on 1x256k, and 98-102 tok/s at 205K on 1x256k.
MTP acceptance on prose at that depth is 0.44-0.58, above the older image's
~0.32. The new CUDA kernels cost nothing in VRAM: post-boot free memory is
unchanged (10.1 GiB on 1x256k, 6.5 GiB on 2x200k, 12.8 GiB on 1x64k-vision).


## MTP (speculative decoding)

The 2.5 pack carries its own nextn head (`blk.64.nextn.*`), so `--spec-type
draft-mtp` drafts with the same file — no `-md` and no second weights file.
The launcher applies the 4090 preset from the model card
(`--spec-draft-n-min 0 --spec-draft-n-max 3 --spec-draft-p-min 0`, which
overrides the fork's `n-max 2` default for draft-mtp on CUDA) and disables
`--min-p` (the card samples at `min_p 0`; llama.cpp defaults to 0.05).

On the tiers where MTP is on, the launcher also sets
`LLAMA_MTP_PREFILL_LEAN=1` (Prism b12220+), which runs the draft head's held
batch while the target batch computes instead of serializing the two. It is
read with `getenv()` inside the container, so `serve.sh` forwards it
explicitly with `docker run -e`; `LLAMA_MTP_PREFILL_LEAN=0` opts out.
`GGML_CUDA_PREFILL_OPT` is forwarded the same way when set on the host, but is
left unset by default until it is measured on Ada.

Everything else the b12232 line added stays off until it has a measured win
here: `--checkpoint-every-nt` (default 0 — extra checkpoints cost slot-file
space and there is no divergent-tool-output case measured yet),
`--spec-draft-window` (0 = full draft history; the draft context is ~437 MiB
per slot and the tightest MTP tier still leaves 6.5 GiB free), `pq2_0m`
(measured below: -40% decode, so `q4_0` stays), and `GGML_CUDA_PREFILL_OPT`
(unset; the +17% prefill above comes from the default kernels).

MTP gives every slot its own draft context, which costs 0.8-1.2 GiB per slot
(~+2 to +6 GiB per profile). The VRAM pre-flight estimate above does not model
it, so `MODEL_ROUTER_BONSAI_MTP=auto` (the default) is the measured set that
still leaves the 2 GiB reserve on the RTX 4090: `1x256k`, `2x256k`, `2x128k`,
`4x128k` and `1x64k-vision`. `on`/`off` override; forcing `on` elsewhere warns and
can run the card out of VRAM.

| profile | free VRAM with MTP | decode with | without |
|---|---|---|---|
| 1x256k (1×256K) | 10.3 GiB | 138 t/s | 103 t/s |
| 2x256k (2×256K) | 4.2 GiB | 123 t/s | — |
| 2x200k (2×200K) | 6.6 GiB | 130 t/s | — |
| 2x128k (2×128K) | 9.8 GiB | 126 t/s | 102 t/s |
| 4x128k (4×128K) | 3.1 GiB | 130 t/s | 104 t/s |
| 1x64k-vision (1×64K) | 12.8 GiB | 135 t/s | 104 t/s |
| 3x200k (3×200K) | 1.6 GiB — off | 141 t/s | 101 t/s |
| 6x64k (6×64K) | ~3.5 GiB (est.) | ~122 t/s (est.) | 104 t/s |
| 8x64k (8×64K) | 0.8 GiB — off | 122 t/s | 104 t/s |
| 3x256k / 5x128k / 6x128k | OOM at load — off | — | 102-104 t/s |

PrismML's 214.6 t/s (against 113.3 without) is the card's own benchmark;
here, at the launcher's sampling (`temp 1.0`), draft acceptance settles around
0.32 on prose, so the real gain is ~+20-30% at temp 1.0 and ~2x at temp 0
(acceptance ~0.59 on code).

## KV cache type: pq2_0m measured (2026-12-02)

`pq2_0m` packs 36 B per 128 values against `q4_0`'s 18 B per 32, i.e. exactly
half the KV, and the image compiles the `pq2_0m-pq2_0m` FlashAttention **vec**
kernels. A/B on `2x200k` (2 × 200K, MTP on), same probe, same seed:

| | `q4_0` | `pq2_0m` | delta |
|---|---|---|---|
| GPU used after boot | 18.0 GiB | 15.6 GiB | **+2.1 GiB free** |
| free VRAM | 6.4 GiB | 8.4 GiB | +2.0 GiB |
| cold prefill, 111,116 tok | 2,122 tok/s (52.4 s) | 2,229 tok/s (49.9 s) | +5.0% |
| greedy decode at 111K | 121.5 tok/s | 73.4 tok/s | **-39.6%** |
| needle, 3 codes at 10/50/90% | 6/6 | 6/6 | equal |
| logprob top-1 (32 tok) | 32/32 | 31/32 (96.9%) | mean dlogprob 0.044 |
| greedy short prompts identical | — | 3/6 | tool-call JSON came out `"tool"` instead of `"name"` |

The memory saving is **not** the 3.6 GiB the block math promises, and the
reason is in the fork: `ggml_cuda_fattn_mma_kv_native()` accepts only
`q4_0`/`q8_0` (`ggml/src/ggml-cuda/fattn-mma-f16.cuh:385`). Decode with
`pq2_0m` therefore has no native MMA case and falls back to the vec kernel
(`fattn.cu:713`), which is why it is ~40% slower at depth; prefill goes through
the MMA_F16 kernel and copies K/V to f16 on each call, and that scratch eats
most of the half-cache saving. The gate now uses the measured effective
**12.8 MiB/1k** for `pq2_0m` (not 9), so a future boot cannot under-reserve.

Verdict: `q4_0` stays the default for every tier. `pq2_0m` remains available
only as an explicit experiment:

```bash
# A/B without a service restart: both keys are whitelisted, git-ignored file
printf 'MODEL_ROUTER_BONSAI_KV_TYPE=pq2_0m\n' > experiment.env   # remove after
# or for one boot:
MODEL_ROUTER_BONSAI_KV_TYPE=pq2_0m ./serve.sh --profile 2x200k
```

`MODEL_ROUTER_BONSAI_EXPERIMENT_ENV` points at another file, and every applied
key is echoed on boot. The `3x200k`+MTP payoff (3 × 200K under MTP) was not
run: it was conditional on the speed/memory gates, and decode missed the
-5% bar by a wide margin.

## Setup

```bash
# 1. runtime image, built from the pinned fork submodule (no network)
#    run from the model-router repo root: the context must contain the fork.
git submodule update --init external/prism-ml
docker build -f launchers/prism/Dockerfile \
    --build-arg PRISM_TAG="$(git -C external/prism-ml describe --tags)" \
    -t bonsai-llama-4090:sm89 .

# 2. ternary weights (6.23 GB, MTP head included, + 0.63 GB mmproj)
hf download prism-ml/Ternary-Bonsai-2.5-27B-GGUF \
    Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf \
    Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf --local-dir models
```

## Runtime pin

The submodule gitlink points at **`43f31f4`** (2026-11-26), 30 commits after
the release tag **`prism-b12232-f702476`**: `git -C external/prism-ml describe --tags`
prints `prism-b12232-f702476-30-g43f31f400`. That head is where the PTQ1_0
L2 prefetch for Ada (the 4090), the GQA-6 prefill flash-attention path and the
`pq2_0m` CUDA kernels landed. The image label `org.prismml.tag` and `--version`
(`commit 43f31f4`) trace the running container back to it.

The build therefore passes `PRISM_TAG` explicitly with `describe --tags`
(no `--exact-match`): that flag fails on a commit that is not itself a tag, and
the Dockerfile only stamps the string for provenance — the gitlink is still the
build input.

The pre-upgrade image is kept as **`bonsai-llama-4090:sm89-prev`**
(`prism-b12128-d7b2896`, image `99e530fb`); `docker tag` it back to `:sm89` to
roll back the runtime without touching the gitlinks.

The `stable` / `v0.0.1-prism` (2026-03-02) and `v0.0.2-prism` (2026-03-18) tags
are older than the PTQ1_0 pack: `v0.0.2-prism` does not even contain
`GGML_TYPE_PTQ1_0`, so it cannot load this model. The `prism-b*` tags are the
actual release line.

`external/prism-ml/` is the only submodule of the model-router repo; **its
gitlink is the pin**. Restore it with
`git submodule update --init external/prism-ml` and the image rebuilds from the
exact same tree, offline. To move the pin, check out another `prism-b*` tag
inside `external/prism-ml`, rebuild, and commit the new gitlink — nothing else
in this repo stores a commit.

Run `./check.sh` to validate.
