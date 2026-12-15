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
The single tier that loads the image encoder carries the `-vision` suffix
(`1x64k-vision`), because its geometry repeats another tier's. There is no
alias table: an unknown id falls back to `qwen3.8:IQ3_S-gsq-rco:1x96k` with a
warning, and the launchers reject anything but the canonical form.

Shells do not inherit `environment.d`, so the scripts read a gitignored `.env`
at the repo root when it exists (a symlink to that same file keeps a single
source) through `scripts/lib/env.sh`; `MODEL_ROUTER_ENV_FILE` overrides the
path and anything already exported wins.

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

## Inference engines

`MODEL_ROUTER_INFERENCE_ENGINE` picks the engine for the whole process:
`llama.cpp` (default) or `strata` (the optional MoE engine,
`ghcr.io/niko1221/strata:0.2.31-cuda13`). The flag never changes a model id:
the catalog keeps `<family>:<variant>:<tier>` and `opencode.jsonc` is untouched.
An invalid value warns and stays on `llama.cpp`.

When the flag asks for `strata`, the router still resolves the native engine
per family (`llama.cpp`, or `prism` for Bonsai). If Strata cannot boot the
weights, the request **falls back to the native engine with a warning and a
200**, never a failed request. The boot logs `exited rc=4`, the router caches
the incompatibility per (family, variant) and keeps using the native engine for
every tier of those weights until the process restarts. OOM/port/timeout
failures keep their own exit code and are not cached.

Measured 2026-12-09 on the RTX 4090 (GPU idle):

| model | Strata result |
|---|---|
| `qwen4:UD-IQ3_XXS:1x256k` | boots (~42 s); chat, tool call and vision (swap to mmproj, ~48 s) verified |
| `qwen4:GSQ-RCO-IQ3_XXS:*` | boots; measured up to 2x192k |
| `qwen3.8:IQ3_S-gsq-rco:*` | rejected fast (image does not know this family/variant) → exit 4 → native, 200 |
| `bonsai-2.5:PTQ1_0-mtp:*` | rejected fast → exit 4 → native `prism` |

Strata v1 uses the image entrypoint, which exposes no `--slot-save-path`: slot
save/restore and the prefill admission gate are disabled for `engine=strata`,
and the slot key includes the engine so a dump can never be shared with
llama.cpp. Effort maps to Strata's none/low/medium/high (`xhigh`→`high`,
`medium` kept) and `/v1/messages` carries it in `output_config.effort`. With
the engine active, `/v1/models` serves the router catalog (Strata itself lists
only its internal id) and `/health` reports `engine` and `engine_fallback`.

Bonsai uses the local `prism:sm89` image built from the PrismML
fork; rebuild it with `docker build -f launchers/prism/Dockerfile -t
prism:sm89 .` from the repo root after a `docker system prune`.
qwen3.8 and qwen4 use the same upstream llama.cpp image (`b12973`).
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
