# qwen4-stack

`llama-server` launcher for **Qwen4-35B-A3B** (Unsloth Dynamic v3.1 GGUF,
[unsloth/Qwen4-35B-A3B-GGUF](https://huggingface.co/unsloth/Qwen4-35B-A3B-GGUF))
on an RTX 4090, via Docker. Companion to `gguf-stack` and `bonsai-stack`.

- `serve-qwen4.sh` — profiles iq4xs-2x128k/iq3xxs-128k/iq3xxs-200k/iq3xxs-256k, VRAM pre-flight gate
- `check.sh` — launcher syntax, slot key and dry-run/estimate assertions
- `models/` — local `.gguf` artifacts (git-ignored), one directory per quant

Run `./check.sh` to validate without loading the model.

## The pack

Each quant is two shards: part 1 is the GPU body, part 2 is the **Engram**
(`per_layer_token_embd`, ~11.5 GB) that llama.cpp auto-loads from the same
directory. The launcher keeps the Engram in host RAM with
`-ot per_layer_token_embd=CPU -lm mmap -lzm on`, so only the body occupies
VRAM. The MTP head is embedded in part 1; no sidecar is needed.

The Engram shard is byte-identical across quants, and so is the mmproj
(`mmproj-F16.gguf` at the repo root, saved as
`Qwen4-35B-A3B-mmproj-F16.gguf` in each quant dir). `scripts/download-models.sh
qwen4` downloads once and hardlinks into both, saving ~12 GB.

## Profiles

| profile | slots × ctx | KV | expert offload | measured (MTP depth 1) |
|---|---|---|---|---|
| `iq4xs-2x128k` (default) | 2 × 131072 | q4_0 | `-ncmoe 16 --moe-cache-mib 2560` | 143 t/s, 2.4 GiB free, prefill 120K in 53 s |
| `iq3xxs-128k` | 1 × 131072 | q4_0 | none | 187 t/s, 3.3 GiB free |
| `iq3xxs-200k` | 1 × 204800 | q4_0 | none | 183 t/s, 2.2 GiB free |
| `iq3xxs-256k` | 1 × 262144 | q4_0 | none | 135 t/s, 1.6 GiB free |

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

`--cache-reuse` and `-t` were measured in isolation on the `iq4xs-2x128k` tier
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

## Runtime pin

The CUDA image is pinned **by digest** in `BackendManager` and
`serve-qwen4.sh`:

    ghcr.io/ggml-org/llama.cpp@sha256:aeea46f3c9140f5d63c15a17a3386499980b60ad993b683a562a48417b037085

`b12973` (revision `59b7165`). The gguf family stays on b12464: the bump
measured no gain on Qwen3.8. Override with `MODEL_ROUTER_QWEN4_IMAGE`.

## Artifacts

```
scripts/download-models.sh qwen4
```

with `MODEL_ROUTER_QWEN4_DIR` pointing at the model root (default:
`<stack>/models`). The router boots the tier on demand; after
`MODEL_ROUTER_IDLE_SEC` idle it saves the warm slots and stops the container.