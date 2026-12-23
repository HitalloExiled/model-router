# model-router.net

.NET 11 AOT port of the model router. It listens on `:18090`
(`model-router.net.service`) and forwards to a single llama.cpp/Bonsai backend
on `:8080`, with model routing, the per-family effort policy, slot-cache
persistence and the prefill admission gate.

## Layout

```
Makefile
scripts/                 build/run/setup/download launchers
src/ModelRouter/         router (Program.cs + pure logic + BackendManager)
src/ModelRouter.Tests/   xUnit v3 unit tests
launchers/                <engine>/serve.sh + check.sh (llama.cpp, prism, strata)
external/prism-ml/       PrismML llama.cpp fork (only submodule; Bonsai runtime)
probes/                  .NET file-based apps (effort, cache-reuse, parallel,
                         prefill-bench, prefill-probe, slot-persist, e2e)
```

## Build / test / run

```
make build      # dotnet build (net11)
make test       # xUnit v3 unit tests
make analyze    # roslynator analyze on ModelRouter.slnx
make publish    # AOT single-file ELF (src/ModelRouter/bin/Release/net11.0/.../publish/model-router)
make setup      # install/refresh model-router.net.service (:18090)
make run        # foreground
make e2e        # streaming chat against :18090 (needs backend/GPU)
```

`DOTNET ?= /usr/lib64/dotnet/dotnet` (the .NET 11 SDK). Override with
`make DOTNET=...`. The Makefile exports `DOTNET_ROOT` derived from `DOTNET`:
`roslynator` discovers MSBuild through `DOTNET_ROOT`, and pointing it at an
older SDK (e.g. `~/.dotnet` with 10.0.203) makes every reference fail to
resolve, which surfaces as thousands of bogus CS0518/CS0103 diagnostics.
Use `make analyze`, or run
`DOTNET_ROOT=/usr/lib64/dotnet dotnet roslynator analyze ModelRouter.slnx`
directly.

## Environment

The service is configured by `scripts/setup-service.sh`. A single data root,
`MODEL_ROUTER_DIR`, holds everything persistent:

```
$MODEL_ROUTER_DIR/
  cache/slots/     warm KV dumps (safe to lose)
  data/logs/       backend-boot.log, slot-restore.log
  data/strata/     Strata engine data (pack, vision, key)
  models/          model weights
```

The checkout (this repo, with `launchers/`) is a separate concern: the unit sets
`MODEL_ROUTER_INSTALL_DIR` to it and runs the AOT binary from
`src/ModelRouter/bin/Release/net11.0/linux-x64/publish/`. A normal install
fills only `MODEL_ROUTER_DIR`; every subdirectory has an optional override
(`MODEL_ROUTER_{CACHE,DATA,MODELS,LOG,STRATA_DATA}_DIR`). Without `MODEL_ROUTER_DIR` the default is
`${XDG_DATA_HOME:-~/.local/share}/model-router`. The resolved layout is logged
once at startup and exposed by `/health` (`root`, `cache_dir`, `data_dir`,
`models_dir`, `slot_dir`, `strata_dir`). The only submodule is the PrismML
fork: `git submodule update --init external/prism-ml` before the first
`make setup` on a fresh clone.

Model artifacts are laid out by family and variant under `models/`:

```
$MODEL_ROUTER_DIR/models/
  Qwen3.8-27B/IQ3_S-gsq-rco/
  Bonsai-2.5-27B/PTQ1_0-mtp/
  Qwen4-35B-A3B/{UD-IQ4_XS,UD-IQ3_XXS,GSQ-RCO-IQ3_XXS}/
  Muse-Glimmer-1.5-30B/UD-Q4_K_XL/
```

The launchers derive `<FamilyDir>/<variant>` from the model id; there are no
per-stack model dirs anymore. The slot cache (warm KV state, several GB)
lives in `cache/slots` and is mounted into the backend at `/slot-cache`.

On a machine that keeps the data on another drive, put only the root in
`~/.config/environment.d/model-router.conf`; the systemd user manager injects
it into the service (no unit edit), after a `systemctl --user daemon-reload`:

```
MODEL_ROUTER_DIR=/path/to/model-router
```

`scripts/migrate-data-dir.sh --root /path/to/model-router --dry-run` shows a
migration from the old layout (`MODEL_ROUTER_MODELS_DIR` + slot cache under a
separate path); drop `--dry-run` to move the data and rewrite the config.
`--rollback` reverses it (moves `models`, `cache/slots` and `data/logs` back,
restores the backed-up `environment.d`, regenerates the unit and starts the
service).

There are no aliases or deprecation paths: the old per-family names
(`MODEL_ROUTER_{GGUF,BONSAI,QWEN4}_DIR`) and `MODEL_ROUTER_SLOT_DIR` are not
read. Only the single root and the overrides above exist.

A model id is always `<family>:<variant>:<tier>`, with `<variant>` the level-2
directory verbatim and `<tier>` the boot geometry as `<slots>x<window>k`
(minuscule `x`, window in 1024-token units, e.g. `1x96k`, `2x128k`, `4x64k`).
A tier that repeats the geometry of another one carries a suffix: `-vision`
for the qwen3.8 tier that loads the image encoder (`1x64k-vision`) and `-video`
for the Muse Glimmer tier tuned for video (`1x512k-video`). There is no alias
table: an unknown id falls back to `qwen3.8:IQ3_S-gsq-rco:1x96k` with a
warning, and the launchers reject anything but the canonical form.

Shells do not inherit `environment.d`, so the scripts read a gitignored `.env`
at the repo root when it exists (a symlink to that same file keeps a single
source) through `scripts/lib/env.sh`; `MODEL_ROUTER_ENV_FILE` overrides the
path and anything already exported wins.

## Environment variable reference

Every knob the project reads, with its default. Precedence is always: a value
already exported in the shell > `--flag` on the script > `environment.d`/`.env`
> the default below. Launchers also accept their own flags, which win over the
env (`launchers/<engine>/serve.sh --help`).

### Router process

| variable | default | meaning |
|---|---|---|
| `MODEL_ROUTER_PORT` | `18090` | router listen port |
| `MODEL_ROUTER_BACKEND_PORT` | `8080` | port of the native (llama.cpp/prism) backend |
| `MODEL_ROUTER_IDLE_SEC` | `21600` | idle seconds before the router unloads the backend |
| `MODEL_ROUTER_DRAIN_TIMEOUT` | `300` | seconds to drain in-flight streams before a tier swap; on timeout the request gets 503 and the resident tier stays |
| `MODEL_ROUTER_INFERENCE_ENGINE` | `llama.cpp` | `llama.cpp` or `strata` for the whole process; invalid value warns and stays on llama.cpp |
| `MODEL_ROUTER_MMPROJ_STICKY` | `1` | `0` stops keeping a vision boot sticky for the family |

### Paths and layout

| variable | default | meaning |
|---|---|---|
| `MODEL_ROUTER_DIR` | `${XDG_DATA_HOME:-~/.local/share}/model-router` | data root: `cache/`, `data/` and `models/` derive from it |
| `MODEL_ROUTER_CACHE_DIR` | `$DIR/cache` | derived state, safe to lose |
| `MODEL_ROUTER_DATA_DIR` | `$DIR/data` | durable state (logs, Strata pack/vision/key) |
| `MODEL_ROUTER_MODELS_DIR` | `$DIR/models` | weights; launchers append `<FamilyDir>/<variant>` |
| `MODEL_ROUTER_LOG_DIR` | `$DATA/logs` | `backend-boot.log`, `slot-restore.log` |
| `MODEL_ROUTER_STRATA_DATA_DIR` | `$DATA/strata` | Strata data root; the router passes it to the launcher |
| `MODEL_ROUTER_INSTALL_DIR` | checkout (walk up from the binary) | repo that owns `launchers/` |
| `MODEL_ROUTER_SLOT_CACHE_DIR` | `$DIR/cache/slots` | set by the router for the launcher; mounted at `/slot-cache` |
| `MODEL_ROUTER_ENV_FILE` | `<repo>/.env` | file `scripts/lib/env.sh` reads; the unit's `environment.d` file is the single source on this machine |
| `XDG_DATA_HOME` | — | fallback base for `MODEL_ROUTER_DIR` (absolute only) |

The old per-family names (`MODEL_ROUTER_{GGUF,BONSAI,QWEN4}_DIR`) and
`MODEL_ROUTER_SLOT_DIR` are not read; they only appear as source paths in
`scripts/migrate-data-dir.sh` (`--old-models`, `--old-slots`).

### Launchers and images

| variable | default | meaning |
|---|---|---|
| `MODEL_ROUTER_QWEN38_SERVE_SH` | `launchers/llama.cpp/serve.sh` | launcher for `qwen3.8:*` |
| `MODEL_ROUTER_QWEN4_SERVE_SH` | `launchers/llama.cpp/serve.sh` | launcher for `qwen4:*` |
| `MODEL_ROUTER_MUSE_SERVE_SH` | `launchers/llama.cpp/serve.sh` | launcher for `muse-glimmer:*` |
| `MODEL_ROUTER_BONSAI_SERVE_SH` | `launchers/prism/serve.sh` | launcher for `bonsai-*:*` |
| `MODEL_ROUTER_STRATA_SERVE_SH` | `launchers/strata/serve.sh` | launcher used when `engine=strata` |
| `MODEL_ROUTER_LLAMACPP_IMAGE` |  `ghcr.io/ggml-org/llama.cpp@sha256:d9402242…` | llama.cpp image (b13537), shared by qwen3.8, qwen4 and muse-glimmer |
| `MODEL_ROUTER_PRISM_IMAGE` | `prism:sm89` | local PrismML fork image for Bonsai |
| `MODEL_ROUTER_STRATA_IMAGE` | `ghcr.io/niko1221/strata:0.2.40-cuda13` | Strata engine image |

### Host memory guard and slot cache

| variable | default | meaning |
|---|---|---|
| `MODEL_ROUTER_MEM_WARN_MIB` | `8192` | `MemAvailable` target; below it the router refuses new work and unloads an idle backend |
| `MODEL_ROUTER_MEM_FLOOR_MIB` | `4096` | hard floor: never admissible below this |
| `MODEL_ROUTER_SLOT_PERSIST` | `1` | `0` disables warm-slot save/restore |
| `MODEL_ROUTER_SLOT_DISK_MIB` | `32768` | slot-cache cap; oldest dumps pruned after a successful save |
| `MODEL_ROUTER_SLOT_IO_TIMEOUT` | `300` | seconds per save/restore request |
| `MODEL_ROUTER_SLOT_SAVE_MIN` | `2048` | prompts below this many tokens are not worth a dump |

### Prefill admission gate

| variable | default | meaning |
|---|---|---|
| `MODEL_ROUTER_PREFILL_GATE` | `1` | enables the gate |
| `MODEL_ROUTER_PREFILL_GATE_ENFORCE` | `1` | `0` decides/logs but never waits |
| `MODEL_ROUTER_PREFILL_GATE_MIN` | `1024` | prompt tokens below which the gate is skipped |
| `MODEL_ROUTER_PREFILL_GATE_TIMEOUT` | `10` | max seconds waiting for a slot |
| `MODEL_ROUTER_PREFILL_GATE_POLL` | `0.5` | poll interval, seconds |
| `MODEL_ROUTER_PREFILL_GATE_COLD` | `0` | `1` gates cold boots too |
| `MODEL_ROUTER_PREFILL_GATE_COLD_MIN` | `8192` | cold prompts at/above this are gated when `COLD=1` |
| `MODEL_ROUTER_PREFILL_GATE_DIAG` | `1` | decision lines in the log |
| `MODEL_ROUTER_PREFILL_GATE_DIAG_VERBOSE` | `0` | per-poll detail |
| `MODEL_ROUTER_PREFILL_PREFIX_TTL` | `3600` | seconds a prompt-prefix hash is remembered |
| `MODEL_ROUTER_PREFILL_PREFIX_MAX` | `4096` | cap of remembered prefixes |

### Bonsai / Prism launcher

| variable | default | meaning |
|---|---|---|
| `MODEL_ROUTER_BONSAI_MTP` | `auto` | MTP speculative decoding: `auto`, `on`, `off` |
| `MODEL_ROUTER_BONSAI_KV_TYPE` | catalog per profile | KV type override (experiment): `q4_0`, `q8_0`, `pq2_0m` |
| `MODEL_ROUTER_BONSAI_EXPERIMENT_ENV` | `launchers/prism/experiment.env` | `KEY=VALUE` file with the two overrides above, for A/B runs without a service restart (git-ignored) |
| `MODEL_ROUTER_BONSAI_PORT` | `18091` | port when the launcher is run directly |
| `MODEL_ROUTER_MIN_HEADROOM_MIB` | `2048` | free VRAM the gate wants |
| `MODEL_ROUTER_NO_VRAM_CHECK` | `0` | `1` skips the advisory free-VRAM gate |
| `MODEL_ROUTER_MODELS_DIR` | `$MODEL_ROUTER_DIR/models` | as above |

### llama.cpp launcher

| variable | default | meaning |
|---|---|---|
| `MODEL_ROUTER_QWEN38_PORT` | `18090` | port for `qwen3.8` when run directly |
| `MODEL_ROUTER_QWEN4_PORT` | `18092` | port for `qwen4` when run directly |
| `MODEL_ROUTER_MUSE_PORT` | `18096` | port for `muse-glimmer` when run directly |
| `MODEL_ROUTER_MIN_HEADROOM_MIB` | `512` | free VRAM the gate wants |
| `MODEL_ROUTER_NO_VRAM_CHECK` | `0` | `1` skips the gate |
| `MODEL_ROUTER_SLOT_CACHE_DIR` | `$MODEL_ROUTER_DIR/cache/slots` | host dir bound to `/slot-cache` |

### Strata launcher

| variable | default | meaning |
|---|---|---|
| `MODEL_ROUTER_STRATA_SET` | `prefill=512 vram-reserve-mib=300` | engine `--set` overrides (`name=value`, repeatable); unknown names warn, not refuse |
| `MODEL_ROUTER_STRATA_VHEAD_BITPLANE` | `0` | `1` keeps the bit-plane LM head; `0` disables it (RTX 4090/sm_89 sampling-corruption workaround, upstream issue #10774) |
| `MODEL_ROUTER_STRATA_PLE_IO` | `auto` | PLE/n-gram table residency: `auto` (no flag: engine residency policy), `mmap` (page cache, reclaimable), `ram` (mlock the table), `direct` (disk reads). This install sets `mmap` in `environment.d` — see `launchers/strata/README.md` |
| `MODEL_ROUTER_STRATA_CACHE_MIB` | `ctx/64`, clamped `2048–8192` | RAM conversation-cache budget |
| `MODEL_ROUTER_STRATA_CACHE_FLOOR_MIB` | `8192` | RAM kept free; the engine refuses to park conversations below it |
| `MODEL_ROUTER_STRATA_MEMORY_GIB` | `38 + ceil(ctx/64k)` | container cgroup ceiling (backstop) |
| `MODEL_ROUTER_STRATA_MEMORY_SWAP_GIB` | same as memory | cgroup swap ceiling (no swap by default) |
| `MODEL_ROUTER_STRATA_FAST_BOOT` | `1` | `0` always goes through the image entrypoint |
| `MODEL_ROUTER_STRATA_MIN_FREE_MIB` | `16000` | advisory free-VRAM floor |
| `MODEL_ROUTER_STRATA_VRAM_STRICT` | `0` | `1` turns the VRAM gate into exit 3 |
| `MODEL_ROUTER_STRATA_PORT` | `18093` | port when run directly |
| `MODEL_ROUTER_NO_VRAM_CHECK` | `0` | `1` skips the free-VRAM gate |

A key set through `MODEL_ROUTER_STRATA_SET` wins over the individual knob that
derives it (`conversation-cache-mib`, `conversation-cache-min-free-mib`,
`ple-io`). `MODEL_ROUTER_STRATA_PLE_IO` defaults to `auto` (no flag: the
engine's residency policy); an install that needs the RAM back puts
`MODEL_ROUTER_STRATA_PLE_IO=mmap` in the environment file, as this machine
does.

### Scripts and probes

| variable | default | meaning |
|---|---|---|
| `MODEL_ROUTER_BIN` | `src/ModelRouter/bin/Release/net11.0/linux-x64/publish/model-router` | AOT binary `run-router.sh`/`setup.sh` exec |
| `MODEL_ROUTER_MAIN_DIR` | repo root | checkout `setup-service.sh` copies the unit's launchers from (e.g. a worktree) |
| `MODEL_ROUTER_URL` | `http://127.0.0.1:18090/v1` | router URL used by `scripts/probe-exclusive.sh` |
| `E2E_BASE`, `E2E_MODEL`, `E2E_RUNS`, `E2E_LINES`, `E2E_MAX_TOKENS`, `E2E_SAMPLES`, `E2E_SHIFT`, `E2E_IGNORE_EOS`, `E2E_OUT`, `E2E_TAG`, `E2E_BACKEND`, `E2E_SLOT`, `E2E_SLOT_FILE` | per probe | knobs of the file-based probes under `probes/` |
| `DOTNET_ROOT` | `/usr/lib64/dotnet` | set by `scripts/setup-service.sh`; `roslynator` needs it |
| `TMPDIR` | — | used by `scripts/setup.sh` for staging |

## Qwen4-35B-A3B tiers

`launchers/llama.cpp/serve.sh` boots the Unsloth UD quants and the opt-in
GSQ-RCO quant (plain stack). The 11.5 GB Engram shard stays in host RAM via
`-ot per_layer_token_embd=CPU -lm mmap -lzm on`; the MTP head is embedded in
the GGUF, so no sidecar is needed.

| catalog id | weights | slots × ctx | KV | expert offload | measured (MTP depth 1) |
|---|---|---|---|---|---|
| `qwen4:UD-IQ4_XS:2x128k` (default) | UD-IQ4_XS | 2 × 128K | q4_0 | `-ncmoe 16 --moe-cache-mib 2560` | 143 t/s, 2.4 GiB free, prefill 120K in 53 s |
| `qwen4:UD-IQ3_XXS:1x128k` | UD-IQ3_XXS | 1 × 128K | q4_0 | none | 187 t/s, 3.3 GiB free |
| `qwen4:UD-IQ3_XXS:1x200k` | UD-IQ3_XXS | 1 × 200K | q4_0 | none | 183 t/s, 2.2 GiB free |
| `qwen4:UD-IQ3_XXS:1x256k` | UD-IQ3_XXS | 1 × 256K | q4_0 | none | 135 t/s, 1.6 GiB free |
| `qwen4:GSQ-RCO-IQ3_XXS:1x256k` (opt-in) | GSQ-RCO IQ3_XXS | 1 × 256K | q4_0 | none | 19.3 GiB used / ~4.7 GiB free, 80 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:1x384k` (opt-in) | GSQ-RCO IQ3_XXS | 1 × 384K | q4_0 | none | 21.3 GiB used / ~2.9 GiB free, 62 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:1x512k` (opt-in) | GSQ-RCO IQ3_XXS | 1 × 512K | q4_0 | none | 23.3 GiB used / 0.87 GiB free, 51 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:2x128k` (opt-in) | GSQ-RCO IQ3_XXS | 2 × 128K | q4_0 | none | 19.2 GiB used / ~4.9 GiB free, 110 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:2x192k` (opt-in) | GSQ-RCO IQ3_XXS | 2 × 192K | q4_0 | none | 21.0 GiB used / ~3.1 GiB free, 88 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:2x256k` (opt-in) | GSQ-RCO IQ3_XXS | 2 × 256K | q4_0 | none | 23.9 GiB used / ~0.26 GiB free, 132 t/s short decode |
| `qwen4:GSQ-RCO-IQ3_XXS:3x128k` (opt-in) | GSQ-RCO IQ3_XXS | 3 × 128K | q4_0 | none | 20.9 GiB used / ~3.1 GiB free, 121.8 t/s |
| `qwen4:GSQ-RCO-IQ3_XXS:4x128k` (opt-in) | GSQ-RCO IQ3_XXS | 4 × 128K | q4_0 | none | 22.6 GiB used / 1.4 GiB free, 118 t/s at 126K |

Every measured GSQ split up to 524,288 total KV tokens is a tier; `5x128k` and
`4x160k` (655,360) fail to boot.

Offload rule (measured 2026-12-05): `-ncmoe` is used only where it buys slots
or context. IQ4_XS at 2×128K needs it: without offload a single 128K slot
leaves 116 MiB and dies during a 120K prefill, and 200K does not boot. The
IQ3_XXS 128K/200K/256K tiers fit without it, so every expert stays on the GPU
and decode is not taxed. `-ncmoe 16` moves ~6.5 GiB of experts to the CPU and
the 2.5 GiB moe cache keeps the hot slices resident, costing ~25% decode;
MTP depth 2 made that tier slower (117 vs 144 t/s) and was rejected.

`--estimate` discounts the offloaded experts and adds the moe cache;
`--slot-key` includes the offload layout, so a dump from the offloaded tier
can never be restored into a resident one. Long-context decode is lower than
the short-prompt figure: IQ4_XS 2×128K decodes ~84 t/s after a 120K prefill.

## Muse-Glimmer-1.5-30B tiers

`launchers/llama.cpp/serve.sh` boots **Muse Glimmer 1.5 30B** (Meta, Apache
2.0, dense multimodal text/image/video→text). Every tier loads the Q4_K_M
encoder: there is no text-only tier, because image and video are the reason
the family exists. The 14.6 GiB UD-Q4_K_XL body is shared by all three tiers;
the dflash2 drafter (1.75 GiB file) is dropped only by the video tier.

| catalog id | slots × ctx | KV | drafter | measured |
|---|---|---|---|---|
| `muse-glimmer:UD-Q4_K_XL:1x256k` | 1 × 256K | q4_0 | dflash2 n=15 | 20,413 MiB, 129 t/s decode (47–48 without) |
| `muse-glimmer:UD-Q4_K_XL:2x128k` | 2 × 128K | q4_0 | dflash2 n=15 | same KV pool as 1x256k; two concurrent sessions |
| `muse-glimmer:UD-Q4_K_XL:1x512k-video` | 1 × 512K | q4_0 | none | 21,300 MiB, 48 t/s decode |

`2x128k` splits the 262,144-token KV pool of `1x256k` into two per-slot
arenas (`--no-kv-unified`, the same pattern as qwen3.8 `2x128k`): two agent
sessions at 128K each, at the same VRAM cost. One 5-minute 720p clip (~78k
tokens) still fits a slot; two clips in the same request do not, so the
`-video` tier remains the one for that case.

The video tier trades the drafter's ~2.6 GiB for ViT prefill headroom: the
video path is prefill-bound and measured no gain from drafting. 512K holds two
5-minute 720p clips (~156k tokens) plus screenshots and conversation.

Video cost, measured on this machine (b13537): **1200 frames per clip at
4 fps**, ~18.5 tokens/frame at 640×360 and ~65 at 720p. A 5-minute 720p clip
is ~78k prompt tokens and ~119 s of prefill; clips longer than 5 minutes are
subsampled, not made more expensive. There is **no audio**. Video only works
as a data URL (or a real HTTP URL): a local path or `file://` fails in this
build, and `--image-max-tokens` does not apply to video. Use
`reasoning_effort=low` for video; the `xhigh` default can spend the whole
budget thinking and return empty content.

The router accepts `video_url`/`input_video` through `/v1/chat/completions`
(`Media.Has` turns the encoder on for the same tier) and exposes a
Gemini-compatible bridge for harnesses whose video gate only accepts a
`generate-content` route:

- `POST /v1beta/models/{model}:generateContent` and
  `POST /v1beta/models/{model}:streamGenerateContent` (also under `/v1/models/`)
  translate Gemini `contents`/`inlineData`/`fileData`, tools, system
  instructions, usage and thinking config to and from the internal
  `/v1/chat/completions` path. The model id is unchanged; the bridge only
  translates the protocol and always runs against the local engines.
- OpenCode 2.6.7 attaches video only when the model declares video capability
  on a `generate-content` API route, so `opencode.jsonc` has an additive
  `local-video` provider using `aisdk:@ai-sdk/google` with baseURL
  `http://127.0.0.1:18090/v1beta` and apiKey `local`. It lists only the video
  tier `muse-glimmer:UD-Q4_K_XL:1x512k-video` with
  `capabilities.input: ["text", "image", "video"]`,
  `capabilities.output: ["text"]` and `thinkingConfig` variants mapped to
  `reasoning_effort` (`low` is the default for video). Full model references
  are `local-video/muse-glimmer:UD-Q4_K_XL:1x512k-video`; the 256K/2x128K
  tiers stay image/text under the `local` provider. The existing `local`
  provider stays unchanged; `sync-opencode-sbx-local.sh` mirrors both
  providers to the sandbox with reachable baseURLs.
- Multi-clip video needs `local-video/muse-glimmer:UD-Q4_K_XL:1x512k-video`
  (two 5-minute 720p clips fit in 512K; the 256K/2x128K tiers hold one).
  There is still no audio, media must arrive as base64 data or a real HTTP
  URL, and the OpenCode pruning budget caps a request at roughly two clips
  (~22 MiB encoded). Keep `thinkingLevel`/`reasoning_effort` at `low` for
  video; `xhigh` can spend the budget thinking and return empty text.

## Inference engines

`MODEL_ROUTER_INFERENCE_ENGINE` picks the engine for the whole process:
`llama.cpp` (default) or `strata` (the optional MoE engine,
`ghcr.io/niko1221/strata:0.2.40-cuda13`). The flag never changes a model id:
the catalog keeps `<family>:<variant>:<tier>` and `opencode.jsonc` is untouched.
An invalid value warns and stays on `llama.cpp`.

When the flag asks for `strata`, the router still resolves the native engine
per family (`llama.cpp`, or `prism` for Bonsai). If Strata cannot boot the
weights, the request **falls back to the native engine with a warning and a
200**, never a failed request. The boot logs `exited rc=4`, the router caches
the incompatibility per (family, variant) and keeps using the native engine for
every tier of those weights until the process restarts. OOM/port/timeout
failures keep their own exit code and are not cached.

Measured 2026-12-09 on the RTX 4090 (GPU idle); qwen4 rows re-validated
2026-12-23 on `0.2.40-cuda13` (2x192k and 2x256k text+vision booted and
answered 200; the Qwen4 GGUF route runs the q4_lite shape engine 0.1.89):

| model | Strata result |
|---|---|
| `qwen4:UD-IQ3_XXS:1x256k` | boots (~42 s); chat, tool call and vision (swap to mmproj, ~48 s) verified |
| `qwen4:GSQ-RCO-IQ3_XXS:*` | boots; measured up to 2x256k (524,288 total KV; first 0.2.40 boot 54–57 s, fast boot/swap 12–15 s); slot save 501 with parallel=2 |
| `qwen3.8:IQ3_S-gsq-rco:*` | rejected fast (image does not know this family/variant) → exit 4 → native, 200 |
| `bonsai-2.5:PTQ1_0-mtp:*` | rejected fast → exit 4 → native `prism` |
| `muse-glimmer:UD-Q4_K_XL:*` | rejected fast (no projector support) → exit 4 → native `llama.cpp` |

The Qwen4 route defaults `STRATA_VHEAD_BITPLANE=0` in the launcher on this
RTX 4090 to avoid upstream issue #10774 (sampled-reply corruption in engine
0.1.89); the main engine 0.1.91 has the 0.2.39 fix, the q4_lite route does not.

Strata's native slot API works on the fast path for parallel=1 tiers: the
router saves before stopping and restores after ready, with a slot key that
includes the engine so dumps can never be shared with llama.cpp. Parallel>1
tiers answer 501 on save/restore and skip slot persistence (issue #10452); the
prefill admission gate stays off because `/slots` semantics differ. Effort
maps to Strata's none/low/medium/high (`xhigh`→`high`, `medium` kept) and
`/v1/messages` carries it in `output_config.effort`. With the engine active,
`/v1/models` serves the router catalog (Strata itself lists only its internal
id) and `/health` reports `engine` and `engine_fallback`.

Bonsai uses the local `prism:sm89` image built from the PrismML
fork; rebuild it with `docker build -f launchers/prism/Dockerfile -t
prism:sm89 .` from the repo root after a `docker system prune`.
qwen3.8, qwen4 and muse-glimmer use the same upstream llama.cpp image
(`b13537`; b13537 is the first build whose `libmtmd` knows muse-glimmer-1.5).
Validated 2026-12-09: with the image present, a Bonsai request under
`engine=strata` logs the Strata exit‑4 fallback and answers 200 through
`prism`, and the default engine boots Bonsai through `prism` directly.

### Engine A/B (2026-12-09): llama.cpp stays the default

Reproduce with `./benchmarks/ab-engines/run.sh --out /tmp/opencode/ab-engines/official`
(harness details in `benchmarks/ab-engines/README.md`). Three ABBA cycles on
an idle RTX 4090, driver 620.73.04, llama.cpp b12973
(`aeea46f3c914`) vs Strata `0.2.29-cuda13` (`a6a074360534`), router at commit
`9de8390`. Cycle 1 is discarded (warm-up); medians below are cycles 2–3
(n=4 per cell), p95 in parentheses. Slot persistence is **off for both
engines** so cold prefill is fair.

| tier | decode t/s @8k/32k/95k (llama.cpp → Strata) | prefill s @32k/95k (llama.cpp → Strata) | boot s (llama.cpp → Strata) |
|---|---|---|---|
| `UD-IQ4_XS:2x128k` | 100 (111) / 116 (128) / 85 (90) → 230 (231) / 224 (225) / 186 (188) | 18.2 / 52.2 → 7.3 / 24.1 | 11.1 (12.7) → 51.2 (54.2) |
| `UD-IQ3_XXS:1x256k` | 156 (156) / 151 (153) / 124 (126) → 227 (230) / 223 (224) / 184 (187) | 5.4 / 16.9 → 7.2 / 23.8 | 10.5 (13.7) → 47.9 (48.1) |
| `GSQ-RCO-IQ3_XXS:2x192k` | 151 (168) / 137 (141) / 126 (128) → 247 (248) / 238 (241) / 198 (200) | 6.0 / 18.5 → 8.4 / 27.3 | 10.3 (10.5) → 62.2 (62.4) |

Quality was identical: 40/40 tool calls and 12/12 vision checks per engine,
with zero failed requests/OOM. Prefix cache reuse worked under Strata too
(`cache_n` follows the load); decode is Strata's clear win (+46% to +130%,
more on IQ4_XS where llama.cpp offloads experts to the CPU) and so is cold
prefill on that same tier (2.2–2.5× faster at 32k/95k). But on the two non-offload
tiers (IQ3_XXS/GSQ) Strata's cold prefill is 33–47% slower, and its boot is
40–52 s slower — over the plan's `boot ≤ llama.cpp + 30 s` stability gate.

Verdict: keep **`llama.cpp` as the default** and Strata as opt-in via
`MODEL_ROUTER_INFERENCE_ENGINE=strata`. The global flag cannot pick a
different engine per tier, and the boot penalty plus the prefill regression
on the context-long tiers outweigh the decode gain. Note that production
llama.cpp restores its slot cache, so real tier swaps are cheaper than the
cold numbers above; Strata v1 has no slot restore. The harness measured
8k/32k/95k (not 1k) and did not isolate idle-unload re-prefill.

## Slot cache and safe backend stop

A slot dump belongs to the exact boot geometry that produced it: weights file,
number of slots, per-slot context, KV cache type, flash-attention, kv-unified,
MTP/spec, mmproj and build. The launchers expose that identity as `--slot-key`
(`launchers/<engine>/serve.sh --slot-key`); the router names each dump
`<key>-slotN.bin`. A
dump from a different geometry is ignored, so `2x200k` and `4x128k` sharing
the same weights file no longer try to restore each other's 2-slot/4-slot
state (which failed with `n_stream mismatch` and left the slot cold).

A failed save can leave a truncated dump, and a dump the server rejects as
invalid can never restore into that geometry. The router now deletes a partial
dump only when the failed save touched it, and deletes a dump on restore `400`
(transient `503`/`429` keep the file), so one bad file no longer leaves the
slot cold on every boot. Successful saves and restores are logged.

The cache is capped by `MODEL_ROUTER_SLOT_DISK_MIB` (default `32768`, 32 GiB).
Pruning runs after a successful save: oldest dumps first, never the ones just
saved. A cap hit during a long idle period is therefore not enforced until the
next save; `ls -l` in `<root>/cache/slots` (the `slot_dir` in `/health`) is the
cheap manual check.

`/health` reports `slots_restored`, `slot_key`, `last_restore_error`, the
in-flight `active` count, `last_used`, `backend_since`, and the cache footprint
(`slot_dir`, `slot_files`, `slot_bytes`); the per-boot restore line is also
appended to `<root>/data/logs/slot-restore.log`.

### Model fighting detection (fail-fast 503)

The router serves one backend at a time, so two sessions asking for different
models at the same time would otherwise wait for the in-flight stream to
drain, swap the backend (stop + boot + re-prefill) and only then serve the
second request. The router calls that **model fighting**: at least two requests
in flight (from the relay entry to its `finally`) with different profiles.

The newcomer is rejected immediately instead of waiting: **HTTP 503**,
`Retry-After: 30` and `{"error": "model fighting: ...; retry shortly"}`, the
same shape as the memory-floor refusal. The resident backend is untouched — no
drain, no slot save, no stop/boot — and the request already streaming is never
interrupted. Consequences:

- two requests for the same profile still run in parallel (the backend has slots);
- a profile change with nothing in flight is a normal swap and is allowed;
- a session that was idle and comes back while another profile is in flight
  gets the 503 (accepted behaviour) and should retry after `Retry-After`.

Detection is on by default and exposed by `/health` under `model_fight`:
`fighting`/`reason` (`overlap` for a recent reject, `thrash` for repeated
swaps), `in_flight` (rid, session, profile, age), `conflicts_total`,
`rejects_total`, `swaps_total`, `blocking_swaps_total`, `busy_total` (and the
last hour), `last_reject`, `last_swap` and `thrash`. Session ids come from
`x-opencode-session`, `x-opencode-session-id`, `x-session-id` or
`x-session-affinity` when present; the request log also carries `sid=`.

Journal lines are debounced per episode (one reject line per fight, plus
blocking swaps and the thrash threshold):

```
journalctl --user -u model-router.net.service | grep '\[model-fight\]'
```

Knobs: `MODEL_ROUTER_FIGHT=0` disables detection and the 503;
`MODEL_ROUTER_FIGHT_EPISODE_SEC` (default 120, how long an overlap keeps
`fighting=true` and the log debounce), `MODEL_ROUTER_FIGHT_SWAP_WINDOW`
(default 600) and `MODEL_ROUTER_FIGHT_SWAP_THRESHOLD` (default 3 swaps between
the same pair). Counters are per process and reset on restart; the response
does not queue or pin, it only rejects.

Stop the backend through the router, never with a bare `docker stop`:

```
scripts/stop-backend.sh            # POST /admin/backend/stop
```

The handler drains in-flight streams, saves the warm slots and then stops the
container. `docker stop` skips the save and forces a full re-prefill on the
next boot. The service unit uses `KillMode=mixed` and `TimeoutStopSec=900`:
systemd's SIGTERM reaches only the router, which saves first and then asks
Docker to stop the backend (a control-group signal would kill llama-server
mid-save and truncate the dump).

Each engine runs under a fixed container name — `model-router-llama.cpp`,
`model-router-prism` or `model-router-strata` — so `docker ps`, `docker logs`
and the operator scripts address the same container across boots. The launcher
removes a container still holding its name from a crashed boot before starting
(one backend per engine at a time).

A router process that only adopted an already-running backend (for example a
second instance started for debugging) does **not** stop that backend when it
exits. Only the process that launched the backend, or an explicit
`/admin/backend/stop`, owns its lifecycle.

The Python implementation this port replaced is kept only in history
(`backup/main-python`).
