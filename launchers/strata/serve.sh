#!/usr/bin/env bash
# serve.sh: Strata launcher for the model-router families (ghcr.io/niko1221/strata).
#
# Strata is an alternative inference engine, selected by
# MODEL_ROUTER_INFERENCE_ENGINE=strata. The engine owns this script; the model
# is chosen by --profile and the router falls back to the native engine when
# Strata cannot boot the weights.
#
# The pack is never downloaded: MODEL_PATH points at a staged directory of
# symlinks into <MODEL_ROUTER_MODELS_DIR>/<FamilyDir>/<variant>. The container
# also gets the variant directory read-only at /src (the stage symlinks target
# /src/...), and the Strata data root at /data (packs, prepared files, state,
# API key). Weights are read-only.
#
# Usage:
#   serve.sh [--profile qwen4:<variant>:<tier>]
#             [--port N] [--host H] [--context N] [--parallel N]
#             [--mmproj on|off|auto] [--estimate] [--dry-run]
#             [--no-vram-check] [--min-headroom MiB] [--list]
#             [--slot-key] [--help]
#
# Profiles: `<family>:<variant>:<tier>`; tier is `<slots>x<window>k` plus an
# optional `-vision`. The id is the launcher's --profile and is never rewritten
# (the router rewrites the upstream `model` field to Strata's internal id).
#
# Engine-specific behaviour (measured 2026-12-09 on the RTX 4090, Strata
# 0.2.29-cuda13; pin now 0.2.40-cuda13: main engine 0.1.91, Qwen4 q4_lite
# shape engine 0.1.89):
#   * CONTEXT is the TOTAL pool (window x slots) and PARALLEL is the slot count.
#     Strata runs one request at a time; parallel tiers still expose N slots.
#   * `prefill=512 vram-reserve-mib=300` is required: the defaults (4096/512)
#     fail on a 1x256k boot with "GEMM scratch does not fit".
#   * Strata plans its own memory. The VRAM gate is advisory (warn by default);
#     the request has to run on an otherwise idle card.
#   * Qwen4 engine: the GGUF route still uses `component:strata-q4-lite` and
#     boots the `strata` binary from shapes/q4_lite/engine (0.1.89 in 0.2.40,
#     not the main 0.1.91 engine). The image id changed since 0.2.31, so the
#     first 0.2.40 boot of each tier goes through the entrypoint, refreshes
#     the config preserving user_args and re-prepares from local files (no
#     download, one-time); later boots use the fast path.
#   * Fast boot: the image entrypoint runs `strata launch`, which re-checks
#     and re-prepares the tier on every start (48-62 s measured). Once the
#     tier has a run config (state/strata/launch/mr-<profile>.json) and its
#     prepared files, this script starts `serve.server --config ...` directly
#     (13-23 s measured 2026-12-11). Any mismatch -- context, kv, vision,
#     --set flags, missing pack/tokenizer/prepared file -- falls back to the
#     entrypoint, which rewrites the config. MODEL_ROUTER_STRATA_FAST_BOOT=0
#     forces the entrypoint.
#   * Slots: the direct server exposes llama-server's slot API
#     (POST /slots/0?action=save|restore {"filename": ...}); --slot-save-path
#     points at /data/Strata-data/slots, the router's dump dir for
#     engine=strata. It only works at parallel=1: parallel>1 answers 501
#     (batch requests do not hold the FIFO and share the engine's control
#     lines; still true in 0.2.40, issue #10452). --slot-key names the dump
#     (engine+image+geometry).
#
# Exit codes: 0 ok, 1 usage, 2 missing image/model/encoder,
#             3 VRAM well below the measured boot need (strict mode only),
#             4 model/engine incompatible (fast-fail: the router caches it and
#               falls back to the native engine).
set -euo pipefail

export LC_ALL=C LC_NUMERIC=C

: "${MODEL_ROUTER_MODELS_DIR:=${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}/models}"
: "${MODEL_ROUTER_STRATA_DATA_DIR:=${MODEL_ROUTER_DATA_DIR:-${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}/data}/strata}"

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
docker_image="${MODEL_ROUTER_STRATA_IMAGE:-ghcr.io/niko1221/strata:0.2.40-cuda13}"
# Measured boot settings. prefill=512 keeps the GEMM scratch small enough for a
# 1x256k slot; 300 MiB is the reserve the engine keeps for itself.
strata_set="${MODEL_ROUTER_STRATA_SET:-prefill=512 vram-reserve-mib=300}"
# RTX 4090 (sm_89) workaround: the default bit-plane LM head in engine 0.1.89
# corrupts sampled replies with token repetition after graph/VRAM transitions
# (Strata issue #10774, fixed in 0.2.39 only for the main engine 0.1.91). The
# Qwen4 GGUF route still runs the q4_lite engine 0.1.89; 0 disables the head.
vhead_bitplane="${MODEL_ROUTER_STRATA_VHEAD_BITPLANE:-0}"
# The card is otherwise idle. Below this the boot usually dies in prefill; the
# gate warns (the engine may still fit a smaller geometry).
min_free_mib="${MODEL_ROUTER_STRATA_MIN_FREE_MIB:-16000}"
fast_boot="${MODEL_ROUTER_STRATA_FAST_BOOT:-1}"
vram_strict=0

usage() {
  cat <<USAGE
usage: $(basename -- "$0") [--profile <family>:<variant>:<tier>]
       [--port N] [--host H] [--context N] [--parallel N]
       [--mmproj on|off|auto] [--estimate] [--dry-run] [--no-vram-check]
       [--min-headroom MiB] [--list] [--slot-key] [--help]

  --profile id   '<family>:<variant>:<tier>' (default: qwen4:UD-IQ4_XS:2x128k).
                 family: qwen3.8 | bonsai-2.5 | qwen4; variant is the level-2
                 directory verbatim; tier is <slots>x<window>k, optionally
                 with -vision.
  --port N       container port (default: 18093)
  --host H       bind host for the log line (container binds 0.0.0.0)
  --context N    override the TOTAL context pool (default: window x tier slots)
  --parallel N   override the advertised slot count (default: tier slots)
  --mmproj on|off|auto  vision reader: on (needs an mmproj file in the
                 variant dir), off, or auto (off; the router upgrades on the
                 first image)
  --estimate     print the model/geometry summary and exit 0
  --dry-run      print the docker command and exit 0
  --no-vram-check skip the advisory free-VRAM gate
  --min-headroom MiB  free VRAM below this only warns (strict unless
                 MODEL_ROUTER_STRATA_VRAM_STRICT=1)
  --slot-key     print the slot-cache identity for this boot and exit 0
  --list         list variants/files for the selected family and exit 0

Env:
  MODEL_ROUTER_STRATA_IMAGE   image ref (default: ghcr.io/niko1221/strata:0.2.40-cuda13)
  MODEL_ROUTER_STRATA_DATA_DIR  Strata data root (default:
                 \$MODEL_ROUTER_DATA_DIR/strata, falling back to
                 \$MODEL_ROUTER_DIR/data/strata). The API key persists in
                 <data>/api-key (0600).
  MODEL_ROUTER_MODELS_DIR     base model dir (default: \$MODEL_ROUTER_DIR/models)
  MODEL_ROUTER_STRATA_SET     engine --set overrides (default: prefill=512 vram-reserve-mib=300)
  MODEL_ROUTER_STRATA_VHEAD_BITPLANE  1 to keep the bit-plane LM head; 0 (default)
                 disables it (RTX 4090 sampling-corruption workaround, issue #10774)
  MODEL_ROUTER_STRATA_PLE_IO  PLE/n-gram table residency: auto (default; no
                 flag, the engine's residency policy decides), mmap (page
                 cache, reclaimable, lets conversations park), ram (engine
                 policy; mlock's ~20 GiB) or direct (reads from disk)
  MODEL_ROUTER_STRATA_MIN_FREE_MIB  advisory free-VRAM floor (default: 16000)
  MODEL_ROUTER_STRATA_FAST_BOOT  1 (default): start serve.server --config
                 directly when the tier is already prepared; 0: always the
                 image entrypoint (strata launch, re-prepares each boot).
  MODEL_ROUTER_STRATA_CACHE_MIB  RAM conversation-cache budget in MiB
                 (default: ctx/64, clamped to 2048-8192)
  MODEL_ROUTER_STRATA_CACHE_FLOOR_MIB  RAM the engine keeps free for the
                 system by refusing to park conversations below it (default 8192)
  MODEL_ROUTER_STRATA_MEMORY_GIB  container cgroup ceiling in GiB (default:
                 38 + ceil(ctx/64k)); backstop, never below the measured floor
  MODEL_ROUTER_STRATA_MEMORY_SWAP_GIB  cgroup swap ceiling in GiB
                 (default: same as MODEL_ROUTER_STRATA_MEMORY_GIB, no swap)
USAGE
}

profile="qwen4:UD-IQ4_XS:2x128k"
port="${MODEL_ROUTER_STRATA_PORT:-18093}"
host="127.0.0.1"
ctx_override=""
parallel_override=""
mmproj_mode="auto"
estimate_only=0
dry_run=0
slot_key_only=0
vram_check=1
if [[ "${MODEL_ROUTER_NO_VRAM_CHECK:-0}" == "1" ]]; then vram_check=0; fi
if [[ "${MODEL_ROUTER_STRATA_VRAM_STRICT:-0}" == "1" ]]; then vram_strict=1; fi

while (( $# )); do
  case "$1" in
    --help|-h) usage; exit 0 ;;
    --profile) profile="${2:?--profile needs <family>:<variant>:<tier>}"; shift 2 ;;
    --profile=*) profile="${1#--profile=}"; shift ;;
    --port) port="${2:?--port needs a value}"; shift 2 ;;
    --port=*) port="${1#--port=}"; shift ;;
    --host) host="${2:?--host needs a value}"; shift 2 ;;
    --host=*) host="${1#--host=}"; shift ;;
    --context) ctx_override="${2:?--context needs tokens}"; shift 2 ;;
    --context=*) ctx_override="${1#--context=}"; shift ;;
    --parallel) parallel_override="${2:?--parallel needs slots}"; shift 2 ;;
    --parallel=*) parallel_override="${1#--parallel=}"; shift ;;
    --mmproj) mmproj_mode="${2:?--mmproj needs on|off|auto}"; shift 2 ;;
    --mmproj=*) mmproj_mode="${1#--mmproj=}"; shift ;;
    --estimate) estimate_only=1; shift ;;
    --dry-run) dry_run=1; shift ;;
    --slot-key) slot_key_only=1; shift ;;
    --no-vram-check) vram_check=0; shift ;;
    --min-headroom) min_free_mib="${2:?--min-headroom needs MiB}"; shift 2 ;;
    --min-headroom=*) min_free_mib="${1#--min-headroom=}"; shift ;;
    --list)
      shopt -s nullglob
      base="$MODEL_ROUTER_MODELS_DIR"
      # The list is scoped to the family of the current --profile.
      f="${profile%%:*}"
      case "$f" in
        qwen3.8) fdir="Qwen3.8-27B" ;;
        bonsai-2.5) fdir="Bonsai-2.5-27B" ;;
        qwen4) fdir="Qwen4-35B-A3B" ;;
        *) printf 'error: unknown family %s\n' "$f" >&2; exit 1 ;;
      esac
      for vdir in "$base/$fdir"/*/; do
        [[ -d "$vdir" ]] || continue
        printf '%s:%s\n' "$f" "$(basename -- "$vdir")"
        for gguf in "$vdir"/*.gguf; do
          [[ -e "$gguf" ]] && printf '  %s\n' "$(basename -- "$gguf")"
        done
      done
      exit 0 ;;
    --) shift; break ;;
    --*) printf 'Unknown option: %s\n' "$1" >&2; usage >&2; exit 1 ;;
    *) printf 'Unexpected arg: %s (the model is chosen by --profile)\n' "$1" >&2; exit 1 ;;
  esac
done

# ---- profile parsing / family dir ----
[[ "$profile" == *:*:* ]] || {
  printf "error: profile must be <family>:<variant>:<tier>, got '%s'\n" "$profile" >&2
  exit 1; }
family="${profile%%:*}"
rest="${profile#*:}"
variant="${rest%%:*}"
tier="${rest#*:}"
[[ -n "$family" && -n "$variant" && -n "$tier" && "$tier" != *:* ]] || {
  printf "error: profile must be <family>:<variant>:<tier>, got '%s'\n" "$profile" >&2
  exit 1; }
[[ "$variant" != */* ]] || { printf 'error: invalid variant %s\n' "$variant" >&2; exit 1; }
case "$family" in
  qwen3.8) family_dir="Qwen3.8-27B" ;;
  bonsai-2.5) family_dir="Bonsai-2.5-27B" ;;
  qwen4) family_dir="Qwen4-35B-A3B" ;;
  muse-glimmer)
    # Strata has no muse-glimmer build: refuse with the incompatibility code so
    # the router caches it and falls back to llama.cpp on the first request.
    printf 'error: strata does not serve muse-glimmer (no projector support)\n' >&2
    exit 4 ;;
  *) printf "error: unknown family '%s' (want qwen3.8 | bonsai-2.5 | qwen4)\n" "$family" >&2; exit 1 ;;
esac
if [[ ! "$tier" =~ ^([0-9]+)x([0-9]+)k(-vision)?$ ]]; then
  printf "error: unknown tier '%s' (want <slots>x<window>k, e.g. 2x128k)\n" "$tier" >&2
  exit 1
fi
default_slots="${BASH_REMATCH[1]}"
window=$(( BASH_REMATCH[2] * 1024 ))
tier_vision="${BASH_REMATCH[3]:-}"
if (( default_slots < 1 || window < 1024 )); then
  printf "error: invalid geometry in tier '%s'\n" "$tier" >&2; exit 1
fi
slots="${parallel_override:-$default_slots}"
if [[ -n "$ctx_override" ]]; then
  ctx_total="$ctx_override"
else
  ctx_total=$(( window * default_slots ))
fi
alias_id="$family:$variant:$tier"

# ---- memory ceiling ----
# The image sizes the RAM conversation cache from the host's free RAM (40 %,
# then lifts the engine's 8 GiB cap on a big machine); on 64 GiB that inflated
# the 2x192k cache to ~13.5 GiB and the container peaked at 51.5 GB with no
# cgroup limit (measured 2026-12-12). Set the cache and the engine's RAM floor
# explicitly, and give the cgroup a hard ceiling as the backstop. The floor is
# the runtime promise: the engine refuses to park conversations that would
# leave less than that much RAM free. See README "Memory ceiling".
cache_mib="${MODEL_ROUTER_STRATA_CACHE_MIB:-$(( ctx_total / 64 ))}"
(( cache_mib < 2048 )) && cache_mib=2048
(( cache_mib > 8192 )) && cache_mib=8192
cache_floor_mib="${MODEL_ROUTER_STRATA_CACHE_FLOOR_MIB:-8192}"
mem_gib="${MODEL_ROUTER_STRATA_MEMORY_GIB:-$(( 38 + (ctx_total + 65535) / 65536 ))}"
mem_swap_gib="${MODEL_ROUTER_STRATA_MEMORY_SWAP_GIB:-$mem_gib}"
# A caller who sets either value through MODEL_ROUTER_STRATA_SET keeps it.
if [[ " $strata_set " != *" conversation-cache-mib="* ]]; then
  strata_set="$strata_set conversation-cache-mib=$cache_mib"
fi
if [[ " $strata_set " != *" conversation-cache-min-free-mib="* ]]; then
  strata_set="$strata_set conversation-cache-min-free-mib=$cache_floor_mib"
fi
# PLE/n-gram table residency: the other ~20 GiB of the engine's footprint. The
# engine's own policy mlock's the whole table at boot while RAM still looks
# plentiful and never re-evaluates, so those pages sit outside the cgroup and
# starve the parking floor above. mmap keeps them in page cache (reclaimable,
# counted in MemAvailable); ram mlock's them; direct reads from disk. auto
# (default) passes no flag and leaves the choice to the engine policy; an
# install that needs the RAM back sets MODEL_ROUTER_STRATA_PLE_IO=mmap. See
# README "PLE table".
ple_io="${MODEL_ROUTER_STRATA_PLE_IO:-auto}"
case "$ple_io" in
  ram|mmap|direct|auto) ;;
  *) printf 'error: MODEL_ROUTER_STRATA_PLE_IO=%s (want ram|mmap|direct|auto)\n' "$ple_io" >&2; exit 1 ;;
esac
# "auto" passes no flag (engine policy); a caller who pins ple-io through
# MODEL_ROUTER_STRATA_SET keeps their value.
if [[ "$ple_io" != "auto" && " $strata_set " != *" ple-io="* ]]; then
  strata_set="$strata_set ple-io=$ple_io"
fi

# ---- model files ----
models_dir="$MODEL_ROUTER_MODELS_DIR/$family_dir"
variant_dir="$models_dir/$variant"
shopt -s nullglob
body=""
shard2=""
mmproj_src=""
singles=()
for cand in "$variant_dir"/*.gguf; do
  [[ -f "$cand" || -L "$cand" ]] || continue
  lower="${cand,,}"
  if [[ "$lower" == *mmproj* ]]; then
    [[ -z "$mmproj_src" ]] && mmproj_src="$cand"
    continue
  fi
  case "$lower" in
    *-00001-of-00002.gguf) [[ -z "$body" ]] && body="$cand" ;;
    *-00002-of-00002.gguf) [[ -z "$shard2" ]] && shard2="$cand" ;;
    *) singles+=("$cand") ;;
  esac
done
if [[ -z "$body" && ${#singles[@]} -gt 0 ]]; then
  # A sidecar drafter (Qwen3.8 *-mtp.gguf) is not the model; prefer a plain
  # file, but accept the only file there is (Bonsai ships as *-mtp.gguf).
  for cand in "${singles[@]}"; do
    [[ "${cand,,}" == *-mtp.gguf ]] && continue
    body="$cand"; break
  done
  [[ -z "$body" ]] && body="${singles[0]}"
fi

# ---- vision ----
if [[ "$mmproj_mode" == "auto" ]]; then
  if [[ -n "$tier_vision" ]]; then mmproj_mode="on"; else mmproj_mode="off"; fi
fi
case "$mmproj_mode" in
  on|off) ;;
  *) printf 'Unknown --mmproj: %s (want on|off|auto)\n' "$mmproj_mode" >&2; exit 1 ;;
esac

# ---- slot key (before any side effect; works without the image) ----
if [[ "$slot_key_only" == "1" ]]; then
  body_bytes="$(stat -Lc%s -- "$body" 2>/dev/null || printf '0')"
  shard_bytes="$(stat -Lc%s -- "$shard2" 2>/dev/null || printf '0')"
  mmproj_bytes="$(stat -Lc%s -- "$mmproj_src" 2>/dev/null || printf '0')"
  build_id=""
  if command -v docker >/dev/null 2>&1; then
    build_id="$(docker image inspect -f '{{.Id}}' "$docker_image" 2>/dev/null || true)"
  fi
  [[ -z "$build_id" ]] && build_id="$docker_image"
  slot_key_src="engine=strata|image=${build_id}|family=${family}|variant=${variant}|body=$(basename -- "$body"):${body_bytes}|shard2=${shard_bytes}|slots=${slots}|ctx=${ctx_total}|kv=q4_0|fa=on|vision=${mmproj_mode}|mmproj=${mmproj_bytes}|spec=off|drafting=off|set=${strata_set}"
  slot_hash="$(printf '%s' "$slot_key_src" | sha1sum | cut -c1-10)"
  printf 'strata-%s\n' "$slot_hash"
  exit 0
fi

# ---- gates ----
if ! command -v docker >/dev/null 2>&1; then
  printf 'error: docker not found\n' >&2
  exit 2
fi
if ! docker image inspect "$docker_image" >/dev/null 2>&1; then
  printf 'Missing image %s; run: docker pull %s\n' "$docker_image" "$docker_image" >&2
  exit 2
fi
if [[ ! -f "$body" ]]; then
  printf 'Missing model: %s\n' "$variant_dir" >&2
  printf 'Expected a .gguf file for %s under %s.\n' "$alias_id" "$variant_dir" >&2
  exit 2
fi
if [[ "$mmproj_mode" == "on" && ! -f "$mmproj_src" ]]; then
  printf 'Missing mmproj encoder in %s\n' "$variant_dir" >&2
  exit 2
fi

# ---- estimate ----
body_gib="$(awk -v b="$(stat -Lc%s -- "$body")" 'BEGIN { printf "%.1f", b / 1073741824 }')"
if [[ "$estimate_only" == "1" ]]; then
  printf 'Estimate: %s -> Strata (variant %s, %s)\n' "$alias_id" "$variant" "$(basename -- "$body")"
  printf '  weights on disk ~%s GiB; CONTEXT=%s (window %s x %s slot(s)); KV=q4_0; vision=%s\n' \
    "$body_gib" "$ctx_total" "$window" "$slots" "$mmproj_mode"
  printf '  Strata prepares its own pack/prepared files under %s (15-16 GiB per qwen4 variant, first boot).\n' \
    "$MODEL_ROUTER_STRATA_DATA_DIR"
  printf '  Memory: the engine plans its own usage; run it on an idle GPU (~20 GiB free is the measured floor).\n'
  exit 0
fi

# ---- advisory free-VRAM gate ----
if [[ "$vram_check" == "1" ]] && command -v nvidia-smi >/dev/null 2>&1; then
  read -r free_mib total_mib <<< "$(nvidia-smi --query-gpu=memory.free,memory.total \
    --format=csv,noheader,nounits | head -1 | tr -d ' ' | tr ',' ' ' || true)"
  if [[ -n "${free_mib:-}" && -n "${total_mib:-}" ]]; then
    printf 'VRAM: free %d MiB / total %d MiB (Strata needs an idle card; advisory floor %d MiB)\n' \
      "$free_mib" "$total_mib" "$min_free_mib"
    if (( free_mib < min_free_mib )); then
      printf 'warning: only %d MiB free; Strata may fail in prefill. Stop the other engine/runs first.\n' \
        "$free_mib" >&2
      if (( vram_strict == 1 )); then
        printf 'error: free VRAM below MODEL_ROUTER_STRATA_MIN_FREE_MIB=%d (strict)\n' "$min_free_mib" >&2
        exit 3
      fi
    fi
  else
    printf 'warning: nvidia-smi unreadable; skipping the advisory VRAM check\n' >&2
  fi
fi

# ---- stage: container-path symlinks (the image only recognizes mmproj* files) ----
strata_data="$MODEL_ROUTER_STRATA_DATA_DIR"
# docker --cidfile writes the container id here; the router reads it to report
# the cgroup's memory.current/peak/floor in /health.
cid_file="$strata_data/run/container.cid"
stage_dir="$strata_data/stage/$variant"
mkdir -p -- "$stage_dir"
stale=("$stage_dir"/*)
if (( ${#stale[@]} )); then rm -f -- "${stale[@]}"; fi
ln -s -- "/src/$(basename -- "$body")" "$stage_dir/$(basename -- "$body")"
if [[ -n "$shard2" ]]; then
  ln -s -- "/src/$(basename -- "$shard2")" "$stage_dir/$(basename -- "$shard2")"
fi
if [[ "$mmproj_mode" == "on" ]]; then
  # The naming matters: Strata's scanner only treats files starting with
  # "mmproj" as the picture reader. Family launchers keep the upstream name.
  ln -s -- "/src/$(basename -- "$mmproj_src")" "$stage_dir/mmproj-BF16.gguf"
fi

# ---- API key (persisted; the router reads the same file) ----
key_file="$strata_data/api-key"
mkdir -p -- "$strata_data"
if [[ ! -s "$key_file" ]]; then
  umask 077
  key="$(head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n')"
  printf '%s\n' "$key" > "$key_file"
  chmod 600 -- "$key_file" 2>/dev/null || true
fi
api_key="$(tr -d '\r\n' < "$key_file")"

# ---- container name/preset (stable per family/variant/tier) ----
# `strata launch` normalizes preset names to lower case (the files it writes
# are mr-qwen4-ud-iq3_xxs-1x256k.json), so the fast path looks up the same
# name the entrypoint would have written. Text and vision boots keep separate
# presets/configs: the entrypoint rewrites the config of the preset it boots,
# and with the fast path no rewrite happens, so one shared file would always
# be stale for the other mode and every text<->vision swap would fall back.
preset_stem="mr-${alias_id//[^A-Za-z0-9._-]/-}"
[[ "$mmproj_mode" == "on" ]] && preset_stem="${preset_stem}-vision"
preset="${preset_stem:0:60}"
preset="${preset,,}"
family_token="${family_dir,,}"

# ---- fast boot: a tier that is already prepared starts serve.server directly ----
# The image entrypoint re-checks and re-prepares on every start; the direct
# server skips that. Only take it when the saved run config and the prepared
# files exist and describe exactly this boot (context, kv, vision, --set
# flags); anything else goes through the entrypoint, which rewrites them.
boot_mode=entrypoint
config_host="$strata_data/state/strata/launch/$preset.json"
config_image="$config_host.image"
prepared_dir="$strata_data/Strata-data/models/$family_token/prepared/$variant"
image_id=""
if [[ "$fast_boot" == "1" ]]; then
  image_id="$(docker image inspect -f '{{.Id}}' "$docker_image" 2>/dev/null || true)"
fi
# A config is written by the image that prepared the tier: a config left from
# another image may name components that no longer exist. The sidecar records
# the image of the last boot that produced this config; a missing or mismatched
# sidecar means the config's provenance is unknown, so the entrypoint rebuilds
# it (and a mismatch drops the sidecar; the entrypoint writes it back when the
# server is ready).
stale_image=0
if [[ -n "$image_id" && -f "$config_image" && "$(cat "$config_image" 2>/dev/null)" != "$image_id" ]]; then
  rm -f -- "$config_image"
  stale_image=1
fi
if [[ "$fast_boot" == "1" ]] && command -v python3 >/dev/null 2>&1 \
   && [[ -n "$image_id" && "$stale_image" == "0" && -f "$config_image" ]] \
   && [[ -s "$config_host" ]] && compgen -G "$prepared_dir/*.prepared.json" >/dev/null; then
  if python3 - "$config_host" "$ctx_total" "$mmproj_mode" "$strata_data" "$strata_set" <<'PY'
import json, os, sys
path, ctx, mode, data, sets = sys.argv[1:6]
try:
    cfg = json.load(open(path, encoding="utf-8-sig"))
except (OSError, ValueError):
    sys.exit(1)
args = cfg.get("args") or []

def opt(flag):
    return args[args.index(flag) + 1] if flag in args[:-1] else None

def host(p):
    # The container sees /data; the launcher sees the same tree on the host.
    return data + p[len("/data"):] if isinstance(p, str) and p.startswith("/data/") else None

def ok_dir(flag):
    p = host(opt(flag))
    return bool(p) and os.path.isdir(p)

def ok_file(flag):
    p = host(opt(flag))
    return bool(p) and os.path.isfile(p)

tok = host(cfg.get("tokenizer"))
fail = (
    opt("--max-context") != ctx
    or opt("--kv") != "q4_0"
    or ("--vision" in args) != (mode == "on")
    or (mode == "on") != bool(cfg.get("vision"))
    or not ok_dir("--pack")
    or not ok_file("--native")
    or not ok_file("--expert-profile")
    or not tok or not os.path.isdir(tok)
    or any(opt("--" + kv.split("=", 1)[0]) != kv.split("=", 1)[1]
           for kv in sets.split())
)
sys.exit(1 if fail else 0)
PY
  then
    boot_mode=fast
    config_container="/data/state/strata/launch/$(basename -- "$config_host")"
  fi
fi

# One fixed container name per engine: `docker ps`, the operator scripts and
# the router's logs address the same container across boots.
container_name="model-router-strata"

if [[ "$boot_mode" == "fast" ]]; then
  # Same mounts, labels and API key; the entrypoint is replaced so the image
  # does not run `strata launch`. The key travels in the environment, never
  # on the command line.
  docker_args=(
    run --rm --init --gpus all --name "$container_name"
    --ulimit memlock=-1:-1 --ulimit core=0 --shm-size 2g --stop-timeout 120
    --memory "${mem_gib}g" --memory-swap "${mem_swap_gib}g"
    --cidfile "$cid_file"
    -p "127.0.0.1:${port}:${port}"
    -e STRATA_NO_ACQUIRE=1 -e PYTHONUNBUFFERED=1 -e STRATA_API_KEY="$api_key"
    -e STRATA_VHEAD_BITPLANE="$vhead_bitplane"
    -v "$stage_dir:/model:ro,z"
    -v "$variant_dir:/src:ro,z"
    -v "$strata_data:/data:z"
    -w /opt/strata/terminal
    --entrypoint /opt/strata/terminal/python/bin/python3
    --label model-router.engine=strata
    --label model-router.profile="$alias_id"
    --label model-router.mmproj="$mmproj_mode"
    --label model-router.boot=fast
    "$docker_image"
    -m serve.server --engine strata --config "$config_container"
    --host 0.0.0.0 --port "$port" --parallel "$slots"
    --slot-save-path /data/Strata-data/slots
  )
else
  docker_args=(
    run --rm --init --gpus all --name "$container_name"
    --ulimit memlock=-1:-1 --ulimit core=0 --shm-size 2g --stop-timeout 120
    --memory "${mem_gib}g" --memory-swap "${mem_swap_gib}g"
    --cidfile "$cid_file"
    -p "127.0.0.1:${port}:${port}"
    -e MODEL_PATH=/model -e FAMILY="$family_token" -e MODEL="$variant"
    -e CONTEXT="$ctx_total" -e PARALLEL="$slots" -e KV=q4_0
    -e VISION="$mmproj_mode" -e DRAFTING=off -e STRATA_SET="$strata_set"
    -e API_KEY="$api_key" -e PORT="$port" -e TUNE=skip -e PRESET="$preset"
    -e STRATA_VHEAD_BITPLANE="$vhead_bitplane"
    # No weight download: the stage has local files only.
    -e HF_HUB_OFFLINE=1 -e TRANSFORMERS_OFFLINE=1
    -v "$stage_dir:/model:ro,z"
    -v "$variant_dir:/src:ro,z"
    -v "$strata_data:/data:z"
    --label model-router.engine=strata
    --label model-router.profile="$alias_id"
    --label model-router.mmproj="$mmproj_mode"
    --label model-router.boot=entrypoint
    "$docker_image"
  )
fi

if [[ "$dry_run" == "1" ]]; then
  printf 'docker'; printf ' %q' "${docker_args[@]}"; printf '\n'
  exit 0
fi

# A container still holding the fixed name was left by a crash or a killed
# docker client; --rm frees it on a clean exit, so it is not the backend this
# boot expects and would fail the start with "name is already in use". The
# router runs one backend at a time, so dropping it is safe.
if docker container inspect "$container_name" >/dev/null 2>&1; then
  printf 'removing the leftover container %s\n' "$container_name" >&2
  docker rm -f "$container_name" >/dev/null 2>&1 || true
fi

# Remember the image this config boots with (see the sidecar guard above).
if [[ "$boot_mode" == "fast" ]]; then
  printf '%s\n' "$image_id" > "$config_image" 2>/dev/null || true
fi

printf 'Starting Strata (%s, %s, CONTEXT=%s, PARALLEL=%s, vision=%s, boot=%s) at http://%s:%s/v1\n' \
  "$alias_id" "$(basename -- "$body")" "$ctx_total" "$slots" "$mmproj_mode" "$boot_mode" "$host" "$port"

# An entrypoint boot rewrites the tier config (`strata launch` does it before
# serving). Record the image only once the server reports ready: writing the
# sidecar earlier would vouch for a config the failed boot never rewrote.
# The entrypoint's banner ends with "Serving on port ..."; the fast path's
# serve.server prints "ready: ...".
mark_image=0
if [[ "$boot_mode" == "entrypoint" && -n "$image_id" ]]; then mark_image=1; fi

# Map Strata's "these files cannot be used" to exit 4 so the router records the
# incompatibility and falls back immediately instead of retrying the same boot.
# The image reports a fast-fail either as exit 5 ("model type not supported") or
# as exit 2 while validating the catalog names (unknown family/variant/size, as
# it does for the Qwen3.8 and Bonsai names we ship). Both are incompatibilities;
# a genuine missing image/model/encoder never reaches this point (the gates
# above already exited 2) and an OOM/timeout keeps its own code, so it is not
# cached. Everything else keeps the real exit code.
# docker refuses to start when the cidfile from the previous boot still exists.
mkdir -p -- "$(dirname -- "$cid_file")"
rm -f -- "$cid_file"
boot_log="$(mktemp)"
trap 'rm -f -- "$boot_log"' EXIT
set +e
docker "${docker_args[@]}" 2>&1 | tee "$boot_log" | {
  while IFS= read -r line; do
    printf '%s\n' "$line"
    if (( mark_image )) && [[ "$line" == ready:* || "$line" == *"Serving on port "* ]]; then
      printf '%s\n' "$image_id" > "$config_image" 2>/dev/null || true
      mark_image=0
    fi
  done
}
rc="${PIPESTATUS[0]}"
set -e
if (( rc != 0 )) && grep -qiE 'not supported|does not know this model|cannot be used as they are|no model called|no model family called|has no size' "$boot_log"; then
  printf 'strata: these weights are not supported by this engine; the router should use the native engine.\n' >&2
  exit 4
fi
exit "$rc"