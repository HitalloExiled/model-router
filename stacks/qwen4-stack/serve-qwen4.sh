#!/usr/bin/env bash
# serve-qwen4.sh: llama-server launcher for Qwen4-35B-A3B (Unsloth UD quants,
# stock llama.cpp b12973, RTX 4090). Companion to gguf-stack/serve-llama.sh and
# bonsai-stack/serve-bonsai.sh.
#
# The pack is a hybrid MoE: shard 00001 is the GPU body and shard 00002 is the
# Engram (per_layer_token_embd). The launcher keeps the Engram in host RAM with
# `-ot per_layer_token_embd=CPU` + `-lm mmap` + `-lzm on`, so only the first
# shard (~20.5 GB IQ4_XS, ~17.2 GB IQ3_XXS) occupies VRAM. The MTP head is
# embedded in the GGUF; no sidecar is needed.
#
# Usage:
#   serve-qwen4.sh [--profile iq4xs-2x128k|iq3xxs-128k|iq3xxs-200k|iq3xxs-256k]
#                  [--port N] [--host H] [--context N] [--parallel N]
#                  [--mmproj on|off|auto] [--estimate] [--dry-run]
#                  [--min-headroom MiB] [--no-vram-check] [--list] [--help]
#                  [--slot-key] [-- <extra llama-server args...>]
#
# Profiles:
#   iq4xs-2x128k: UD-IQ4_XS,  2 slots, 131072 ctx/slot, q4_0 KV, MTP depth 1,
#                 -ncmoe 16 --moe-cache-mib 2560 (default; 143 t/s, 2.4 GiB free)
#   iq3xxs-128k:  UD-IQ3_XXS, 1 slot,  131072 ctx, q4_0 KV, MTP depth 1
#   iq3xxs-200k:  UD-IQ3_XXS, 1 slot,  204800 ctx, q4_0 KV, MTP depth 1
#   iq3xxs-256k:  UD-IQ3_XXS, 1 slot,  262144 ctx, q4_0 KV, MTP depth 1
#
# Exit codes: 0 ok, 1 usage, 2 missing image/model, 3 insufficient VRAM.
set -euo pipefail

export LC_ALL=C LC_NUMERIC=C

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
models_dir_default="$root/models"
# b12973 (revision 59b7165). Pin by digest: the family keeps its own build so
# the gguf pin (b12464) is not dragged along. BackendManager uses the same
# default; keep them in sync.
docker_image="${MODEL_ROUTER_QWEN4_IMAGE:-ghcr.io/ggml-org/llama.cpp@sha256:aeea46f3c9140f5d63c15a17a3386499980b60ad993b683a562a48417b037085}"

usage() {
  cat <<USAGE
usage: $(basename -- "$0") [--profile iq4xs-2x128k|iq3xxs-128k|iq3xxs-200k|iq3xxs-256k]
       [--port N] [--host H] [--context N] [--parallel N]
       [--mmproj on|off|auto] [--estimate] [--dry-run] [--min-headroom MiB]
       [--no-vram-check] [--list] [--help] [--slot-key]
       [-- <extra llama-server args...>]

  --profile NAME   preset (default: iq4xs-2x128k)
                            iq4xs-2x128k: UD-IQ4_XS,  2 slots, 131072 ctx/slot,
                              q4_0 KV, MTP, -ncmoe 16 + moe-cache 2560 MiB
                            iq3xxs-128k:  UD-IQ3_XXS, 1 slot,  131072 ctx, q4_0
                            iq3xxs-200k:  UD-IQ3_XXS, 1 slot,  204800 ctx, q4_0
                            iq3xxs-256k:  UD-IQ3_XXS, 1 slot,  262144 ctx, q4_0
  --port N        listen port (default: 18092)
  --host H        bind host for the log line (container binds 0.0.0.0)
  --context N     override total context tokens
  --parallel N    parallel slots (default: profile preset)
  --mmproj on|off|auto  vision encoder: on (loads the F16 mmproj),
                        off, or auto=off (router upgrades on first image)
  --estimate      print the VRAM estimate and exit 0
  --dry-run       print the docker command and exit 0
  --min-headroom MiB  refuse to launch when the profile would leave less than
                      MiB free on an idle card (default: 512)
  --no-vram-check skip the VRAM pre-flight gate
  --slot-key      print the slot-cache key for this exact boot geometry and
                  exit 0 (weights, slots, ctx/slot, KV, FA, kv-unified, MTP,
                  mmproj, build, CPU-Engram layout and expert offload). The
                  router names dumps with it.
  --list          list available .gguf files and exit 0
  -- <args...>    extra args appended to llama-server

Env:
  MODEL_ROUTER_QWEN4_IMAGE      image ref (default: server-cuda@sha256:aeea46f3…
                          = b12973)
  MODEL_ROUTER_QWEN4_DIR        model dir: either the Qwen4-35B-A3B root (with
                          UD-IQ4_XS/ and UD-IQ3_XXS/ below it) or a single
                          quant dir (default: <stack>/models)
  MODEL_ROUTER_SLOT_CACHE_DIR   host dir bound to /slot-cache for slot
                          save/restore (default: <stack>/slot-cache)

Measured on the RTX 4090 with the desktop running (2026-12-05), MTP depth 1:
IQ4_XS 2x128K q4_0 roughly 21.8 GB used / 2.4 GiB free, 144 t/s short decode,
prefill 120K in 53 s; IQ3_XXS 128K/200K/256K roughly 20.9/21.9/22.5 GB used,
187/183/135 t/s short decode. Boot with mmap ~6-10 s.
USAGE
}

profile="iq4xs-2x128k"
port="${MODEL_ROUTER_QWEN4_PORT:-18092}"
host="127.0.0.1"
ctx_override=""
parallel_slots=""
mmproj_mode="auto"
estimate_only=0
dry_run=0
slot_key_only=0
vram_check=1
# The measured profiles leave ~1.5 GiB free with the desktop. 512 MiB is the
# floor that still catches a genuinely oversized request without refusing the
# tiers that were measured on this card.
min_headroom="${MODEL_ROUTER_MIN_HEADROOM_MIB:-512}"
if [[ "${MODEL_ROUTER_NO_VRAM_CHECK:-0}" == "1" ]]; then vram_check=0; fi
passthrough=()

models_dir="${MODEL_ROUTER_QWEN4_DIR:-$models_dir_default}"

while (( $# )); do
  case "$1" in
    --help|-h) usage; exit 0 ;;
    --profile) profile="${2:?--profile needs iq4xs-2x128k|iq3xxs-128k|iq3xxs-200k|iq3xxs-256k}"; shift 2 ;;
    --profile=*) profile="${1#--profile=}"; shift ;;
    --port) port="${2:?--port needs a value}"; shift 2 ;;
    --port=*) port="${1#--port=}"; shift ;;
    --host) host="${2:?--host needs a value}"; shift 2 ;;
    --host=*) host="${1#--host=}"; shift ;;
    --context) ctx_override="${2:?--context needs tokens}"; shift 2 ;;
    --context=*) ctx_override="${1#--context=}"; shift ;;
    --parallel) parallel_slots="${2:?--parallel needs slots}"; shift 2 ;;
    --parallel=*) parallel_slots="${1#--parallel=}"; shift ;;
    --mmproj) mmproj_mode="${2:?--mmproj needs on|off|auto}"; shift 2 ;;
    --mmproj=*) mmproj_mode="${1#--mmproj=}"; shift ;;
    --estimate) estimate_only=1; shift ;;
    --slot-key) slot_key_only=1; shift ;;
    --dry-run) dry_run=1; shift ;;
    --min-headroom) min_headroom="${2:?--min-headroom needs MiB}"; shift 2 ;;
    --min-headroom=*) min_headroom="${1#--min-headroom=}"; shift ;;
    --no-vram-check) vram_check=0; shift ;;
    --list)
      shopt -s nullglob
      for f in "$models_dir"/*.gguf "$models_dir"/*/*.gguf; do
        [[ -f "$f" ]] && printf '%s\n' "${f#"$models_dir/"}"
      done
      exit 0 ;;
    --) shift; while (( $# )); do passthrough+=("$1"); shift; done ;;
    --*) printf 'Unknown option: %s\n' "$1" >&2; usage >&2; exit 1 ;;
    *) printf 'Unexpected arg (no positional MODEL; files are per-profile): %s\n' "$1" >&2; exit 1 ;;
  esac
done

# Per-quant directory + first shard. The second shard (Engram) is loaded
# automatically from the same directory and pinned to CPU below.
case "$profile" in
  iq4xs-2x128k)
    subdir="UD-IQ4_XS"
    file_name="Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf"
    ctx=262144; kv_type="q4_0"; default_slots=2
    ncmoe=16; moe_cache_mib=2560
    # 16.77 GiB of the 41 layers are routed experts: 0.409 GiB/layer.
    expert_mib=419
    profile_label="UD-IQ4_XS, 2x128K ctx, q4_0 KV, MTP depth 1, -ncmoe 16, moe-cache 2560 MiB" ;;
  iq3xxs-128k)
    subdir="UD-IQ3_XXS"
    file_name="Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf"
    ctx=131072; kv_type="q4_0"; default_slots=1
    ncmoe=0; moe_cache_mib=0; expert_mib=340
    profile_label="UD-IQ3_XXS, 128K ctx, q4_0 KV, MTP depth 1" ;;
  iq3xxs-200k)
    subdir="UD-IQ3_XXS"
    file_name="Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf"
    ctx=204800; kv_type="q4_0"; default_slots=1
    ncmoe=0; moe_cache_mib=0; expert_mib=340
    profile_label="UD-IQ3_XXS, 200K ctx, q4_0 KV, MTP depth 1" ;;
  iq3xxs-256k)
    subdir="UD-IQ3_XXS"
    file_name="Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf"
    ctx=262144; kv_type="q4_0"; default_slots=1
    ncmoe=0; moe_cache_mib=0; expert_mib=340
    profile_label="UD-IQ3_XXS, 256K ctx, q4_0 KV, MTP depth 1" ;;
  *) printf 'Unknown --profile: %s (want iq4xs-2x128k|iq3xxs-128k|iq3xxs-200k|iq3xxs-256k)\n' "$profile" >&2; exit 1 ;;
esac
slots="${parallel_slots:-$default_slots}"
if [[ -n "$ctx_override" ]]; then ctx="$ctx_override"; fi

# Accept MODEL_ROUTER_QWEN4_DIR pointing at the Qwen4-35B-A3B root (per-quant
# subdir) or straight at a quant dir (the POC layout).
model_dir="$models_dir/$subdir"
file="$model_dir/$file_name"
if [[ ! -f "$file" && -f "$models_dir/$file_name" ]]; then
  model_dir="$models_dir"
  file="$model_dir/$file_name"
fi
mmproj_name="Qwen4-35B-A3B-mmproj-F16.gguf"
slot_dir="${MODEL_ROUTER_SLOT_CACHE_DIR:-$root/slot-cache}"
mkdir -p "$slot_dir"

# Multimodal is lazy: the F16 encoder (~0.9 GB) loads only for an explicit
# --mmproj on or when the router upgrades the tier on the first image.
mmproj_file=""
if [[ "$mmproj_mode" == "on" ]]; then
  mmproj_file="$model_dir/$mmproj_name"
elif [[ "$mmproj_mode" != "off" && "$mmproj_mode" != "auto" ]]; then
  printf 'Unknown --mmproj: %s (want on|off|auto)\n' "$mmproj_mode" >&2
  exit 1
fi

# Slot-cache identity: a dump is valid only for the exact geometry that
# produced it. Include the build and the CPU-Engram layout: changing -ot/lzm
# moves weights between host and device and would invalidate the state.
if [[ "$slot_key_only" == "1" ]]; then
  weights_bytes="$(stat -c%s -- "$file" 2>/dev/null || printf '0')"
  engram_file="${file/00001-of-00002/00002-of-00002}"
  engram_bytes="$(stat -c%s -- "$engram_file" 2>/dev/null || printf '0')"
  build_id=""
  if command -v docker >/dev/null 2>&1; then
    build_id="$(docker image inspect -f '{{ index .Config.Labels "org.opencontainers.image.revision" }}' \
      "$docker_image" 2>/dev/null || true)"
  fi
  [[ -z "$build_id" ]] && build_id="$docker_image"
  kvunified=1; (( slots > 1 )) && kvunified=0
  mmproj_flag=off; [[ -n "$mmproj_file" ]] && mmproj_flag=on
  ctx_slot=$(( ctx / slots ))
  slot_key_src="weights=$(basename -- "$file"):${weights_bytes}|engram=${engram_bytes}|slots=${slots}|ctx=${ctx_slot}|kvk=${kv_type}|kvv=${kv_type}|fa=on|kvunified=${kvunified}|spec=draft-mtp:nmax=1|mmproj=${mmproj_flag}|build=${build_id}|layout=engram-cpu:lzm-on|offload=ncmoe=${ncmoe}:cache=${moe_cache_mib}"
  slot_hash="$(printf '%s' "$slot_key_src" | sha1sum | cut -c1-10)"
  printf 'qwen4-%s\n' "$slot_hash"
  exit 0
fi

if ! command -v docker >/dev/null 2>&1; then
  printf 'error: docker not found\n' >&2
  exit 2
fi
if ! docker image inspect "$docker_image" >/dev/null 2>&1; then
  printf 'Missing image %s; run: docker pull %s\n' "$docker_image" "$docker_image" >&2
  exit 2
fi
if [[ ! -f "$file" ]]; then
  printf 'Missing model: %s\n' "$file" >&2
  printf 'Download the Qwen4-35B-A3B GGUF files into %s first.\n' "$model_dir" >&2
  exit 2
fi
if [[ -n "$mmproj_file" && ! -f "$mmproj_file" ]]; then
  printf 'Missing mmproj encoder: %s\n' "$mmproj_file" >&2
  exit 2
fi

# Per-token KV estimate (MiB per 1024 tokens). Calibrated from the 2026-12-05
# measurements on this card: the qwen4 hybrid backbone costs ~19-20 MiB/1k at
# q4_0. Only the first shard is counted as weights; the Engram shard lives on
# CPU and is not part of VRAM.
kv_mib_per_1k() {
  case "$1" in
    q8_0) printf '30' ;;
    q4_0) printf '20' ;;
    *) printf '30' ;;
  esac
}

# required_mib <file> <total_ctx> <kv_type> <extra_weights> <ncmoe> <cache_mib>
#   -> "total|weights|kv|offload". The body shard carries every routed expert;
# -ncmoe N moves the experts of the first N layers to CPU (expert_mib each)
# and --moe-cache-mib keeps the hot subset back on GPU, so both are applied to
# the resident weights. Without offload this is the original body+KV+overhead.
required_mib() {
  local f="$1" cap="$2" dtype="$3" extra="${4:-}" off="${5:-0}" cache="${6:-0}"
  local bytes per_1k kv_mib weights_mib overhead total offload_mib
  bytes="$(stat -c%s -- "$f" 2>/dev/null || printf '0')"
  if [[ -n "$extra" ]]; then
    bytes=$((bytes + $(stat -c%s -- "$extra" 2>/dev/null || printf '0')))
  fi
  per_1k="$(kv_mib_per_1k "$dtype")"
  kv_mib="$(awk -v c="$cap" -v k="$per_1k" \
    'BEGIN { printf "%d", (c / 1024) * k }')"
  weights_mib="$(awk -v b="$bytes" 'BEGIN { printf "%d", b / 1048576 }')"
  offload_mib=$((off * expert_mib))
  if (( offload_mib > weights_mib )); then offload_mib="$weights_mib"; fi
  weights_mib=$((weights_mib - offload_mib + cache))
  overhead=1536  # CUDA context/workspace/graphs, measured from the POC boots
  total=$((weights_mib + kv_mib + overhead))
  printf '%d|%d|%d|%d' "$total" "$weights_mib" "$kv_mib" "$offload_mib"
}

estimate="$(required_mib "$file" "$ctx" "$kv_type" "$mmproj_file" "$ncmoe" "$moe_cache_mib")"
need_mib="${estimate%%|*}"; rest="${estimate#*|}"
weights_mib="${rest%%|*}"; rest="${rest#*|}"
kv_mib="${rest%%|*}"; offload_mib="${rest##*|}"
body_mib=$((weights_mib + offload_mib - moe_cache_mib))

if [[ "$estimate_only" == "1" ]]; then
  if (( ncmoe > 0 )); then
    printf 'Estimate: body ~%d MiB - offload %d MiB (-ncmoe %d) + moe-cache %d MiB = %d MiB on GPU; kv ~%d MiB (%s %s tokens) + overhead 1536 MiB = ~%d MiB (%.1f GiB); Engram on CPU\n' \
      "$body_mib" "$offload_mib" "$ncmoe" "$moe_cache_mib" "$weights_mib" \
      "$kv_mib" "$ctx" "$kv_type" "$need_mib" \
      "$(awk -v m="$need_mib" 'BEGIN { printf "%.1f", m / 1024 }')"
  else
    printf 'Estimate: body ~%d MiB + kv ~%d MiB (%s %s tokens) + overhead 1536 MiB = ~%d MiB (%.1f GiB); Engram on CPU\n' \
      "$weights_mib" "$kv_mib" "$ctx" "$kv_type" "$need_mib" \
      "$(awk -v m="$need_mib" 'BEGIN { printf "%.1f", m / 1024 }')"
  fi
  exit 0
fi

# VRAM pre-flight gate (exit 3 when the profile cannot fit even an idle card).
if [[ "$vram_check" == "1" ]]; then
  if command -v nvidia-smi >/dev/null 2>&1; then
    read -r free_mib total_mib <<< "$(nvidia-smi --query-gpu=memory.free,memory.total \
      --format=csv,noheader,nounits | head -1 | tr -d ' ' | tr ',' ' ' || true)"
    if [[ -n "${free_mib:-}" && -n "${total_mib:-}" ]]; then
      printf 'VRAM: free %d MiB / total %d MiB; need ~%d MiB (gpu weights ~%d + kv ~%d + overhead 1536)\n' \
        "$free_mib" "$total_mib" "$need_mib" "$weights_mib" "$kv_mib"
      if (( ncmoe > 0 )); then
        printf '      (body ~%d MiB; -ncmoe %d offloads ~%d MiB of experts; moe-cache %d MiB)\n' \
          "$body_mib" "$ncmoe" "$offload_mib" "$moe_cache_mib"
      fi
      if (( need_mib > total_mib )); then
        printf 'error: setup needs more than total VRAM\n' >&2
        exit 3
      fi
      if (( need_mib + min_headroom > total_mib )); then
        printf 'error: setup would leave less than the %d MiB reserve on an idle card\n' \
          "$min_headroom" >&2
        printf 'Pick a smaller context or set MODEL_ROUTER_NO_VRAM_CHECK=1.\n' >&2
        exit 3
      fi
      if (( need_mib > free_mib )); then
        # The measured tiers leave ~1.5 GiB with the desktop; the estimate can
        # exceed the instantaneous free number by a few hundred MiB. Warn and
        # continue instead of refusing a profile measured on this exact card.
        printf 'warning: estimate exceeds current free VRAM by %d MiB; continuing (measured tier fits with the desktop)\n' \
          "$((need_mib - free_mib))" >&2
      fi
      if (( need_mib + 4096 > free_mib )); then
        printf 'warning: launch leaves less than 4 GiB free (expected for this tier)\n' >&2
      fi
    else
      printf 'warning: nvidia-smi unreadable; skipping VRAM check\n' >&2
    fi
  else
    printf 'warning: nvidia-smi not found; skipping VRAM check\n' >&2
  fi
fi

model_basename="$(basename -- "$file")"
args=(
  -m "/models/$model_basename"
  --alias "qwen4-$profile"
  -ngl 99 -c "$ctx" --parallel "$slots"
  --cache-type-k "$kv_type" --cache-type-v "$kv_type"
  -fa on --jinja
  # Engram to host RAM: mmap + lazy-mode on + the tensor override.
  -lm mmap -lzm on -ot per_layer_token_embd=CPU
  --spec-type draft-mtp --spec-draft-n-max 1
  --temp 1.0 --top-p 0.95 --top-k 20 --min-p 0.00
  --slot-save-path /slot-cache
  --host 0.0.0.0 --port "$port"
)
# Expert offload: keep the attention/SSM of every layer on the GPU and move
# the routed experts of the first N layers to the CPU; the moe cache holds the
# hottest expert slices on the GPU. Measured (2026-12-05): -ncmoe 16 frees
# ~6.5 GiB at the cost of ~25% decode, which is what makes 2x128K fit.
if (( ncmoe > 0 )); then
  args+=(-ncmoe "$ncmoe" --moe-cache-mib "$moe_cache_mib")
fi
if [[ -n "$mmproj_file" ]]; then
  args+=(--mmproj "/models/$(basename -- "$mmproj_file")")
fi
if (( ${#passthrough[@]} )); then
  args+=("${passthrough[@]}")
fi

if [[ "$dry_run" == "1" ]]; then
  printf 'docker run --gpus all --rm -p 127.0.0.1:%s:%s -v %s:/models:ro -v %s:/slot-cache %s' \
    "$port" "$port" "$model_dir" "$slot_dir" "$docker_image"
  printf ' %q' "${args[@]}"
  printf '\n'
  exit 0
fi

printf 'Starting llama-server Qwen4-35B-A3B (%s) at http://%s:%s/v1\n' \
  "$profile_label" "$host" "$port"
# Loopback publish: the slot API writes files and must not be reachable from
# the LAN; the router is local.
exec docker run --gpus all --rm --init -p "127.0.0.1:$port:$port" \
  -v "$model_dir:/models:ro" -v "$slot_dir:/slot-cache" \
  "$docker_image" "${args[@]}"