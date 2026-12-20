# strata

`serve.sh` launcher for the optional **Strata** engine
(`ghcr.io/niko1221/strata:0.2.31-cuda13`) on the RTX 4090. It is selected by
`MODEL_ROUTER_INFERENCE_ENGINE=strata`; the default stays `llama.cpp`. The
model ids do not change: a tier is still `<family>:<variant>:<tier>` and
`opencode.jsonc` is untouched.

- `serve.sh` — `--profile <family>:<variant>:<tier>` plus the same contract as
  the family launchers (`--port`, `--context`, `--parallel`, `--mmproj`,
  `--estimate`, `--dry-run`, `--slot-key`, `--list`)
- `check.sh` — hermetic check (stub `docker`): profile/tier parsing,
  stage layout, slot key, dry-run env translation, fast-boot gating and the
  image sidecar, fast-fail exit mapping and the no-download contract

Run `./check.sh` to validate without pulling the image, touching the GPU
or downloading weights.

## What actually runs (measured 2026-12-09, Strata 0.2.29-cuda13)

Only the Qwen4 quants boot:

| model id | Strata result |
|---|---|
| `qwen4:UD-IQ3_XXS:*` | boots; 1x128k / 1x200k / 1x256k |
| `qwen4:GSQ-RCO-IQ3_XXS:*` | boots; measured up to 2x256k (524,288 total KV, ~51 s boot); above 262,144 total the engine warns that no rope scaling is active |
| `qwen4:UD-IQ4_XS:2x128k` | not measured here; same architecture, expected to boot |
| `qwen3.8:IQ3_S-gsq-rco:*` | **fails fast**: the image does not know this family/variant (exit 4 after mapping) |
| `bonsai-2.5:PTQ1_0-mtp:*` | **fails fast**: the image does not know this variant (exit 4 after mapping) |
| `muse-glimmer:UD-Q4_K_XL:*` | **fails fast**: refused by the launcher itself (exit 4 before the model gates); Strata has no multimodal projector |

There is no fixed support list in the router: a model is supported when Strata
boots it and answers a smoke request. The launcher maps the image's fast
“cannot be used as they are” failures to **exit 4**: exit 5 with a “not
supported/does not know this model” message, and exit 2 while it validates the
catalog names (`no model called`, `no model family called`, `has no size`) —
which is how it rejects the Qwen3.8 and Bonsai names we ship. The router caches
exit 4 per (family, variant) and falls back immediately to the native engine
(`llama.cpp`, or `prism` for Bonsai). The launcher's own gates (missing image,
model or encoder) still exit 2 before anything starts, and OOM/port/timeout
failures keep their real code, so they retry on the next request.

## Layout and mounts

```
<MODEL_ROUTER_MODELS_DIR>/<FamilyDir>/<variant>/     weights (read-only)
  └─ /src in the container (:ro,z)

<MODEL_ROUTER_STRATA_DATA_DIR>/                     default <ROOT>/data/strata
  ├─ api-key                                        bearer key (0600)
  ├─ stage/<variant>/                               symlinks: body, shard2, mmproj-BF16.gguf
  ├─ Strata-data/{packs,models/prepared,...}        engine state (15–16 GiB per variant)
  ├─ Strata-data/slots/                             KV dumps (router save/restore)
  ├─ state/strata/launch/mr-<preset>.json           per-tier run config (image-written)
  ├─ state/strata/launch/mr-<preset>.json.image     image id that wrote that config
  ├─ run/container.cid                              id of the running container (--cidfile)
  └─ /model (stage) and /data in the container
```

`MODEL_PATH` points at the stage directory, never at a download. The stage is
rebuilt on every launch: the body shard, the second shard (real file or the
GSQ `ngram/` symlink) and, when vision is on, a reader named `mmproj-BF16.gguf`.
The name matters: Strata's scanner only treats files starting with `mmproj` as
the picture reader, while the family dirs ship `Qwen4-35B-A3B-mmproj-F16.gguf`.

The image recognizes the local files and never fetches weights; the launcher
also sets `HF_HUB_OFFLINE=1 TRANSFORMERS_OFFLINE=1`.

`api-key` is generated once (`0600`) and injected both as `API_KEY` (container)
and by the router as a Bearer on its internal calls and the relay. The router
reads the same file, so no key is duplicated in config.

## Boot contract

The launcher translates the router contract to the image's environment:

| flag | env | notes |
|---|---|---|
| `--profile f:v:t` | `MODEL_PATH=/model`, `FAMILY`, `MODEL=v` | `FAMILY` is the family dir lowercased (`qwen4-35b-a3b`) |
| tier `<slots>x<window>k` | `CONTEXT=window*slots`, `PARALLEL=slots` | `CONTEXT` is the TOTAL pool; `--context`/`--parallel` override |
| `--mmproj on\|off\|auto` | `VISION=on\|off` | `auto` = off (the router upgrades on the first image) |
| — | `KV=q4_0`, `DRAFTING=off`, `TUNE=skip` | q4_0 is the measured KV |
| — | `STRATA_SET=prefill=512 vram-reserve-mib=300 conversation-cache-mib=<ctx/64> conversation-cache-min-free-mib=8192` | boot flags; the two `conversation-cache-*` entries are the memory ceiling (below) |
| — | `--memory <g>g --memory-swap <g>g` | cgroup ceiling: `38 + ceil(ctx/64k)` GiB, no swap |
| — | `--cidfile <data>/run/container.cid` | the router reads the cgroup for `/health` |
| — | labels `model-router.{engine,profile,mmproj}` | adoption by the router |

`docker run` uses `--gpus all --ulimit memlock=-1:-1 --shm-size 2g
--stop-timeout 120 --init --memory <g>g --memory-swap <g>g --cidfile
<data>/run/container.cid`, publishes the port on loopback only, and mounts the
data dir with `:z` (the data root is FUSE/NTFS with SELinux enforcing).

## Boot: fast path and entrypoint

The entrypoint (`strata launch`) re-checks and re-prepares every file on every
boot (45–62 s measured). When the tier is already prepared, `serve.sh` starts
`python -m serve.server --engine strata --config …` directly (12–20 s measured).
The fast path is taken only when:

- the image previously wrote the tier config
  (`state/strata/launch/mr-<preset>.json`) and its sidecar
  `mr-<preset>.json.image` names the current image;
- a `*.prepared.json` exists for the variant and every path the config names
  exists (pack, native, expert profile, tokenizer);
- `--max-context`, `--kv q4_0`, the `--vision` flag and every
  `MODEL_ROUTER_STRATA_SET` key match the config.

Text and vision keep **separate presets** (`…-1x256k.json` and
`…-1x256k-vision.json`): the entrypoint rewrites the config of the preset it
boots and the fast path never rewrites it, so one shared file would always be
stale for the other mode and every text↔vision swap would fall back.

A missing or mismatched sidecar sends the boot through the entrypoint, which
rewrites the config; the launcher records the image id only once the server
reports ready, so a failed boot never vouches for a config it did not write.
`MODEL_ROUTER_STRATA_FAST_BOOT=0` forces the entrypoint.

## Known upstream noise: engine `--help` segfault

`strata --help` (and `-h`) crashes with exit 139 after printing up to the
`--deterministic` entry. It is the flag inventory that `strata launch` and
`strata tune` run in a subprocess (`params.engine_help_text()`), not the
server: `--serve` and `--version` never call `usage()`. The probe keeps the
truncated text and the launch continues, so serving is unaffected. The real
effects are one kernel `segfault at 706c6568` line per probe, a 129 MB core
dump (without the limit below), and the Advanced table missing every option
printed after `--deterministic`; we pass `TUNE=skip` plus explicit
`STRATA_SET` flags, so the table is not used.

Cause: the `--deterministic` line contains a literal `%`
(`Decode about 3% slower`) inside the `std::fprintf` format string in
`engine/src/program/generate.cpp`, so `% s` is parsed as a `%s` conversion
with no argument. `0x706c6568` is ASCII "help". The fix is one character
(`3%` -> `3%%`).

Upstream: issues #7754 and #8474; PRs #7692, #7891, #8536 and #9250 were
still open and unmerged on 2026-12-17. Strata 0.2.33 (engine 0.1.83) still
carries the unescaped line, so updating the image does not fix it.

The fast path never runs `strata launch`, so it never probes `--help`. Both
`docker run` shapes pass `--ulimit core=0`: the probe still exits 139 and the
kernel still logs it, but Docker's default `core=unlimited` no longer writes
a 129 MB core per probe. There is no local patch for the engine binary; do
not run the probe by hand.

## Slot save/restore

The engine's native slot API works on the fast path: `POST
/slots/0?action=save|restore` with a dump name under `Strata-data/slots`. The
router saves before stopping the backend and restores after ready, keyed by
`--slot-key` (engine + image + profile geometry + vision). Only **parallel=1**
tiers are eligible: with batch slots Strata answers 501 (requests do not hold
the FIFO and share the control lines) and the API addresses only slot 0, so
2x/3x/4x tiers stay cold. A restored 7k-token conversation comes back with
`cached=7019` and a ~14 ms prefill instead of a cold boot's re-prefill.

## Measured performance (RTX 4090, GPU idle)

| tier | prefill | decode | notes |
|---|---|---|---|
| `qwen4:UD-IQ3_XXS:1x256k` | 4,479 t/s (110k in 24.6 s) | 202–218 t/s | prefix cache hit on a repeated 110k prompt: 0.17–0.27 s |
| `qwen4:GSQ-RCO-IQ3_XXS:2x192k` | 3,949 t/s | 259 t/s solo, ~175 t/s with two concurrent requests | 384k total; no rope scaling is active past the trained 262,144, the engine warns |
| `qwen4:GSQ-RCO-IQ3_XXS:2x256k` | 313–386 t/s | 169–191 t/s | 512k total (the measured ceiling), 51 s boot; same no-rope-scaling warning, each slot stays at the 256K trained window |

Switch cost after the fast path (2026-12-11): 12–18 s per boot (1x128k 12.1 s,
1x256k 15.2–18.3 s); a first 2x128k boot was 61.9 s because it still had no
config/sidecar and went through the entrypoint (the next one is fast). Before
the fast path the same tiers took 45–62 s. A return to a 1-slot tier restores
the KV instead of re-prefilling. Boot needs an otherwise idle card (~22 GiB
free). With a llama.cpp backend
resident (about 20 GiB used) Strata fails in prefill. The launcher's free-VRAM
check is **advisory** (warn by default; `MODEL_ROUTER_STRATA_VRAM_STRICT=1`
turns it into exit 3).

## Memory ceiling (measured 2026-12-12)

Left to the image, a 2x192k vision boot sized its RAM conversation cache from
the host's free RAM (40 %, then it lifted the engine's 8 GiB cap) and the
container had no cgroup limit. Measured: `memory.peak` **51.5 GB**,
`MemAvailable` **3.5 GB** on a 62.5 GiB host. Of the 46 GB resident almost
nothing was reclaimable (`inactive_file` ~110 MB, `unevictable` 21.8 GB of
mlocked model pages), so a plain `--memory` below `anon+unevictable` would
OOM-kill the engine. The ceiling is therefore three layers:

| layer | knob | default |
|---|---|---|
| conversation cache | `--conversation-cache-mib` (via `STRATA_SET`) | `ctx/64`, clamped 2048–8192 MiB (2x192k = 6144) |
| engine RAM floor | `--conversation-cache-min-free-mib` | 8192 MiB: refuses to park below it |
| cgroup ceiling | `--memory`/`--memory-swap` | `38 + ceil(ctx/64k)` GiB (2x192k = 44), no swap |
| router guard | `MODEL_ROUTER_MEM_WARN_MIB` / `MODEL_ROUTER_MEM_FLOOR_MIB` | warn 8192, refuse+unload 4096 |

The explicit `--conversation-cache-mib` makes the image's auto-sizing leave the
value alone. The two flags travel in `STRATA_SET`, so they are part of the
fast-path config validation: an old config/sidecar without them takes one
entrypoint boot, which rewrites the config, and is fast afterwards. The router
samples `/proc/meminfo` every 5 s and on every admission; below the floor it
refuses new work with 503 and unloads an idle backend. `/health` reports
`mem_total_mib`, `mem_available_mib`, `mem_warn_mib`, `mem_floor_mib`,
`mem_low_water_mib` and, from the cgroup, `container_memory_current_mib`,
`container_memory_peak_mib`, `container_memory_floor_mib` (anon+unevictable)
and `container_shmem_mib`.

Overrides, no code change: `MODEL_ROUTER_STRATA_CACHE_MIB`,
`MODEL_ROUTER_STRATA_CACHE_FLOOR_MIB`, `MODEL_ROUTER_STRATA_MEMORY_GIB`,
`MODEL_ROUTER_STRATA_MEMORY_SWAP_GIB`, `MODEL_ROUTER_STRATA_PLE_IO` (next
section).

## PLE table: `--ple-io` (measured 2026-12-15)

The n-gram/PLE table of the GSQ quant is a 21.76 GB GGUF
(`…-00002-of-00002.gguf` → `ngram/Qwen4-35B-A3B-ngram-Q8_0.gguf`). The engine
decides its residency **at boot by a resident-RAM policy** and never
re-evaluates: with 52 GiB free it mlock's the whole table (`PLE table locked in
RAM (--ple-io ram chosen by the residency policy)`). Those pages are
`Mlocked`/`Unevictable`, sit **outside the container cgroup** (`--memory 44g`
does not cover them) and consume exactly the headroom the parking floor above
needs. On a 62.5 GiB host with the desktop up, two sessions on the 2x192k tier
left 3.4–5.8 GiB: the engine logged `skip parking … short by 5051 MiB`, each
conversation discarded the other's KV (82k/116k tokens → re-prefill) and the
router's 4096 MiB floor produced 24 503/unload events in 3 h.

`MODEL_ROUTER_STRATA_PLE_IO` adds the flag to `STRATA_SET`, so it is part of the
fast-path config validation: **changing the value invalidates the saved launch
config once** and the next boot goes through the entrypoint (~50 s instead of
~15 s). Bumping a key's value invalidates; merely removing a key from the
default does not (an old config keeps the stale flag). The launcher default is
`auto` (no flag); this install sets `MODEL_ROUTER_STRATA_PLE_IO=mmap` in
`~/.config/environment.d/model-router.conf`, so the container gets `--ple-io
mmap`.

| value | behaviour | measured (2x192k, cold prompt) |
|---|---|---|
| `auto` (launcher default) | no flag: the engine's residency policy decides (`ram` when RAM looks plentiful) | the pre-2026-12-15 behaviour |
| `mmap` (what this install sets) | pages stay in page cache: reclaimable and counted in `MemAvailable` | `MemAvailable` 24–25 GiB, `Mlocked` ~0, parking works (`parked 4 … bytes=1056414032`); prefill 8k/32k/100k **2.0/2.5/3.0 kt/s**; decode **220/210/224 t/s** |
| `ram` | mlock the whole 20.3 GiB table | fastest prefill/decode (**4.1–4.3/4.2/3.7 kt/s**, **235/235/231 t/s**) but only 4–6 GiB available, parking blocked |
| `direct` | no cache; 4 KiB reads straight from disk | worst of both: prefill 1.1/2.0 kt/s, decode 181/196 t/s; the engine itself warns (`6,700 rows/s, about 27 MB/s`) and recommends ram or mmap |

Method: one unique prompt per run (`cache_n=0`, `temperature=0`), prefill/decode
read from the engine's `timings`. The PLE file lives on NTFS/fuseblk; on
ext4/NVMe `mmap`/`direct` should be much faster (the engine's own warning cites
40–100× on DRAM-less NVMe) — not measured here.

The trade-off accepted on 2026-12-15: `mmap` costs **+2.0 s of cold prefill at
8k and +5.0 s at 32k** (once per conversation; the prompt cache covers repeats)
and **-6…-11 % decode**, in exchange for 20 GiB of RAM and working parking,
against an 82k–116k-token re-prefill (~30 s+) and the 503/unload path when
parking is impossible. The 100k prefill — the regime of long sessions — only
loses 18 %. `direct` was rejected: worse than `mmap` at everything.

## Router integration

- `Engines.cs` parses `MODEL_ROUTER_INFERENCE_ENGINE` (case-insensitive,
  default `llama.cpp`, invalid value = warning + `llama.cpp`) and resolves the
  engine per profile, with the per-(family, variant) incompatibility cache.
- `/health` of the router reports `engine` and `engine_fallback`; the request
  log shows `engine=…`.
- Strata's own `/health` answers 200 **before** the model is loaded; the router
  waits for `loaded: true` before marking the backend listening.
- Strata validates the request `model` against its single internal id
  (`<family>-<variant>`), so the router rewrites the upstream `model` field for
  `engine=strata`; the public id in `/v1/models` remains the router catalog.
- Slot save/restore is **on** for `engine=strata` on parallel=1 tiers; 2+ slot
  tiers skip it (the server answers 501) and the prefill admission gate stays
  off because `/slots` semantics differ.
- `/health` reports `slots_restored`, `slot_key` and `last_restore_error`; the
  slot cache (`slot_dir`, `slot_files`, `slot_bytes`) follows the engine, so
  Strata reports `<data>/strata/Strata-data/slots`, not the llama.cpp cache.
- The router samples host memory (`MemoryGuardService`, every 5 s and on every
  admission) and refuses new work below `MODEL_ROUTER_MEM_FLOOR_MIB` (default
  4 GiB) after unloading an idle backend; the memory fields above are on
  `/health`.
- The boot log is kept per attempt: `backend-boot.log` is the current boot and
  the previous ones rotate to `backend-boot-<timestamp>.log` (last 8 kept). The
  router logs phase markers (`boot phase … +Ns: Starting …/ready …`) and the
  total to listening, so a slow switch can be split into prepare vs load. A
  timed-out launcher has its orphan container removed before the retry.

## Rollback

Set `MODEL_ROUTER_INFERENCE_ENGINE=llama.cpp` (or unset it) and restart the
router. Nothing on disk changes except `<data>/strata`, which can be deleted
when the engine is not used; the image itself is
`docker image rm ghcr.io/niko1221/strata:0.2.31-cuda13`.