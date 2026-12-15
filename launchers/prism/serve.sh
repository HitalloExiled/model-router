#!/usr/bin/env bash
# serve.sh: llama-server launcher for the TERNARY Bonsai 2.5 27B GGUF
# (PrismML fork of llama.cpp, RTX 4090). The prism engine owns this script;
# the model is selected by `--profile bonsai-2.5:PTQ1_0-mtp:<tier>`.
#
# The ternary packs (PTQ1_0/PQ2_0) are Prism-private ggml types: stock
# llama.cpp refuses them and, worse, loads a legacy Q2_0 *without warning*
# and produces garbage. The image gate below is therefore not a convenience.
#
# Usage:
#   serve.sh [--profile bonsai-2.5:PTQ1_0-mtp:<tier>] [--port N] [--host H] [--context N] [--parallel N]
#                   [--estimate] [--dry-run] [--min-headroom MiB]
#                   [--no-vram-check] [--list] [--help] [--slot-key]
#                   [-- <extra llama-server args...>]
#
# The model id is `<family>:<variant>:<tier>`; the tier grammar is
# `<slots>x<window>k` (plus the `-vision` suffix), and nothing else is accepted.
#
# Profiles (ternary weights ~5.95GB leave room for double the GGUF slots):
#   1x256k:  1 slot  256K ctx, q4_0 KV
#   2x256k:  2 slots 256K ctx, q4_0 KV            (two full-window sessions)
#   2x200k:  2 slots 200K ctx, q4_0 KV            (two 200K sessions, MTP fits)
#   3x256k:  3 slots 256K ctx, q4_0 KV            (the 24GB ceiling: 4x256K
#                                                  needs ~25.4 GiB, plus the
#                                                  ~1.5 GiB the desktop holds)
#   3x200k:  3 slots 200K ctx, q4_0 KV            (3 slots with ~4 GiB free)
#   2x128k:  2 slots 128K ctx, q4_0 KV            (= qwen3.8 1x96k parity)
#   4x128k:  4 slots 128K ctx, q4_0 KV            (= 2x qwen3.8 2x128k quota)
#   5x128k:  5 slots 128K ctx, q4_0 KV            (~19.5 GiB with mmproj)
#   6x128k:  6 slots 128K ctx, q4_0 KV            (128K ceiling: 7 would need
#                                                  ~24.2 GiB + desktop)
#   6x64k:   6 slots  64K ctx, q4_0 KV            (64K tier with MTP: ~3.5 GiB
#                                                  free after the draft contexts)
#   8x64k:   8 slots  64K ctx, q4_0 KV            (= 2x qwen3.8 4x64k quota; MTP
#                                                  fits but leaves only ~0.8 GiB)
#   1x64k-vision: 1 slot 64K ctx, q8_0 KV + mmproj
#
# Exit codes: 0 ok, 1 usage, 2 missing image/model, 3 insufficient VRAM,
#             4 wrong runtime (stock llama.cpp image).
set -euo pipefail

export LC_ALL=C LC_NUMERIC=C

# One data root (MODEL_ROUTER_DIR) derives models/ and cache/slots. The router
# passes the resolved paths in; a standalone run defaults to the same root.
: "${MODEL_ROUTER_MODELS_DIR:=${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}/models}"
: "${MODEL_ROUTER_SLOT_CACHE_DIR:=${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}/cache/slots}"

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
# One base for every model; the family/variant path is appended below.
family="bonsai-2.5"
variant="PTQ1_0-mtp"
family_dir="Bonsai-2.5-27B"
gguf_dir_default=""
# Fork build from the external/prism-ml submodule (pin 43f31f4, 30 commits past the
# prism-b12232 tag; first tag with the MTP (draft-mtp) preset was b12128). Never
# point this at a stock ghcr.io/ggml-org image: it loads the legacy Q2_0
# silently and returns garbage.
docker_image="${MODEL_ROUTER_PRISM_IMAGE:-prism:sm89}"
base_file="Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf"
mmproj_file_name="Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf"
mmproj_file=""

usage() {
  cat <<USAGE
usage: $(basename -- "$0") [--profile bonsai-2.5:PTQ1_0-mtp:1x256k|2x256k|2x200k|3x256k|3x200k|2x128k|4x128k|5x128k|6x128k|6x64k|8x64k|1x64k-vision] [--port N]
       [--host H] [--context N] [--parallel N]
       [--estimate] [--dry-run] [--min-headroom MiB] [--no-vram-check]
       [--list] [--help] [--slot-key]
       [-- <extra llama-server args...>]

  --profile bonsai-2.5:PTQ1_0-mtp:<tier>  preset (default: 4x128k)
                            1x256k:  1 slot,  262144 ctx, q4_0 KV
                            2x256k:  2 slots, 262144 ctx, q4_0 KV
                            2x200k:  2 slots, 204800 ctx, q4_0 KV
                            3x256k:  3 slots, 262144 ctx, q4_0 KV
                            3x200k:  3 slots, 204800 ctx, q4_0 KV
                            2x128k:  2 slots, 131072 ctx, q4_0 KV
                            4x128k:  4 slots, 131072 ctx, q4_0 KV
                            5x128k:  5 slots, 131072 ctx, q4_0 KV
                            6x128k:  6 slots, 131072 ctx, q4_0 KV
                            6x64k:   6 slots,  65536 ctx, q4_0 KV
                            8x64k:   8 slots,  65536 ctx, q4_0 KV
                            1x64k-vision: 1 slot, 65536 ctx, q8_0 KV + mmproj
  --port N        listen port (default: 18091)
  --host H        bind host for the log line (container binds 0.0.0.0)
  --context N     override TOTAL context tokens (pool split across slots)
  --parallel N    parallel slots (default: per tier, 1 for 1x256k/1x64k-vision)
  --mmproj on|off|auto  vision encoder: on (1x64k-vision always on),
                        off, or auto=off (router upgrades on first image)
  --estimate      print VRAM estimate for the resolved setup and exit 0
  --dry-run       print the docker command and exit 0
  --min-headroom MiB  refuse to launch when it would leave less than MiB free
                      (default: 2048, env MODEL_ROUTER_MIN_HEADROOM_MIB)
  --no-vram-check skip the VRAM pre-flight gate
  --slot-key      print the slot-cache key for this exact boot geometry and
                  exit 0 (weights, slots, ctx/slot, KV, FA, kv-unified, MTP,
                  mmproj, build). The router names slot dumps with it.
  --list          list available .gguf files and exit 0
  -- <args...>    extra args appended to llama-server

Env:
  MODEL_ROUTER_PRISM_IMAGE    image tag (default: prism:sm89)
  MODEL_ROUTER_MODELS_DIR     base model dir (default:
                        \$MODEL_ROUTER_DIR/models; the launcher appends
                        <FamilyDir>/<variant>). Expected here:
                        \$MODEL_ROUTER_MODELS_DIR/Bonsai-2.5-27B/PTQ1_0-mtp
  MODEL_ROUTER_BONSAI_MTP     MTP speculative decoding: auto (default; on for
                        the profiles that fit with a draft context per slot),
                        on, off
  MODEL_ROUTER_BONSAI_KV_TYPE KV cache type override (experiment): q4_0 (the
                        per-profile default), q8_0, pq2_0m
  MODEL_ROUTER_BONSAI_EXPERIMENT_ENV  KEY=VALUE file with the two overrides
                        above, for A/B runs without a service restart
                        (default: <stack>/experiment.env; git-ignored)
  MODEL_ROUTER_SLOT_CACHE_DIR host dir bound to /slot-cache for slot save/restore
                        (default: \$MODEL_ROUTER_DIR/cache/slots)

Ternary g128 weights: {-1,0,+1} per 128 weights, one FP16 scale. Deployed
size 6.23GB at 1.76 bits/weight, MTP head (blk.64.nextn) included.
KV per-token is q4_0 ~28MiB/1k (same hybrid-attention backbone as Qwen3.8).
USAGE
}

profile="4x128k"
port="${MODEL_ROUTER_BONSAI_PORT:-18091}"
host="127.0.0.1"
ctx_override=""
parallel_slots=""
mmproj_mode="auto"
estimate_only=0
dry_run=0
slot_key_only=0
vram_check=1
# Hard floor on post-launch free VRAM. 2 GiB is the minimum that keeps a 24 GB
# card out of trouble; set MODEL_ROUTER_MIN_HEADROOM_MIB=4096 to enforce the ideal.
min_headroom="${MODEL_ROUTER_MIN_HEADROOM_MIB:-2048}"
if [[ "${MODEL_ROUTER_NO_VRAM_CHECK:-0}" == "1" ]]; then vram_check=0; fi
passthrough=()

# The weights live under the shared base plus the family/variant subdirectory.
resolve_model_dir() {
  printf '%s' "$MODEL_ROUTER_MODELS_DIR/$family_dir/$variant"
}

# Normalize --profile to the tier the case statement keys on. Only the canonical
# `<family>:<variant>:<tier>` form is accepted, so a typo can never boot the
# wrong family or variant.
normalize_profile() {
  local raw="${1:-}"
  [[ "$raw" == *:* ]] || {
    printf "error: profile must be %s:%s:<tier>, got '%s'\n" "$family" "$variant" "$raw" >&2
    exit 1; }
  local f v
  IFS=':' read -r f v profile <<< "$raw"
  [[ "$f" == "$family" ]] || {
    printf "error: profile family '%s' is not %s\n" "$f" "$family" >&2; exit 1; }
  [[ "$v" == "$variant" ]] || {
    printf "error: profile variant '%s' is not %s\n" "$v" "$variant" >&2; exit 1; }
}

while (( $# )); do
  case "$1" in
    --help|-h) usage; exit 0 ;;
    --profile) profile="${2:?--profile needs bonsai-2.5:PTQ1_0-mtp:<tier>}"; shift 2 ;;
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
      for f in "$(resolve_model_dir)"/*.gguf; do
        printf '%s\n' "$(basename -- "$f")"
      done
      exit 0 ;;
    --) shift; while (( $# )); do passthrough+=("$1"); shift; done ;;
    --*) printf 'Unknown option: %s\n' "$1" >&2; usage >&2; exit 1 ;;
    *) printf 'Unexpected arg (no positional MODEL; files are per-profile): %s\n' "$1" >&2; exit 1 ;;
  esac
done

normalize_profile "$profile"
gguf_dir="$(resolve_model_dir)"
# Slot cache: the router saves warm slots here before stopping the backend and
# restores them after the next boot (same weights file only). Bound to the
# container so `--slot-save-path` has a writable directory; the router is the
# only client of the slot API and never proxies it. The Bonsai image must be
# built from prism-b12128+ (checkpoint appendix in the slot file) — the
# current pin 43f31f4 is far past that.
slot_dir="$MODEL_ROUTER_SLOT_CACHE_DIR"
mkdir -p "$slot_dir"
# Multimodal is lazy: the mmproj encoder (+0.63GB resident) loads only for the
# 1x64k-vision tier or an explicit --mmproj on. The router upgrades a running
# text tier in place on the first image request instead.
if [[ "$profile" == "1x64k-vision" || "$mmproj_mode" == "on" ]]; then
  mmproj_file="$gguf_dir/$mmproj_file_name"
elif [[ "$mmproj_mode" != "off" && "$mmproj_mode" != "auto" ]]; then
  printf 'Unknown --mmproj: %s (want on|off|auto)\n' "$mmproj_mode" >&2
  exit 1
fi

# ctx is the TOTAL pool (slots share it split evenly); per-slot = ctx/slots.
case "$profile" in
  1x256k)
    ctx=262144; slots=1; kv_type="q4_0"
    profile_label="1 slot, 262144 total ctx, q4_0 KV" ;;
  2x256k)
    ctx=524288; slots=2; kv_type="q4_0"
    profile_label="2 slots, 262144 ctx each, q4_0 KV" ;;
  2x200k)
    ctx=409600; slots=2; kv_type="q4_0"
    profile_label="2 slots, 204800 ctx each, q4_0 KV" ;;
  3x256k)
    ctx=786432; slots=3; kv_type="q4_0"
    profile_label="3 slots, 262144 ctx each, q4_0 KV" ;;
  3x200k)
    ctx=614400; slots=3; kv_type="q4_0"
    profile_label="3 slots, 204800 ctx each, q4_0 KV" ;;
  2x128k)
    ctx=262144; slots=2; kv_type="q4_0"
    profile_label="2 slots, 131072 ctx each, q4_0 KV" ;;
  4x128k)
    ctx=524288; slots=4; kv_type="q4_0"
    profile_label="4 slots, 131072 ctx each, q4_0 KV" ;;
  5x128k)
    ctx=655360; slots=5; kv_type="q4_0"
    profile_label="5 slots, 131072 ctx each, q4_0 KV" ;;
  6x128k)
    ctx=786432; slots=6; kv_type="q4_0"
    profile_label="6 slots, 131072 ctx each, q4_0 KV" ;;
  6x64k)
    ctx=393216; slots=6; kv_type="q4_0"
    profile_label="6 slots, 65536 ctx each, q4_0 KV" ;;
  8x64k)
    ctx=524288; slots=8; kv_type="q4_0"
    profile_label="8 slots, 65536 ctx each, q4_0 KV" ;;
  1x64k-vision)
    ctx=65536; slots=1; kv_type="q8_0"
    profile_label="1 slot + mmproj, 65536 ctx, q8_0 KV" ;;
  *) printf 'Unknown --profile tier: %s (want 1x256k|2x256k|2x200k|3x256k|3x200k|2x128k|4x128k|5x128k|6x128k|6x64k|8x64k|1x64k-vision)\n' "$profile" >&2; exit 1 ;;
esac
if [[ -n "$parallel_slots" ]]; then slots="$parallel_slots"; fi
if [[ -n "$ctx_override" ]]; then ctx="$ctx_override"; fi

# Experiment overrides. MODEL_ROUTER_BONSAI_KV_TYPE wins; otherwise an optional
# KEY=VALUE file (default experiment.env next to this script, git-ignored) may
# set the KV type and the MTP mode, so an A/B measurement does not need a
# service restart. Only the two whitelisted keys are read; every applied key is
# logged so a forgotten file cannot change a boot silently.
exp_file="${MODEL_ROUTER_BONSAI_EXPERIMENT_ENV:-$root/experiment.env}"
if [[ -f "$exp_file" ]]; then
  while IFS='=' read -r exp_key exp_val || [[ -n "${exp_key:-}" ]]; do
    exp_val="${exp_val%$'\r'}"
    [[ -z "$exp_key" || "$exp_key" == \#* ]] && continue
    case "$exp_key" in
      MODEL_ROUTER_BONSAI_KV_TYPE|MODEL_ROUTER_BONSAI_MTP)
        if [[ -z "${!exp_key:-}" ]]; then
          printf 'warning: %s=%s from %s\n' "$exp_key" "$exp_val" "$exp_file" >&2
          export "$exp_key=$exp_val"
        fi ;;
      *) printf 'warning: ignoring %s in %s\n' "$exp_key" "$exp_file" >&2 ;;
    esac
  done < "$exp_file"
fi
case "${MODEL_ROUTER_BONSAI_KV_TYPE:-}" in
  "") ;;
  q4_0|q8_0|pq2_0m)
    kv_type="$MODEL_ROUTER_BONSAI_KV_TYPE"
    profile_label="${profile_label% * KV} $kv_type KV"
    ;;
  *) printf 'Unknown MODEL_ROUTER_BONSAI_KV_TYPE: %s (want q4_0|q8_0|pq2_0m)\n' \
       "$MODEL_ROUTER_BONSAI_KV_TYPE" >&2
     exit 1 ;;
esac

# MTP resolution moved before the launch-only gates: the slot key must see the
# exact spec mode this boot will use.
mtp_mode="${MODEL_ROUTER_BONSAI_MTP:-auto}"
# MTP gives every slot its own draft context, which the pre-flight estimate
# above does not model: +0.8 to +1.2 GiB per slot, ~+2 to +6 GiB per profile.
# auto is the set whose measured post-boot free VRAM (RTX 4090, 2026-11-26)
# stays above the 2 GiB reserve. Outside it: 3x200k leaves 1.6 GiB, 8x64k
# 0.8 GiB, and 5x128k/3x256k/6x128k fail to load (cudaMalloc OOM).
# 6x64k is the 64K tier that carries MTP with headroom: the measured
# ~0.84 GiB draft cost per slot leaves ~3.5 GiB free (derived from the 8x64k
# and 4x128k measurements; not booted with MTP yet).
mtp_fits="1x256k 2x256k 2x200k 2x128k 4x128k 6x64k 1x64k-vision"
case "$mtp_mode" in
  auto) if [[ " $mtp_fits " == *" $profile "* ]]; then mtp_mode=on; else mtp_mode=off; fi ;;
  on)
    if [[ " $mtp_fits " != *" $profile "* ]]; then
      printf 'warning: MTP does not fit %s (draft contexts push it below the %d MiB reserve or out of VRAM)\n' \
        "$profile" "$min_headroom" >&2
    fi ;;
  off) ;;
  *) printf 'Unknown MODEL_ROUTER_BONSAI_MTP: %s (want on|off|auto)\n' "$mtp_mode" >&2
     exit 1 ;;
esac

# Slot-cache identity: a dump is only valid for the exact KV geometry that
# produced it. In particular 2x200k and 4x128k share the weights file but not
# n_parallel/ctx, so a weights-only name (the old scheme) restored a 2-slot dump
# into a 4-slot boot and llama-server rejected it with n_stream mismatch. The
# key covers every launch input that changes KV layout or the state blob.
if [[ "$slot_key_only" == "1" ]]; then
  weights_bytes="$(stat -c%s -- "$gguf_dir/$base_file" 2>/dev/null || printf '0')"
  build_id=""
  if command -v docker >/dev/null 2>&1; then
    build_id="$(docker image inspect -f '{{ index .Config.Labels "org.prismml.tag" }}' \
      "$docker_image" 2>/dev/null || true)"
  fi
  [[ -z "$build_id" ]] && build_id="$docker_image"
  kvunified=1; (( slots > 1 )) && kvunified=0
  mmproj_flag=off; [[ -n "$mmproj_file" ]] && mmproj_flag=on
  ctx_slot=$(( ctx / slots ))
  slot_key_src="weights=$(basename -- "$base_file"):${weights_bytes}|slots=${slots}|ctx=${ctx_slot}|kvk=${kv_type}|kvv=${kv_type}|fa=on|kvunified=${kvunified}|spec=${mtp_mode}|mmproj=${mmproj_flag}|build=${build_id}"
  slot_hash="$(printf '%s' "$slot_key_src" | sha1sum | cut -c1-10)"
  printf 'bonsai-2.5-%s\n' "$slot_hash"
  exit 0
fi

if ! command -v docker >/dev/null 2>&1; then
  printf 'error: docker not found\n' >&2
  exit 2
fi
if ! docker image inspect "$docker_image" >/dev/null 2>&1; then
  printf 'Missing image %s; build it with: %s/Dockerfile\n' "$docker_image" "$root" >&2
  exit 2
fi
# Refuse a stock llama.cpp image: it would load Q2_0 silently and emit garbage.
if [[ -z "$(docker image inspect -f '{{ index .Config.Labels "org.prismml.ternary" }}' "$docker_image" 2>/dev/null)" ]]; then
  printf 'error: %s is not a PrismML ternary build (missing label org.prismml.ternary)\n' "$docker_image" >&2
  printf 'Stock llama.cpp cannot run PTQ1_0/PQ2_0. Use the fork image.\n' >&2
  exit 4
fi
if [[ ! -f "$gguf_dir/$base_file" ]]; then
  printf 'Missing model: %s\n' "$gguf_dir/$base_file" >&2
  printf 'Download the PTQ1_0 GGUF into %s first.\n' "$gguf_dir" >&2
  exit 2
fi
if [[ -n "$mmproj_file" && ! -f "$mmproj_file" ]]; then
  printf 'Missing mmproj encoder: %s\n' "$mmproj_file" >&2
  exit 2
fi

# Per-token KV estimate (MiB per 1024 tokens) by llama cache type.
# Calibrated 2026-10-30 against this GGUF on the RTX 4090: the qwen35
# backbone is hybrid, KV only exists on 16 of 64 layers
# (full_attention_interval=4), 4 KV heads x 256 dims -> 18 MiB/1k at q4_0.
# Measured: 1x256K + mmproj = 12,222 MiB; 4x128K = 16.5 GiB; 8x64K = 17.0 GiB.
# The old 28/96 numbers overestimated by ~55% and would have wrongly rejected
# the 3x256K profile in the VRAM gate.
#
# pq2_0m packs 36 B / 128 values (half of q4_0's 18 B / 32), but the measured
# net cost on 2x200k (2026-12-02) is 12.8 MiB/1k, not 9: the fork has no native
# pq2 MMA FlashAttention case (only q4_0/q8_0 in fattn-mma-f16.cuh), so the MMA
# prefill path copies K/V to f16 and that scratch (~1.5 GiB at 400K) eats most
# of the saving. Use the measured effective number in the gate, not the block
# ratio, or pq2 boots under-reserve by ~1.5 GiB.
kv_mib_per_1k() {
  case "$1" in
    q8_0) printf '34' ;;
    q4_0) printf '18' ;;
    pq2_0m) printf '12.8' ;;
    *) printf '34' ;;
  esac
}

# required_mib <file> <total_ctx> <kv_type> [extra_weights] [slots] -> "total|weights|kv".
# ctx is the TOTAL pool: slots split it, so KV cost is per token, not per slot.
# Each extra slot adds ~128 MiB of recurrent (SSM) state, measured from the
# 4x128k/8x64k delta (512 MiB across four extra slots).
required_mib() {
  local f="$1" cap="$2" dtype="$3" extra="${4:-}" nslots="${5:-1}"
  local bytes per_1k kv_mib weights_mib overhead total
  bytes="$(stat -c%s -- "$f" 2>/dev/null || wc -c < "$f" | tr -d ' ')"
  if [[ -n "$extra" ]]; then
    bytes=$((bytes + $(stat -c%s -- "$extra" 2>/dev/null || wc -c < "$extra" | tr -d ' ')))
  fi
  per_1k="$(kv_mib_per_1k "$dtype")"
  kv_mib="$(awk -v c="$cap" -v k="$per_1k" \
    'BEGIN { printf "%d", (c / 1024) * k }')"
  weights_mib="$(awk -v b="$bytes" 'BEGIN { printf "%d", (b / 1048576) * 0.99 }')"
  # CUDA context/workspace/graphs (~1.3 GiB) plus per-slot SSM state.
  overhead=$((1536 + nslots * 128))
  total=$((weights_mib + kv_mib + overhead))
  printf '%d|%d|%d' "$total" "$weights_mib" "$kv_mib"
}

estimate="$(required_mib "$gguf_dir/$base_file" "$ctx" "$kv_type" "$mmproj_file" "$slots")"
need_mib="${estimate%%|*}"; rest="${estimate#*|}"
weights_mib="${rest%%|*}"; kv_mib="${rest##*|}"

if [[ "$estimate_only" == "1" ]]; then
  overhead_mib=$((need_mib - weights_mib - kv_mib))
  printf 'Estimate: weights ~%d MiB + kv ~%d MiB (%s %s tokens) + overhead %d MiB = ~%d MiB (%.1f GiB)\n' \
    "$weights_mib" "$kv_mib" "$ctx" "$kv_type" "$overhead_mib" "$need_mib" \
    "$(awk -v m="$need_mib" 'BEGIN { printf "%.1f", m / 1024 }')"
  exit 0
fi

# VRAM pre-flight gate (exit 3 when short).
if [[ "$vram_check" == "1" ]]; then
  if command -v nvidia-smi >/dev/null 2>&1; then
    read -r free_mib total_mib <<< "$(nvidia-smi --query-gpu=memory.free,memory.total \
      --format=csv,noheader,nounits | head -1 | tr -d ' ' | tr ',' ' ' || true)"
    if [[ -n "${free_mib:-}" && -n "${total_mib:-}" ]]; then
      printf 'VRAM: free %d MiB / total %d MiB; need ~%d MiB (weights ~%d + kv ~%d + slots/overhead %d)\n' \
        "$free_mib" "$total_mib" "$need_mib" "$weights_mib" "$kv_mib" \
        "$((need_mib - weights_mib - kv_mib))"
      if (( need_mib > total_mib )); then
        printf 'error: setup needs more than total VRAM\n' >&2
        exit 3
      fi
      if (( need_mib > free_mib )); then
        printf 'error: insufficient free VRAM: %d MiB free, ~%d MiB required\n' \
          "$free_mib" "$need_mib" >&2
        printf 'Free VRAM (another backend resident?) or set MODEL_ROUTER_NO_VRAM_CHECK=1.\n' >&2
        exit 3
      fi
      # Refuse setups that would leave the card with less than the reserve.
      # The estimate is ~0.5-0.8 GiB above the measured footprint, so the
      # real post-boot headroom is a little larger than free - need.
      if (( need_mib + min_headroom > free_mib )); then
        printf 'error: launch would leave %d MiB free, below the %d MiB reserve\n' \
          "$((free_mib - need_mib))" "$min_headroom" >&2
        printf 'Pick a smaller tier, lower MODEL_ROUTER_MIN_HEADROOM_MIB, or set MODEL_ROUTER_NO_VRAM_CHECK=1.\n' >&2
        exit 3
      fi
      if (( need_mib + 4096 > free_mib )); then
        printf 'warning: launch leaves ~%d MiB free (4 GiB ideal)\n' \
          "$((free_mib - need_mib))" >&2
      fi
    else
      printf 'warning: nvidia-smi unreadable; skipping VRAM check\n' >&2
    fi
  else
    printf 'warning: nvidia-smi not found; skipping VRAM check\n' >&2
  fi
fi

model_basename="$(basename -- "$base_file")"
args=(
  -m "/models/$model_basename"
  --alias "$family:$variant:$profile"
  -ngl 99 -c "$ctx" --parallel "$slots"
  --cache-type-k "$kv_type" --cache-type-v "$kv_type"
  -fa on --jinja
  # Keep thinking in `reasoning_content` (the tested agent profile uses this;
  # `auto` can leave the thought inline for some templates).
  --reasoning-format deepseek
  --temp 1.0 --top-p 0.95 --top-k 20 --min-p 0
  --slot-save-path /slot-cache
  --host 0.0.0.0 --port "$port"
)
if [[ -n "$mmproj_file" ]]; then
  args+=(--mmproj "/models/$(basename -- "$mmproj_file")")
fi
if [[ "$mtp_mode" == "on" ]]; then
  # The 2.5 pack ships its own nextn head, so draft-mtp needs no -md.
  args+=(--spec-type draft-mtp --spec-draft-n-min 0 --spec-draft-n-max 3
         --spec-draft-p-min 0)
fi
if (( slots > 1 )); then
  # Independent per-slot KV arenas: a shared unified cache lets one long
  # prompt stall the other slots (the "queueing instead of concurrency" shape).
  args+=(--no-kv-unified)
fi
if (( ${#passthrough[@]} )); then
  args+=("${passthrough[@]}")
fi

# Environment for the container. `docker run` does not inherit the host
# environment, so every llama.cpp getenv() switch has to be passed explicitly.
env_args=()
if [[ "$mtp_mode" == "on" ]]; then
  # Lean prefill for the MTP draft head (Prism b12220+): the held draft batch
  # runs while the target batch computes. Set LLAMA_MTP_PREFILL_LEAN=0 to opt
  # out; unset means on for the tiers that carry MTP.
  env_args+=(-e "LLAMA_MTP_PREFILL_LEAN=${LLAMA_MTP_PREFILL_LEAN:-1}")
fi
if [[ -n "${GGML_CUDA_PREFILL_OPT:-}" ]]; then
  # Opt-in prefill kernels outside Hopper (Ada/RTX 4090 experiment). Unset
  # keeps the build default; outputs can differ in the last bits.
  env_args+=(-e "GGML_CUDA_PREFILL_OPT=$GGML_CUDA_PREFILL_OPT")
fi

# One fixed container name per engine: `docker ps`, the operator scripts and
# the router's logs address the same container across boots.
container_name="model-router-prism"

if [[ "$dry_run" == "1" ]]; then
  printf 'docker run --gpus all --rm --name %s -p 127.0.0.1:%s:%s -v %s:/models:ro -v %s:/slot-cache' \
    "$container_name" "$port" "$port" "$gguf_dir" "$slot_dir"
  printf ' %q' "${env_args[@]}"
  printf ' %s' "$docker_image"
  printf ' %q' "${args[@]}"
  printf '\n'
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

printf 'Starting llama-server Bonsai 2.5 27B ternary (%s, MTP %s) at http://%s:%s/v1\n' \
  "$profile_label" "$mtp_mode" "$host" "$port"
# Loopback publish: the slot API writes files and must not be reachable from
# the LAN; the router is local.
exec docker run --gpus all --rm --init --name "$container_name" -p "127.0.0.1:$port:$port" \
  -v "$gguf_dir:/models:ro" -v "$slot_dir:/slot-cache" \
  "${env_args[@]}" "$docker_image" "${args[@]}"
