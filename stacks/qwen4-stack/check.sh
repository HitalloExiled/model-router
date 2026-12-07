#!/usr/bin/env bash
# qwen4-stack check: serve-qwen4.sh syntax, slot key and dry-run forwarding.
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT

bash -n "$root/serve-qwen4.sh"

# Slot key: a dump is valid only for its exact boot geometry. The key must be
# stable, scoped (weights file alone is not enough) and available before the
# image/model gates, because the router asks for it at stop/boot time.
mkdir -p "$tmp/slot-cache"
slot_key() {
  MODEL_ROUTER_QWEN4_DIR="$tmp/no-model" \
    MODEL_ROUTER_SLOT_CACHE_DIR="$tmp/slot-cache" \
    "$root/serve-qwen4.sh" "$@"
}
key="$(slot_key --profile iq4xs-2x128k --slot-key)"
[[ "$key" =~ ^qwen4-[0-9a-f]{10}$ ]]
[[ "$key" == "$(slot_key --profile iq4xs-2x128k --slot-key)" ]]
[[ "$key" != "$(slot_key --profile iq3xxs-128k --slot-key)" ]]
[[ "$key" != "$(slot_key --profile iq4xs-2x128k --parallel 1 --slot-key)" ]]
[[ "$key" != "$(slot_key --profile iq4xs-2x128k --context 524288 --slot-key)" ]]
[[ "$key" != "$(slot_key --profile iq4xs-2x128k --mmproj on --slot-key)" ]]

# File math on stubs (the image inspect is the real gate).
image="$(sed -n 's/^docker_image="${MODEL_ROUTER_QWEN4_IMAGE:-\(.*\)}"$/\1/p' "$root/serve-qwen4.sh")"
image="${image:-ghcr.io/ggml-org/llama.cpp}"
if command -v docker >/dev/null 2>&1 && docker image inspect "$image" >/dev/null 2>&1; then
  mkdir -p "$tmp/gguf/UD-IQ4_XS" "$tmp/gguf/UD-IQ3_XXS"
  truncate -s 20516282464 "$tmp/gguf/UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf"
  truncate -s 11520258240 "$tmp/gguf/UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf"
  truncate -s 899283200 "$tmp/gguf/UD-IQ4_XS/Qwen4-35B-A3B-mmproj-F16.gguf"
  truncate -s 17214963808 "$tmp/gguf/UD-IQ3_XXS/Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf"

  run() {
    MODEL_ROUTER_QWEN4_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
      "$root/serve-qwen4.sh" "$@"
  }

  run --profile iq4xs-2x128k --estimate | grep -qE '~[0-9]+ MiB'
  out="$(run --profile iq4xs-2x128k --dry-run)"
  grep -q -- '--parallel 2' <<<"$out"
  grep -q -- '-ncmoe 16' <<<"$out"
  grep -q -- '--moe-cache-mib 2560' <<<"$out"
  grep -q -- '--spec-type draft-mtp' <<<"$out"
  grep -q -- '--spec-draft-n-max 1' <<<"$out"
  grep -q -- '-ot per_layer_token_embd=CPU' <<<"$out"
  grep -q -- '--slot-save-path /slot-cache' <<<"$out"

  out="$(run --profile iq3xxs-128k --dry-run)"
  grep -q -- '--parallel 1' <<<"$out"
  ! grep -q -- '-ncmoe' <<<"$out"
  out="$(run --profile iq3xxs-256k --dry-run)"
  grep -q -- '-c 262144' <<<"$out"
fi

printf '%s\n' 'qwen4-stack checks passed.'