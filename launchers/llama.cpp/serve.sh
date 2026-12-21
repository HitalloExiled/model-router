#!/usr/bin/env bash
# serve.sh: llama.cpp engine launcher (stock llama.cpp images, RTX 4090).
#
# One script for every family this engine serves. The model is chosen by
# `<family>:<variant>:<tier>`; nothing model-specific is baked into a file name:
#
#   qwen3.8      Qwen3.8-27B GSQ/RCO IQ3_S   (8 tiers)
#   qwen4        Qwen4-35B-A3B UD/GSQ quants (12 variant:tier pairs)
#   muse-glimmer Muse-Glimmer-1.5-30B UD-Q4_K_XL (2 tiers, mmproj on every one)
#
# Usage:
#   serve.sh [--profile <family>:<variant>:<tier>] [--port N] [--host H]
#            [--context N] [--parallel N] [--mmproj on|off|auto]
#            [--estimate] [--dry-run] [--min-headroom MiB] [--no-vram-check]
#            [--list] [--help] [--slot-key] [-- <extra llama-server args...>]
#
# The tier grammar is `<slots>x<window>k` plus the optional `-vision` or
# `-video` suffix.
# Only known family/variant/tier pairs are accepted, so a typo can never boot
# the wrong weights.
#
# Families:
#   qwen3.8: variant IQ3_S-gsq-rco; tiers 1x64k 1x96k 1x200k 1x256k 2x96k
#            2x128k 4x64k 1x64k-vision. MTP draft file + n=3 on 1x64k/1x200k.
#   qwen4:  UD-IQ4_XS:2x128k (default; -ncmoe 16, moe-cache 2560 MiB),
#            UD-IQ3_XXS:{1x128k,1x200k,1x256k},
#            GSQ-RCO-IQ3_XXS:{1x256k,1x384k,1x512k,2x128k,2x192k,2x256k,3x128k,4x128k}.
#            Engram shard stays in host RAM; MTP head is embedded.
#   muse-glimmer: UD-Q4_K_XL:{1x256k,2x128k,1x512k-video}. Dense 30B with the
#            Q4_K_M mmproj always loaded (image and video). 1x256k/2x128k draft
#            with the dflash2 drafter; 1x512k-video drops it to keep ViT prefill
#            headroom. 2x128k is the two-session geometry: same total KV as
#            1x256k (262144), one 5-min 720p clip still fits one slot.
#
# Exit codes: 0 ok, 1 usage, 2 missing image/model, 3 insufficient VRAM.
set -euo pipefail

export LC_ALL=C LC_NUMERIC=C

# One data root (MODEL_ROUTER_DIR) derives models/ and cache/slots. The router
# passes the resolved paths in; a standalone run defaults to the same root.
: "${MODEL_ROUTER_MODELS_DIR:=${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}/models}"
: "${MODEL_ROUTER_SLOT_CACHE_DIR:=${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}/cache/slots}"

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

# Pinned build. The floating :server-cuda tag moves on every upstream build;
# bump this ref deliberately and only when the A/B shows a real gain.
# llama.cpp: b13537 (revision 3e09b633), one image for the whole engine. It is
# the first build with muse-glimmer-1.5 in libmtmd; the A/B on 2026-12-20 showed
# no qwen4/qwen3.8 regression. Rollback: server-cuda-b12973.
llamacpp_image="${MODEL_ROUTER_LLAMACPP_IMAGE:-ghcr.io/ggml-org/llama.cpp@sha256:d940224284b7cff401b03b7b66e322ab76afbccfb09107d1a13f8e256ddface3}"

usage() {
  cat <<USAGE
usage: $(basename -- "$0") [--profile <family>:<variant>:<tier>] [--port N]
       [--host H] [--context N] [--parallel N] [--mmproj on|off|auto]
       [--estimate] [--dry-run] [--min-headroom MiB] [--no-vram-check]
       [--list] [--help] [--slot-key] [-- <extra llama-server args...>]

  --profile id   '<family>:<variant>:<tier>' (default: qwen4:UD-IQ4_XS:2x128k).
                 family: qwen3.8 | qwen4 | muse-glimmer; variant is the level-2
                 directory verbatim; tier is <slots>x<window>k, optionally
                 -vision (qwen3.8) or -video (muse-glimmer).
  --port N       listen port (default: 18090 qwen3.8, 18092 qwen4, 18096 muse)
  --host H       bind host for the log line (container binds 0.0.0.0)
  --context N    override total context tokens
  --parallel N   parallel slots (default: per tier preset)
  --mmproj on|off|auto  vision encoder: on (loads the encoder), off, or
                 auto=off (the router upgrades on the first image)
  --estimate     print the VRAM estimate and exit 0
  --dry-run      print the docker command and exit 0
  --min-headroom MiB  qwen4 only: reserve that must remain free on an idle
                 card (default: 512)
  --no-vram-check skip the VRAM pre-flight gate
  --slot-key     print the slot-cache key for this exact boot geometry and
                 exit 0 (weights, slots, ctx/slot, KV, FA, kv-unified, spec,
                 mmproj, build, CPU-Engram layout and expert offload)
  --list         list available .gguf files for the profile's family
  -- <args...>   extra args appended to llama-server

Env:
  MODEL_ROUTER_LLAMACPP_IMAGE  llama.cpp image, every family (default: b13537 digest)
  MODEL_ROUTER_MODELS_DIR      base model dir (default: \$MODEL_ROUTER_DIR/models;
                               appends <FamilyDir>/<variant>)
  MODEL_ROUTER_SLOT_CACHE_DIR  host dir bound to /slot-cache
                               (default: \$MODEL_ROUTER_DIR/cache/slots)

Measured on the RTX 4090. qwen3.8: q4_0/q8_0 KV calibrated; qwen4: IQ4_XS
2x128K ~21.8 GB used / 2.4 GiB free, 144 t/s short decode; IQ3_XXS 128/200/256K
~20.9/21.9/22.5 GB, 187/183/135 t/s; GSQ-RCO 2x128K 19.2 GiB used / 4.8 GiB
free, 4x128K 22.5 GiB used / ~1.4 GiB free. 5x128K and 4x160K do not load.
muse-glimmer: 1x256k and 2x128k 20.4 GiB with the drafter (129 t/s), 1x512k-video
21.3 GiB without it (48 t/s, room for the ViT prefill). mmproj Q4_K_M is on in
all three. 2x128k has the same KV pool as 1x256k.
USAGE
}

profile="qwen4:UD-IQ4_XS:2x128k"
port=""
host="127.0.0.1"
ctx_override=""
parallel_override=""
mmproj_mode="auto"
estimate_only=0
slots_key_only=0
dry_run=0
vram_check=1
min_headroom="${MODEL_ROUTER_MIN_HEADROOM_MIB:-512}"
if [[ "${MODEL_ROUTER_NO_VRAM_CHECK:-0}" == "1" ]]; then vram_check=0; fi
mtp_n="3"
# Muse's model card is temp 1.0 / top-p 0.95 / top-k 64; the rest were
# calibrated at top-k 20.
top_k=20
passthrough=()

# Parse `<family>:<variant>:<tier>`, reject anything that is not a known pair.
normalize_profile() {
  local raw="${1:-}" f v t
  [[ "$raw" == *:*:* ]] || {
    printf "error: profile must be <family>:<variant>:<tier>, got '%s'\n" "$raw" >&2
    exit 1; }
  IFS=':' read -r f v t <<< "$raw"
  [[ -n "$f" && -n "$v" && -n "$t" && "$t" != *:* ]] || {
    printf "error: profile must be <family>:<variant>:<tier>, got '%s'\n" "$raw" >&2
    exit 1; }
  case "$f" in
    qwen3.8)
      [[ "$v" == "IQ3_S-gsq-rco" ]] || {
        printf "error: qwen3.8 variant is IQ3_S-gsq-rco, got '%s'\n" "$v" >&2
        exit 1; }
      case "$t" in
        1x64k|1x96k|1x200k|1x256k|2x96k|2x128k|4x64k|1x64k-vision) ;;
        *) printf "error: unknown qwen3.8 tier '%s'\n" "$t" >&2; exit 1 ;;
      esac ;;
    qwen4)
      case "$v:$t" in
        UD-IQ4_XS:2x128k|UD-IQ3_XXS:1x128k|UD-IQ3_XXS:1x200k|UD-IQ3_XXS:1x256k|\
        GSQ-RCO-IQ3_XXS:1x256k|GSQ-RCO-IQ3_XXS:1x384k|GSQ-RCO-IQ3_XXS:1x512k|\
        GSQ-RCO-IQ3_XXS:2x128k|GSQ-RCO-IQ3_XXS:2x192k|GSQ-RCO-IQ3_XXS:2x256k|\
        GSQ-RCO-IQ3_XXS:3x128k|GSQ-RCO-IQ3_XXS:4x128k) ;;
        *) printf "error: unknown qwen4 variant:tier '%s:%s'\n" "$v" "$t" >&2; exit 1 ;;
      esac ;;
    muse-glimmer)
      case "$v:$t" in
        UD-Q4_K_XL:1x256k|UD-Q4_K_XL:2x128k|UD-Q4_K_XL:1x512k-video) ;;
        *) printf "error: unknown muse-glimmer variant:tier '%s:%s'\n" "$v" "$t" >&2; exit 1 ;;
      esac ;;
    *) printf "error: family '%s' is not served by llama.cpp (want qwen3.8 | qwen4 | muse-glimmer)\n" "$f" >&2; exit 1 ;;
  esac
  family="$f"; variant="$v"; tier="$t"; alias_id="$f:$v:$t"
}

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
    --slot-key) slots_key_only=1; shift ;;
    --dry-run) dry_run=1; shift ;;
    --min-headroom) min_headroom="${2:?--min-headroom needs MiB}"; shift 2 ;;
    --min-headroom=*) min_headroom="${1#--min-headroom=}"; shift ;;
    --no-vram-check) vram_check=0; shift ;;
    --list) list_only=1; shift ;;
    --) shift; while (( $# )); do passthrough+=("$1"); shift; done ;;
    --*) printf 'Unknown option: %s\n' "$1" >&2; usage >&2; exit 1 ;;
    *) printf 'Unexpected arg (no positional MODEL; files are per-profile): %s\n' "$1" >&2; exit 1 ;;
  esac
done

normalize_profile "$profile"

# Literal family directory under MODEL_ROUTER_MODELS_DIR.
case "$family" in
  qwen3.8) family_dir="Qwen3.8-27B" ;;
  qwen4) family_dir="Qwen4-35B-A3B" ;;
  muse-glimmer) family_dir="Muse-Glimmer-1.5-30B" ;;
esac

if [[ "${list_only:-0}" == "1" ]]; then
  models_dir="$MODEL_ROUTER_MODELS_DIR/$family_dir"
  shopt -s nullglob
  for f in "$models_dir"/*.gguf "$models_dir"/*/*.gguf; do
    [[ -f "$f" ]] && printf '%s\n' "${f#"$models_dir/"}"
  done
  exit 0
fi

# ---- per-family geometry ----
case "$family" in
  qwen3.8)
    docker_image="$llamacpp_image"
    mmproj_name="mmproj-Qwen3.8-27B-BF16.gguf"
    ncmoe=0; moe_cache_mib=0; expert_mib=0
    [[ -n "$port" ]] || port="${MODEL_ROUTER_QWEN38_PORT:-18090}"
    case "$tier" in
      1x64k)
        file_name="Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf"; ctx=65536; kv_type="q4_0"
        spec=(--spec-type draft-mtp --spec-draft-n-max "$mtp_n")
        profile_label="qwen3.8 MTP draft file, 64K context, q4_0 KV, draft-mtp n=$mtp_n";;
      1x96k)
        file_name="Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf"; ctx=98304; kv_type="q8_0"
        spec=()
        profile_label="qwen3.8 base file, 96K context, q8_0 KV";;
      1x200k)
        file_name="Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf"; ctx=204800; kv_type="q4_0"
        spec=(--spec-type draft-mtp --spec-draft-n-max "$mtp_n")
        profile_label="qwen3.8 MTP draft file, 200K context, q4_0 KV, draft-mtp n=$mtp_n";;
      1x256k)
        file_name="Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf"; ctx=262144; kv_type="q4_0"
        spec=()
        profile_label="qwen3.8 base file, 256K context, q4_0 KV, no spec";;
      2x96k)
        file_name="Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf"; ctx=196608; kv_type="q4_0"
        spec=(); default_slots=2
        profile_label="qwen3.8 base file, 2x96K slots, q4_0 KV, no spec";;
      2x128k)
        file_name="Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf"; ctx=262144; kv_type="q4_0"
        spec=(); default_slots=2
        profile_label="qwen3.8 base file, 2x128K slots, q4_0 KV, no spec";;
      4x64k)
        file_name="Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf"; ctx=262144; kv_type="q4_0"
        spec=(); default_slots=4
        profile_label="qwen3.8 base file, 4x64K slots, q4_0 KV, no spec";;
      1x64k-vision)
        file_name="Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf"; ctx=65536; kv_type="q8_0"
        spec=()
        profile_label="qwen3.8 base file + mmproj, 64K context, q8_0 KV, no spec";;
    esac
    default_slots="${default_slots:-1}";;
  qwen4)
    docker_image="$llamacpp_image"
    mmproj_name="Qwen4-35B-A3B-mmproj-F16.gguf"
    [[ -n "$port" ]] || port="${MODEL_ROUTER_QWEN4_PORT:-18092}"
    case "$variant:$tier" in
      UD-IQ4_XS:2x128k)
        file_name="Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf"
        ctx=262144; kv_type="q4_0"; default_slots=2
        ncmoe=16; moe_cache_mib=2560; expert_mib=419
        profile_label="qwen4 UD-IQ4_XS, 2x128K ctx, q4_0 KV, MTP, -ncmoe 16, moe-cache 2560 MiB";;
      UD-IQ3_XXS:1x128k)
        file_name="Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf"
        ctx=131072; kv_type="q4_0"; default_slots=1
        ncmoe=0; moe_cache_mib=0; expert_mib=340
        profile_label="qwen4 UD-IQ3_XXS, 128K ctx, q4_0 KV, MTP";;
      UD-IQ3_XXS:1x200k)
        file_name="Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf"
        ctx=204800; kv_type="q4_0"; default_slots=1
        ncmoe=0; moe_cache_mib=0; expert_mib=340
        profile_label="qwen4 UD-IQ3_XXS, 200K ctx, q4_0 KV, MTP";;
      UD-IQ3_XXS:1x256k)
        file_name="Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf"
        ctx=262144; kv_type="q4_0"; default_slots=1
        ncmoe=0; moe_cache_mib=0; expert_mib=340
        profile_label="qwen4 UD-IQ3_XXS, 256K ctx, q4_0 KV, MTP";;
      GSQ-RCO-IQ3_XXS:*)
        file_name="Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf"
        kv_type="q4_0"; ncmoe=0; moe_cache_mib=0; expert_mib=0
        case "$tier" in
          1x256k) ctx=262144; default_slots=1 ;;
          1x384k) ctx=393216; default_slots=1 ;;
          1x512k) ctx=524288; default_slots=1 ;;
          2x128k) ctx=262144; default_slots=2 ;;
          2x192k) ctx=393216; default_slots=2 ;;
          2x256k) ctx=524288; default_slots=2 ;;
          3x128k) ctx=393216; default_slots=3 ;;
          4x128k) ctx=524288; default_slots=4 ;;
        esac
        profile_label="qwen4 GSQ-RCO IQ3_XXS (3.25 bpw), $tier, q4_0 KV, MTP, all experts on GPU";;
    esac
    spec=(--spec-type draft-mtp --spec-draft-n-max 1);;
  muse-glimmer)
    docker_image="$llamacpp_image"
    mmproj_name="mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf"
    draft_name="dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf"
    ncmoe=0; moe_cache_mib=0; expert_mib=0
    top_k=64
    [[ -n "$port" ]] || port="${MODEL_ROUTER_MUSE_PORT:-18096}"
    case "$tier" in
      1x256k)
        file_name="Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf"
        ctx=262144; kv_type="q4_0"; default_slots=1
        spec=(--spec-type draft-dflash2 --spec-draft-n-max 15)
        profile_label="muse-glimmer UD-Q4_K_XL, 256K ctx, q4_0 KV, dflash2 n=15, mmproj";;
      2x128k)
        # Same KV pool as 1x256k split into two arenas (the <family> != qwen4
        # branch below emits --no-kv-unified): two concurrent sessions, 128K
        # each, and one 5-min 720p clip (78k tokens) still fits a slot.
        file_name="Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf"
        ctx=262144; kv_type="q4_0"; default_slots=2
        spec=(--spec-type draft-dflash2 --spec-draft-n-max 15)
        profile_label="muse-glimmer UD-Q4_K_XL, 2x128K slots, q4_0 KV, dflash2 n=15, mmproj";;
      1x512k-video)
        file_name="Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf"
        ctx=524288; kv_type="q4_0"; default_slots=1
        spec=()
        profile_label="muse-glimmer UD-Q4_K_XL, 512K ctx (video), q4_0 KV, no draft, mmproj";;
    esac;;
esac

slots="${parallel_override:-$default_slots}"
if [[ -n "$ctx_override" ]]; then ctx="$ctx_override"; fi
model_dir="$MODEL_ROUTER_MODELS_DIR/$family_dir/$variant"
file="$model_dir/$file_name"
slot_dir="$MODEL_ROUTER_SLOT_CACHE_DIR"
mkdir -p "$slot_dir"

# Multimodal is lazy: the encoder loads only for 1x64k-vision or an explicit
# --mmproj on; the router upgrades a running text tier on the first image.
# muse-glimmer is the exception: image and video are the reason it exists, so
# every tier keeps the mmproj unless --mmproj off says otherwise.
mmproj_file=""
if [[ "$tier" == "1x64k-vision" || "$mmproj_mode" == "on" \
   || ( "$family" == "muse-glimmer" && "$mmproj_mode" != "off" ) ]]; then
  mmproj_file="$model_dir/$mmproj_name"
elif [[ "$mmproj_mode" != "off" && "$mmproj_mode" != "auto" ]]; then
  printf 'Unknown --mmproj: %s (want on|off|auto)\n' "$mmproj_mode" >&2
  exit 1
fi

# Slot-cache identity: a dump is valid only for the exact KV geometry that
# produced it. qwen4 also covers the CPU-Engram layout and expert offload,
# because moving weights between host and device invalidates the state.
if [[ "$slots_key_only" == "1" ]]; then
  build_id=""
  if command -v docker >/dev/null 2>&1; then
    build_id="$(docker image inspect -f '{{ index .Config.Labels "org.opencontainers.image.revision" }}' \
      "$docker_image" 2>/dev/null || true)"
  fi
  [[ -z "$build_id" ]] && build_id="$docker_image"
  kvunified=1; (( slots > 1 )) && kvunified=0
  mmproj_flag=off; [[ -n "$mmproj_file" ]] && mmproj_flag=on
  ctx_slot=$(( ctx / slots ))
  spec_id="none"
  if (( ${#spec[@]} > 0 )); then
    case "$family" in
      qwen4) spec_id="draft-mtp:nmax=1" ;;
      muse-glimmer) spec_id="draft-dflash2:nmax=15" ;;
      *) spec_id="draft-mtp:nmax=$mtp_n" ;;
    esac
  fi
  if [[ "$family" == "qwen4" ]]; then
    # -L: the Engram shard is a symlink whose target selects the n-gram table
    # (Q8_0 vs BF16); without -L both tables collapse to the same key.
    weights_bytes="$(stat -Lc%s -- "$file" 2>/dev/null || printf '0')"
    engram_file="${file/00001-of-00002/00002-of-00002}"
    engram_bytes="$(stat -Lc%s -- "$engram_file" 2>/dev/null || printf '0')"
    slot_key_src="weights=$(basename -- "$file"):${weights_bytes}|engram=${engram_bytes}|slots=${slots}|ctx=${ctx_slot}|kvk=${kv_type}|kvv=${kv_type}|fa=on|kvunified=${kvunified}|spec=${spec_id}|mmproj=${mmproj_flag}|build=${build_id}|layout=engram-cpu:lzm-on|offload=ncmoe=${ncmoe}:cache=${moe_cache_mib}"
  else
    weights_bytes="$(stat -c%s -- "$file" 2>/dev/null || printf '0')"
    slot_key_src="weights=$(basename -- "$file"):${weights_bytes}|slots=${slots}|ctx=${ctx_slot}|kvk=${kv_type}|kvv=${kv_type}|fa=on|kvunified=${kvunified}|spec=${spec_id}|mmproj=${mmproj_flag}|build=${build_id}"
  fi
  slot_hash="$(printf '%s' "$slot_key_src" | sha1sum | cut -c1-10)"
  printf '%s-%s\n' "$family" "$slot_hash"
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
  printf 'Download the %s GGUF files into %s first.\n' "$family" "$model_dir" >&2
  exit 2
fi
if [[ -n "$mmproj_file" && ! -f "$mmproj_file" ]]; then
  printf 'Missing mmproj encoder: %s\n' "$mmproj_file" >&2
  exit 2
fi

# The drafter is a second GGUF beside the weights; -ngld 999 keeps every draft
# layer on the GPU. -md is appended only after the slot key has been answered,
# which must stay available before any file exists.
if [[ "$family" == "muse-glimmer" ]] && (( ${#spec[@]} > 0 )); then
  draft_file="$model_dir/$draft_name"
  if [[ ! -f "$draft_file" ]]; then
    printf 'Missing draft model: %s\n' "$draft_file" >&2
    exit 2
  fi
  spec+=(-md "/models/$(basename -- "$draft_file")" -ngld 999)
fi

# Per-token KV estimate (MiB per 1024 tokens) by llama cache type. qwen3.8
# calibrated 2026-10-15; qwen4 calibrated 2026-12-05/08 (14 covers the whole
# 2x128K..1x512K envelope; the hybrid backbone costs more on a single long slot).
kv_mib_per_1k() {
  if [[ "$family" == "qwen4" ]]; then
    case "$1" in
      q8_0) printf '30' ;;
      q4_0) printf '14' ;;
      *) printf '30' ;;
    esac
  else
    case "$1" in
      q8_0) printf '96' ;;
      q4_0) printf '28' ;;
      *) printf '96' ;;
    esac
  fi
}

# qwen3.8: required_mib <file> <total_ctx> <kv_type> [extra_weights] [draft_0/1]
#   -> "total|weights|kv|draft". Draft KV is ~1/28 of target.
required_mib_q38() {
  local f="$1" cap="$2" dtype="$3" extra="${4:-}" draft="${5:-0}"
  local bytes per_1k kv_mib draft_mib weights_mib overhead total
  bytes="$(stat -c%s -- "$f" 2>/dev/null || wc -c < "$f" | tr -d ' ')"
  if [[ -n "$extra" ]]; then
    bytes=$((bytes + $(stat -c%s -- "$extra" 2>/dev/null || wc -c < "$extra" | tr -d ' ')))
  fi
  per_1k="$(kv_mib_per_1k "$dtype")"
  kv_mib="$(awk -v c="$cap" -v k="$per_1k" 'BEGIN { printf "%d", (c / 1024) * k }')"
  weights_mib="$(awk -v b="$bytes" 'BEGIN { printf "%d", (b / 1048576) * 0.99 }')"
  overhead=1536
  draft_mib=0
  if [[ "$draft" == "1" ]]; then
    draft_mib="$(awk -v k="$kv_mib" 'BEGIN { printf "%d", k / 28 }')"
  fi
  total=$((weights_mib + kv_mib + draft_mib + overhead))
  printf '%d|%d|%d|%d' "$total" "$weights_mib" "$kv_mib" "$draft_mib"
}

# muse-glimmer: dense 30B with the mmproj and (optionally) the drafter loaded.
# Calibrated 2026-12-20 on the 4090: q4_0 KV grows 5.6 MiB per 1024 tokens
# (2 kv heads, 13 global layers) and the drafter costs ~2.6 GiB, not its 1.75
# GiB file (it allocates its own compute graph). Measured idle: 17,883 MiB at
# 256K without the drafter, 20,413 MiB with it, 19,313 / 22,001 MiB at 512K.
# overhead 256 covers fragmentation only; model and mmproj count at file size.
required_mib_muse() {
  local cap="$1"
  local kv_mib weights_mib extra_mib total
  kv_mib="$(awk -v c="$cap" 'BEGIN { printf "%d", (c / 1024) * 5.6 }')"
  weights_mib=$(($(stat -c%s -- "$file" 2>/dev/null || printf '0') / 1048576))
  extra_mib=0
  if [[ -n "$mmproj_file" ]]; then
    extra_mib=$((extra_mib + $(stat -c%s -- "$mmproj_file") / 1048576))
  fi
  if (( ${#spec[@]} > 0 )); then
    extra_mib=$((extra_mib + 2600))
  fi
  total=$((weights_mib + kv_mib + extra_mib + 256))
  printf '%d|%d|%d|%d' "$total" "$weights_mib" "$kv_mib" "$extra_mib"
}

# qwen4: required_mib <file> <total_ctx> <kv_type> <extra_weights> <ncmoe> <cache>
#   -> "total|weights|kv|offload". -ncmoe N moves the experts of the first N
# layers to CPU (expert_mib each) and --moe-cache-mib keeps hot slices on GPU.
required_mib_q4() {
  local f="$1" cap="$2" dtype="$3" extra="${4:-}" off="${5:-0}" cache="${6:-0}"
  local bytes per_1k kv_mib weights_mib overhead total offload_mib
  bytes="$(stat -c%s -- "$f" 2>/dev/null || printf '0')"
  if [[ -n "$extra" ]]; then
    bytes=$((bytes + $(stat -c%s -- "$extra" 2>/dev/null || printf '0')))
  fi
  per_1k="$(kv_mib_per_1k "$dtype")"
  kv_mib="$(awk -v c="$cap" -v k="$per_1k" 'BEGIN { printf "%d", (c / 1024) * k }')"
  weights_mib="$(awk -v b="$bytes" 'BEGIN { printf "%d", b / 1048576 }')"
  offload_mib=$((off * expert_mib))
  if (( offload_mib > weights_mib )); then offload_mib="$weights_mib"; fi
  weights_mib=$((weights_mib - offload_mib + cache))
  overhead=1024
  total=$((weights_mib + kv_mib + overhead))
  printf '%d|%d|%d|%d' "$total" "$weights_mib" "$kv_mib" "$offload_mib"
}

if [[ "$family" == "qwen4" ]]; then
  estimate="$(required_mib_q4 "$file" "$ctx" "$kv_type" "$mmproj_file" "$ncmoe" "$moe_cache_mib")"
  need_mib="${estimate%%|*}"; rest="${estimate#*|}"
  weights_mib="${rest%%|*}"; rest="${rest#*|}"
  kv_mib="${rest%%|*}"; offload_mib="${rest##*|}"
  body_mib=$((weights_mib + offload_mib - moe_cache_mib))
  if [[ "$estimate_only" == "1" ]]; then
    if (( ncmoe > 0 )); then
      printf 'Estimate: body ~%d MiB - offload %d MiB (-ncmoe %d) + moe-cache %d MiB = %d MiB on GPU; kv ~%d MiB (%s %s tokens) + overhead 1024 MiB = ~%d MiB (%.1f GiB); Engram on CPU\n' \
        "$body_mib" "$offload_mib" "$ncmoe" "$moe_cache_mib" "$weights_mib" \
        "$kv_mib" "$ctx" "$kv_type" "$need_mib" \
        "$(awk -v m="$need_mib" 'BEGIN { printf "%.1f", m / 1024 }')"
    else
      printf 'Estimate: body ~%d MiB + kv ~%d MiB (%s %s tokens) + overhead 1024 MiB = ~%d MiB (%.1f GiB); Engram on CPU\n' \
        "$weights_mib" "$kv_mib" "$ctx" "$kv_type" "$need_mib" \
        "$(awk -v m="$need_mib" 'BEGIN { printf "%.1f", m / 1024 }')"
    fi
    exit 0
  fi
elif [[ "$family" == "muse-glimmer" ]]; then
  estimate="$(required_mib_muse "$ctx")"
  need_mib="${estimate%%|*}"; rest="${estimate#*|}"
  weights_mib="${rest%%|*}"; rest="${rest#*|}"
  kv_mib="${rest%%|*}"; extra_mib="${rest##*|}"
  if [[ "$estimate_only" == "1" ]]; then
    printf 'Estimate: weights ~%d MiB + kv ~%d MiB (%s %s tokens) + mmproj/draft %d MiB + overhead 256 MiB = ~%d MiB (%.1f GiB)\n' \
      "$weights_mib" "$kv_mib" "$ctx" "$kv_type" "$extra_mib" "$need_mib" \
      "$(awk -v m="$need_mib" 'BEGIN { printf "%.1f", m / 1024 }')"
    exit 0
  fi
else
  draft_flag=0; (( ${#spec[@]} > 0 )) && draft_flag=1
  estimate="$(required_mib_q38 "$file" "$ctx" "$kv_type" "$mmproj_file" "$draft_flag")"
  need_mib="${estimate%%|*}"; rest="${estimate#*|}"
  weights_mib="${rest%%|*}"; rest2="${rest#*|}"
  kv_mib="${rest2%%|*}"; draft_mib="${rest2##*|}"
  if [[ "$estimate_only" == "1" ]]; then
    printf 'Estimate: weights ~%d MiB + kv ~%d MiB (x%s slots) + draft ~%d MiB + overhead 1536 MiB = ~%d MiB (%.1f GiB)\n' \
      "$weights_mib" "$kv_mib" "$slots" "$draft_mib" "$need_mib" \
      "$(awk -v m="$need_mib" 'BEGIN { printf "%.1f", m / 1024 }')"
    exit 0
  fi
fi

# VRAM pre-flight gate. qwen3.8 refuses a short card (exit 3); qwen4's measured
# tiers leave ~1.5 GiB with the desktop, so a short instantaneous number warns
# and continues, while an oversized geometry on an idle card still exits 3.
if [[ "$vram_check" == "1" ]]; then
  if command -v nvidia-smi >/dev/null 2>&1; then
    read -r free_mib total_mib <<< "$(nvidia-smi --query-gpu=memory.free,memory.total \
      --format=csv,noheader,nounits | head -1 | tr -d ' ' | tr ',' ' ' || true)"
    if [[ -n "${free_mib:-}" && -n "${total_mib:-}" ]]; then
      printf 'VRAM: free %d MiB / total %d MiB; need ~%d MiB\n' "$free_mib" "$total_mib" "$need_mib"
      if (( ncmoe > 0 )); then
        printf '      (body ~%d MiB; -ncmoe %d offloads ~%d MiB; moe-cache %d MiB)\n' \
          "$body_mib" "$ncmoe" "$offload_mib" "$moe_cache_mib"
      fi
      if (( need_mib > total_mib )); then
        printf 'error: setup needs more than total VRAM\n' >&2
        exit 3
      fi
      if [[ "$family" == "qwen4" || "$family" == "muse-glimmer" ]]; then
        if (( need_mib + min_headroom > total_mib )); then
          printf 'error: setup would leave less than the %d MiB reserve on an idle card\n' \
            "$min_headroom" >&2
          printf 'Pick a smaller context or set MODEL_ROUTER_NO_VRAM_CHECK=1.\n' >&2
          exit 3
        fi
        if (( need_mib > free_mib )); then
          printf 'warning: estimate exceeds current free VRAM by %d MiB; continuing (measured tier fits with the desktop)\n' \
            "$((need_mib - free_mib))" >&2
        fi
      else
        if (( need_mib > free_mib )); then
          printf 'error: insufficient free VRAM: %d MiB free, ~%d MiB required\n' \
            "$free_mib" "$need_mib" >&2
          printf 'Free VRAM (close GPU-hungry apps?) or set MODEL_ROUTER_NO_VRAM_CHECK=1.\n' >&2
          exit 3
        fi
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
  --alias "$alias_id"
  -ngl 99 -c "$ctx" --parallel "$slots"
  --cache-type-k "$kv_type" --cache-type-v "$kv_type"
  -fa on --jinja
)
if [[ "$family" == "qwen4" ]]; then
  # Engram to host RAM: mmap + lazy-mode on + the tensor override.
  args+=(-lm mmap -lzm on -ot per_layer_token_embd=CPU)
fi
if [[ "$family" == "muse-glimmer" ]]; then
  # The measured boot used mmap. Media is the whole point of this family, so a
  # private/LAN URL is allowed too; the verified path is still the data URL.
  args+=(-lm mmap --media-allow-private-urls)
fi
args+=("${spec[@]}")
args+=(--temp 1.0 --top-p 0.95 --top-k "$top_k" --min-p 0.00)
args+=(--slot-save-path /slot-cache --host 0.0.0.0 --port "$port")
if [[ "$family" == "qwen4" ]] && (( ncmoe > 0 )); then
  args+=(-ncmoe "$ncmoe" --moe-cache-mib "$moe_cache_mib")
fi
if [[ -n "$mmproj_file" ]]; then
  args+=(--mmproj "/models/$(basename -- "$mmproj_file")")
fi
if [[ "$family" != "qwen4" ]] && (( slots > 1 )); then
  # Split the -c pool into independent per-slot arenas (qwen3.8 pattern).
  args+=(--no-kv-unified)
fi
if (( ${#passthrough[@]} )); then
  args+=("${passthrough[@]}")
fi

# One fixed container name per engine: `docker ps`, the operator scripts and
# the router's logs address the same container across boots.
container_name="model-router-llama.cpp"

if [[ "$dry_run" == "1" ]]; then
  printf 'docker run --gpus all --rm --name %s -p 127.0.0.1:%s:%s -v %s:/models:ro -v %s:/slot-cache %s' \
    "$container_name" "$port" "$port" "$model_dir" "$slot_dir" "$docker_image"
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

printf 'Starting llama-server %s (%s) at http://%s:%s/v1\n' \
  "$alias_id" "$profile_label" "$host" "$port"
# Loopback publish: the slot API writes files and must not be reachable from
# the LAN; the router is local.
exec docker run --gpus all --rm --init --name "$container_name" -p "127.0.0.1:$port:$port" \
  -v "$model_dir:/models:ro" -v "$slot_dir:/slot-cache" \
  "$docker_image" "${args[@]}"