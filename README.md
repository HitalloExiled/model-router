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
stacks/                  gguf-stack / bonsai-stack / qwen4-stack (plain dirs)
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

The service is configured by `scripts/setup-service.sh`; it points
`MODEL_ROUTER_DIR` at the repo root and runs the AOT binary from
`src/ModelRouter/bin/Release/net11.0/linux-x64/publish/`. The stacks under
`stacks/` are plain directories (absorbed into this repo, history included).
The only submodule is the PrismML fork: `git submodule update --init
external/prism-ml` before the first `make setup` on a fresh clone.

Model artifacts and the slot cache (warm KV state, several GB) default to the
repo: the stack launchers read `<repo>/stacks/<stack>/models` and the router
keeps slots in `<repo>/slot-cache` (mounted into the backend at `/slot-cache`).

A machine that stores them elsewhere (e.g. another drive) puts the paths in
`~/.config/environment.d/model-router.conf`; the systemd user manager injects
them into the service (no unit edit), after a `systemctl --user daemon-reload`:

```
MODEL_ROUTER_GGUF_DIR=/path/to/gguf
MODEL_ROUTER_BONSAI_DIR=/path/to/bonsai
MODEL_ROUTER_QWEN4_DIR=/path/to/qwen4
MODEL_ROUTER_SLOT_DIR=/path/to/slot-cache
```

Shells do not inherit `environment.d`, so the scripts read a gitignored `.env`
at the repo root when it exists (a symlink to that same file keeps a single
source) through `scripts/lib/env.sh`; `MODEL_ROUTER_ENV_FILE` overrides the
path and anything already exported wins.

## Qwen4-35B-A3B tiers

`qwen4-stack/serve-qwen4.sh` boots the Unsloth UD quants (plain stack). The
11.5 GB Engram shard stays in host RAM via
`-ot per_layer_token_embd=CPU -lm mmap -lzm on`; the MTP head is embedded in
the GGUF, so no sidecar is needed.

| catalog id | weights | slots × ctx | KV | expert offload | measured (MTP depth 1) |
|---|---|---|---|---|---|
| `qwen4-35b-a3b-iq4xs-2x128k` (default) | UD-IQ4_XS | 2 × 128K | q4_0 | `-ncmoe 16 --moe-cache-mib 2560` | 143 t/s, 2.4 GiB free, prefill 120K in 53 s |
| `qwen4-35b-a3b-iq3xxs-128k` | UD-IQ3_XXS | 1 × 128K | q4_0 | none | 187 t/s, 3.3 GiB free |
| `qwen4-35b-a3b-iq3xxs-200k` | UD-IQ3_XXS | 1 × 200K | q4_0 | none | 183 t/s, 2.2 GiB free |
| `qwen4-35b-a3b-iq3xxs-256k` | UD-IQ3_XXS | 1 × 256K | q4_0 | none | 135 t/s, 1.6 GiB free |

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

## Slot cache and safe backend stop

A slot dump belongs to the exact boot geometry that produced it: weights file,
number of slots, per-slot context, KV cache type, flash-attention, kv-unified,
MTP/spec, mmproj and build. The launchers expose that identity as `--slot-key`
(`serve-bonsai.sh --slot-key`, `serve-llama.sh --slot-key`,
`serve-qwen4.sh --slot-key`); the router names each dump `<key>-slotN.bin`. A
dump from a different geometry is ignored, so `duo200` and `quad128` sharing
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
next save; `ls -l` in `MODEL_ROUTER_SLOT_DIR` is the cheap manual check.

`/health` reports `slots_restored`, `slot_key`, `last_restore_error`, the
in-flight `active` count, `last_used`, `backend_since`, and the cache footprint
(`slot_dir`, `slot_files`, `slot_bytes`); the per-boot restore line is also
appended to `~/.local/share/model-router/slot-restore.log`.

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

A router process that only adopted an already-running backend (for example a
second instance started for debugging) does **not** stop that backend when it
exits. Only the process that launched the backend, or an explicit
`/admin/backend/stop`, owns its lifecycle.

The Python implementation this port replaced is kept only in history
(`backup/main-python`).
