#!/usr/bin/env bash
# llama.cpp check: serve.sh syntax, profile/tier parsing, slot key, estimate
# and dry-run forwarding for qwen3.8, qwen4 and muse-glimmer.
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT

bash -n "$root/serve.sh"

# ---- slot key: geometry-scoped, stable, available before the image/model
# gates (the router asks at stop/boot time). ----
mkdir -p "$tmp/slot-cache"
slot_key() {
  MODEL_ROUTER_MODELS_DIR="$tmp/no-model" \
    MODEL_ROUTER_SLOT_CACHE_DIR="$tmp/slot-cache" \
    "$root/serve.sh" "$@"
}
k38="$(slot_key --profile qwen3.8:IQ3_S-gsq-rco:1x96k --slot-key)"
[[ "$k38" =~ ^qwen3\.8-[0-9a-f]{10}$ ]]
[[ "$k38" == "$(slot_key --profile qwen3.8:IQ3_S-gsq-rco:1x96k --slot-key)" ]]
# Only <family>:<variant>:<tier> is accepted: no bare tier, no legacy name.
! slot_key --profile 1x96k --slot-key >/dev/null 2>&1
! slot_key --profile range --slot-key >/dev/null 2>&1
! slot_key --profile qwen3.8:IQ3_S-gsq-rco --slot-key >/dev/null 2>&1
# 1x96k and 1x256k share the weights file; ctx makes them different geometries.
[[ "$k38" != "$(slot_key --profile qwen3.8:IQ3_S-gsq-rco:1x256k --slot-key)" ]]
[[ "$k38" != "$(slot_key --profile qwen3.8:IQ3_S-gsq-rco:2x96k --slot-key)" ]]
[[ "$k38" != "$(slot_key --profile qwen3.8:IQ3_S-gsq-rco:1x96k --mmproj on --slot-key)" ]]

k4="$(slot_key --profile qwen4:UD-IQ4_XS:2x128k --slot-key)"
[[ "$k4" =~ ^qwen4-[0-9a-f]{10}$ ]]
[[ "$k4" == "$(slot_key --profile qwen4:UD-IQ4_XS:2x128k --slot-key)" ]]
for tier in 1x256k 1x384k 1x512k 2x128k 2x192k 2x256k 3x128k 4x128k; do
  [[ "$(slot_key --profile "qwen4:GSQ-RCO-IQ3_XXS:$tier" --slot-key)" =~ ^qwen4-[0-9a-f]{10}$ ]]
done
! slot_key --profile iq4xs-2x128k --slot-key >/dev/null 2>&1
! slot_key --profile 2x128k --slot-key >/dev/null 2>&1
! slot_key --profile qwen4:UD-IQ4_XS:200k --slot-key >/dev/null 2>&1
! slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:5x128k --slot-key >/dev/null 2>&1
! slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:1x768k --slot-key >/dev/null 2>&1
# A family from the other engine is not this script's business.
! slot_key --profile bonsai-2.5:PTQ1_0-mtp:1x256k --slot-key >/dev/null 2>&1
[[ "$k4" != "$(slot_key --profile qwen4:UD-IQ3_XXS:1x128k --slot-key)" ]]
[[ "$k4" != "$(slot_key --profile qwen4:UD-IQ4_XS:2x128k --parallel 1 --slot-key)" ]]
[[ "$k4" != "$(slot_key --profile qwen4:UD-IQ4_XS:2x128k --context 524288 --slot-key)" ]]
[[ "$k4" != "$(slot_key --profile qwen4:UD-IQ4_XS:2x128k --mmproj on --slot-key)" ]]
# Same total KV with a different slot split must not collide.
[[ "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:2x128k --slot-key)" != "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:3x128k --slot-key)" ]]
[[ "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:1x384k --slot-key)" != "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:3x128k --slot-key)" ]]
[[ "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:1x512k --slot-key)" != "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:4x128k --slot-key)" ]]
# The 2x256k split holds the same 524,288 total KV as 1x512k/4x128k.
[[ "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:2x256k --slot-key)" != "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:1x512k --slot-key)" ]]
[[ "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:2x256k --slot-key)" != "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:4x128k --slot-key)" ]]

km="$(slot_key --profile muse-glimmer:UD-Q4_K_XL:1x256k --slot-key)"
[[ "$km" =~ ^muse-glimmer-[0-9a-f]{10}$ ]]
[[ "$km" == "$(slot_key --profile muse-glimmer:UD-Q4_K_XL:1x256k --slot-key)" ]]
# The video tier drops the drafter: different state, different key.
[[ "$km" != "$(slot_key --profile muse-glimmer:UD-Q4_K_XL:1x512k-video --slot-key)" ]]
! slot_key --profile muse-glimmer:UD-Q4_K_XL:1x1024k --slot-key >/dev/null 2>&1
! slot_key --profile muse-glimmer:BAD:1x256k --slot-key >/dev/null 2>&1

# ---- image pin (parsed from the script; a tag lookup would not prove the
# exact build is present locally). ----
img="$(sed -n 's/^llamacpp_image="${MODEL_ROUTER_LLAMACPP_IMAGE:-\(.*\)}"$/\1/p' "$root/serve.sh")"
img="${img:-ghcr.io/ggml-org/llama.cpp}"

# ---- qwen3.8 file math (needs the pinned image for the inspect gate) ----
if command -v docker >/dev/null 2>&1 && docker image inspect "$img" >/dev/null 2>&1; then
  mkdir -p -- "$tmp/models/Qwen3.8-27B/IQ3_S-gsq-rco"
  truncate -s 1G "$tmp/models/Qwen3.8-27B/IQ3_S-gsq-rco/Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf"
  truncate -s 12G "$tmp/models/Qwen3.8-27B/IQ3_S-gsq-rco/Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf"
  truncate -s 100M "$tmp/models/Qwen3.8-27B/IQ3_S-gsq-rco/mmproj-Qwen3.8-27B-BF16.gguf"
  run38() {
    MODEL_ROUTER_MODELS_DIR="$tmp/models" MODEL_ROUTER_NO_VRAM_CHECK=1 \
      "$root/serve.sh" "$@"
  }
  run38 --profile qwen3.8:IQ3_S-gsq-rco:1x96k --dry-run | grep -q -- '--alias qwen3.8:IQ3_S-gsq-rco:1x96k'
  run38 --profile qwen3.8:IQ3_S-gsq-rco:1x96k --estimate | grep -q '~11765 MiB'
  run38 --profile qwen3.8:IQ3_S-gsq-rco:2x96k --dry-run | grep -q -- '--no-kv-unified'
  run38 --profile qwen3.8:IQ3_S-gsq-rco:2x128k --dry-run | grep -q -- '--no-kv-unified'
  run38 --profile qwen3.8:IQ3_S-gsq-rco:4x64k --dry-run | grep -q -- '--parallel 4'
  for tier in 1x64k 1x200k; do
    out="$(run38 --profile "qwen3.8:IQ3_S-gsq-rco:$tier" --dry-run)"
    grep -q -- '--spec-type draft-mtp' <<<"$out"
    grep -q -- '--spec-draft-n-max 3' <<<"$out"
  done
  run38 --profile qwen3.8:IQ3_S-gsq-rco:1x256k --dry-run | grep -qv -- '--spec-type'
  # The vision tier loads the encoder even without an explicit flag.
  run38 --profile qwen3.8:IQ3_S-gsq-rco:1x64k-vision --dry-run | grep -q -- '--mmproj'
fi

# ---- qwen4 file math (needs the pinned image for the inspect gate) ----
if command -v docker >/dev/null 2>&1 && docker image inspect "$img" >/dev/null 2>&1; then
  mkdir -p "$tmp/models/Qwen4-35B-A3B/UD-IQ4_XS" "$tmp/models/Qwen4-35B-A3B/UD-IQ3_XXS" "$tmp/models/Qwen4-35B-A3B/GSQ-RCO-IQ3_XXS"
  truncate -s 20516282464 "$tmp/models/Qwen4-35B-A3B/UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf"
  truncate -s 11520258240 "$tmp/models/Qwen4-35B-A3B/UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf"
  truncate -s 899283200 "$tmp/models/Qwen4-35B-A3B/UD-IQ4_XS/Qwen4-35B-A3B-mmproj-F16.gguf"
  truncate -s 17214963808 "$tmp/models/Qwen4-35B-A3B/UD-IQ3_XXS/Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf"
  truncate -s 15537914144 "$tmp/models/Qwen4-35B-A3B/GSQ-RCO-IQ3_XXS/Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf"
  truncate -s 21760487616 "$tmp/models/Qwen4-35B-A3B/GSQ-RCO-IQ3_XXS/Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00002-of-00002.gguf"
  truncate -s 899283200 "$tmp/models/Qwen4-35B-A3B/GSQ-RCO-IQ3_XXS/Qwen4-35B-A3B-mmproj-F16.gguf"

  run4() {
    MODEL_ROUTER_MODELS_DIR="$tmp/models" MODEL_ROUTER_NO_VRAM_CHECK=1 \
      "$root/serve.sh" "$@"
  }

  run4 --profile qwen4:UD-IQ4_XS:2x128k --estimate | grep -qE '~[0-9]+ MiB'
  run4 --profile qwen4:UD-IQ4_XS:2x128k --dry-run | grep -q -- '--alias qwen4:UD-IQ4_XS:2x128k'
  out="$(run4 --profile qwen4:UD-IQ4_XS:2x128k --dry-run)"
  grep -q -- '--name model-router-llama.cpp' <<<"$out"
  grep -q -- '--parallel 2' <<<"$out"
  grep -q -- '-ncmoe 16' <<<"$out"
  grep -q -- '--moe-cache-mib 2560' <<<"$out"
  grep -q -- '--spec-type draft-mtp' <<<"$out"
  grep -q -- '--spec-draft-n-max 1' <<<"$out"
  grep -q -- '-ot per_layer_token_embd=CPU' <<<"$out"
  grep -q -- '--slot-save-path /slot-cache' <<<"$out"

  out="$(run4 --profile qwen4:UD-IQ3_XXS:1x128k --dry-run)"
  grep -q -- '--alias qwen4:UD-IQ3_XXS:1x128k' <<<"$out"
  grep -q -- '--parallel 1' <<<"$out"
  grep -q -- '-c 131072' <<<"$out"
  ! grep -q -- '-ncmoe' <<<"$out"

  # Every GSQ tier is the same shard: ctx is the TOTAL pool and --parallel is
  # the slot count of the tier (2x192k = 393216/2, 3x128k = 393216/3).
  for spec in 1x256k:262144:1 1x384k:393216:1 1x512k:524288:1 \
              2x128k:262144:2 2x192k:393216:2 2x256k:524288:2 \
              3x128k:393216:3 4x128k:524288:4; do
    tier="${spec%%:*}"; rest="${spec#*:}"
    want_ctx="${rest%%:*}"; want_par="${rest##*:}"
    out="$(run4 --profile "qwen4:GSQ-RCO-IQ3_XXS:$tier" --dry-run)"
    grep -q -- "--alias qwen4:GSQ-RCO-IQ3_XXS:$tier" <<<"$out"
    grep -q -- "-c $want_ctx" <<<"$out"
    grep -q -- "--parallel $want_par" <<<"$out"
    ! grep -q -- '-ncmoe' <<<"$out"
    grep -q -- '--spec-type draft-mtp' <<<"$out"
    grep -q -- '-ot per_layer_token_embd=CPU' <<<"$out"
    grep -q -- '--slot-save-path /slot-cache' <<<"$out"
  done

  out="$(run4 --profile qwen4:UD-IQ3_XXS:1x256k --dry-run)"
  grep -q -- '-c 262144' <<<"$out"
fi

# ---- muse-glimmer file math (needs the pinned image for the inspect gate) ----
if command -v docker >/dev/null 2>&1 && docker image inspect "$img" >/dev/null 2>&1; then
  md="$tmp/models/Muse-Glimmer-1.5-30B/UD-Q4_K_XL"
  mkdir -p -- "$md"
  truncate -s 15686273120 "$md/Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf"
  truncate -s 1883987232 "$md/dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf"
  truncate -s 1664293824 "$md/mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf"
  runm() {
    MODEL_ROUTER_MODELS_DIR="$tmp/models" MODEL_ROUTER_NO_VRAM_CHECK=1 \
      "$root/serve.sh" "$@"
  }

  runm --profile muse-glimmer:UD-Q4_K_XL:1x256k --estimate | grep -qE '~[0-9]+ MiB'
  runm --profile muse-glimmer:UD-Q4_K_XL:1x512k-video --estimate | grep -qE '~[0-9]+ MiB'

  out="$(runm --profile muse-glimmer:UD-Q4_K_XL:1x256k --dry-run)"
  grep -q -- '--alias muse-glimmer:UD-Q4_K_XL:1x256k' <<<"$out"
  grep -q -- '-c 262144' <<<"$out"
  grep -q -- '--parallel 1' <<<"$out"
  grep -q -- '--spec-type draft-dflash2' <<<"$out"
  grep -q -- '--spec-draft-n-max 15' <<<"$out"
  grep -q -- '-ngld 999' <<<"$out"
  grep -q -- '-md /models/dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf' <<<"$out"
  # Model-card sampling, not the calibrated top-k 20 of the other families.
  grep -q -- '--top-k 64' <<<"$out"
  grep -q -- '--mmproj /models/mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf' <<<"$out"
  grep -q -- '-lm mmap' <<<"$out"
  grep -q -- '--media-allow-private-urls' <<<"$out"
  grep -q -- '--slot-save-path /slot-cache' <<<"$out"

  out="$(runm --profile muse-glimmer:UD-Q4_K_XL:1x512k-video --dry-run)"
  grep -q -- '-c 524288' <<<"$out"
  grep -q -- '--parallel 1' <<<"$out"
  ! grep -q -- '--spec-type' <<<"$out"
  ! grep -q -- '-md ' <<<"$out"
  grep -q -- '--top-k 64' <<<"$out"
  # Image and video are the reason the family exists: the encoder is default.
  grep -q -- '--mmproj /models/mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf' <<<"$out"

  # 2x128k: same KV pool as 1x256k, split into two per-slot arenas, drafter on.
  runm --profile muse-glimmer:UD-Q4_K_XL:2x128k --estimate | grep -qE '~[0-9]+ MiB'
  out="$(runm --profile muse-glimmer:UD-Q4_K_XL:2x128k --dry-run)"
  grep -q -- '-c 262144' <<<"$out"
  grep -q -- '--parallel 2' <<<"$out"
  grep -q -- '--no-kv-unified' <<<"$out"
  grep -q -- '--spec-type draft-dflash2' <<<"$out"
  grep -q -- '-md /models/dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf' <<<"$out"
  grep -q -- '--top-k 64' <<<"$out"
  grep -q -- '--mmproj /models/mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf' <<<"$out"
  grep -q -- '--slot-save-path /slot-cache' <<<"$out"
  [[ "$km" != "$(slot_key --profile muse-glimmer:UD-Q4_K_XL:2x128k --slot-key)" ]]

  out="$(runm --profile muse-glimmer:UD-Q4_K_XL:1x256k --mmproj off --dry-run)"
  ! grep -q -- '--mmproj' <<<"$out"
fi

printf '%s\n' 'llama.cpp checks passed.'