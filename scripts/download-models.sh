#!/usr/bin/env bash
#
# scripts/download-models.sh — fetch every model artifact the stacks serve.
#
# Artifacts land in each stack's models/ (the exact paths the launchers expect),
# so this is the single command to run after a fresh clone. Downloads resume
# with curl -C -, so re-running after an interruption is safe.
#
# Usage:
#   scripts/download-models.sh [gguf|bonsai|qwen4|all]
#
#   gguf          IQ3_S base + MTP + mmproj            (~24 GB)
#   bonsai        Bonsai 2.5 27B PTQ1_0 + mmproj       (~6.9 GB, ternary)
#   qwen4         Qwen4 IQ4_XS + IQ3_XXS + mmproj      (~50 GB, Engram shared)
#   all           gguf + bonsai + qwen4 (default)
#
# Disk needed for `all`: ~81 GB.
# MODEL_ROUTER_GGUF_DIR / MODEL_ROUTER_BONSAI_DIR / MODEL_ROUTER_QWEN4_DIR
# override a stack individually (the names the serve scripts read); on a machine
# that keeps them elsewhere they come from the gitignored .env at the repo root.
set -euo pipefail

# Machine-local overrides (models/slot paths) live outside the repo.
# shellcheck source=lib/env.sh
. "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/lib/env.sh"

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
parent="$(cd -- "$root/.." && pwd)"

stack() {
  local d
  for d in "$root/stacks/$1" "$root/$1" "$parent/$1" "$parent/model-router/$1"; do
    if [[ -d "$d" ]] && [[ -n "$(ls -A "$d" 2>/dev/null)" ]]; then printf '%s' "$d"; return; fi
  done
  printf '%s' "$parent/$1"
}

gguf_dir="${MODEL_ROUTER_GGUF_DIR:-$(stack gguf-stack)/models}"
bonsai_dir="${MODEL_ROUTER_BONSAI_DIR:-$(stack bonsai-stack)/models}"
qwen4_dir="${MODEL_ROUTER_QWEN4_DIR:-$(stack qwen4-stack)/models}"

fetch() {  # fetch <url> <dest> <label> [bytes]
  local url="$1" dest="$2" label="$3" size="${4:-}"
  mkdir -p -- "$(dirname -- "$dest")"
  printf '==> %s\n' "$label"
  if [[ -n "$size" && -f "$dest" ]]; then
    local have
    have="$(stat -c%s -- "$dest" 2>/dev/null || printf 0)"
    if [[ "$have" == "$size" ]]; then
      printf '    ok (complete): %s\n' "$dest"
      return 0
    fi
  fi
  if ! curl -L -C - --fail --output "$dest" "$url"; then
    printf 'Download failed: %s\nRe-run this script to resume.\n' "$dest" >&2
    exit 1
  fi
  if [[ -n "$size" ]]; then
    local got
    got="$(stat -c%s -- "$dest" 2>/dev/null || printf 0)"
    if [[ "$got" != "$size" ]]; then
      printf 'Size mismatch: %s (got %s, want %s)\n' "$dest" "$got" "$size" >&2
      exit 1
    fi
  fi
  printf '    ok: %s\n' "$dest"
}

get_gguf() {
  local repo="https://huggingface.co/ISTA-DASLab/Qwen3.8-27B-GSQ-RCO-GGUF/resolve/main"
  fetch "$repo/Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf" \
    "$gguf_dir/Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf" \
    "Qwen3.8-27B IQ3_S base (~11 GB)"
  fetch "$repo/Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf" \
    "$gguf_dir/Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf" \
    "Qwen3.8-27B IQ3_S MTP draft (~12 GB)"
  fetch "$repo/mmproj-Qwen3.8-27B-BF16.gguf" \
    "$gguf_dir/mmproj-Qwen3.8-27B-BF16.gguf" \
    "Qwen3.8-27B mmproj BF16 (~0.9 GB)"
}

get_bonsai() {
  # 2.5 ships the MTP head inside the PTQ1_0 pack (blk.64.nextn), so there is
  # no separate draft file to fetch.
  local repo="https://huggingface.co/prism-ml/Ternary-Bonsai-2.5-27B-GGUF/resolve/main"
  fetch "$repo/Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf" \
    "$bonsai_dir/Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf" \
    "Bonsai 2.5 27B ternary PTQ1_0 + MTP head (~5.80 GiB)"
  fetch "$repo/Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf" \
    "$bonsai_dir/Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf" \
    "Bonsai 2.5 27B mmproj Q8_0 (~0.59 GiB)"
}

get_qwen4() {
  # Unsloth Dynamic v3.1. Each quant is two shards: part 1 is the GPU body and
  # part 2 is the Engram (per_layer_token_embd), kept on CPU by the launcher.
  # The Engram shard is byte-identical across quants (same SHA-256, checked
  # 2026-12-07), so it is downloaded once and hardlinked: 11.5 GB saved. The
  # vision projector lives at the repo root as mmproj-F16.gguf and is saved
  # under the name the launcher looks for in each quant dir.
  local repo="https://huggingface.co/unsloth/Qwen4-35B-A3B-GGUF/resolve/main"
  local iq4="$qwen4_dir/UD-IQ4_XS"
  local iq3="$qwen4_dir/UD-IQ3_XXS"
  mkdir -p -- "$iq4" "$iq3"

  fetch "$repo/UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf" \
    "$iq4/Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf" \
    "Qwen4 35B-A3B UD-IQ4_XS body, part 1/2 (~20.5 GB)" 20516282464
  fetch "$repo/UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf" \
    "$iq4/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf" \
    "Qwen4 35B-A3B Engram, part 2/2 (~11.5 GB, shared)" 11520258240
  fetch "$repo/UD-IQ3_XXS/Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf" \
    "$iq3/Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf" \
    "Qwen4 35B-A3B UD-IQ3_XXS body, part 1/2 (~17.2 GB)" 17214963808
  fetch "$repo/mmproj-F16.gguf" \
    "$iq4/Qwen4-35B-A3B-mmproj-F16.gguf" \
    "Qwen4 35B-A3B mmproj F16 (~0.86 GB, shared)" 899283200

  # Hardlinks: the same bytes in both quant dirs without a second copy.
  ln -f -- "$iq4/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf" \
    "$iq3/Qwen4-35B-A3B-UD-IQ3_XXS-00002-of-00002.gguf"
  ln -f -- "$iq4/Qwen4-35B-A3B-mmproj-F16.gguf" \
    "$iq3/Qwen4-35B-A3B-mmproj-F16.gguf"
  printf '    ok: Engram + mmproj hardlinked into %s\n' "$iq3"
}

what="${1:-all}"
case "$what" in
  gguf)          get_gguf ;;
  bonsai)        get_bonsai ;;
  qwen4)         get_qwen4 ;;
  all)           get_gguf; get_bonsai; get_qwen4 ;;
  -h|--help)     sed -n '2,20p' "$0"; exit 0 ;;
  *) printf 'Unknown target: %s (want gguf|bonsai|qwen4|all)\n' "$what" >&2
     exit 1 ;;
esac

printf '\nArtifacts:\n'
du -sh -- "$gguf_dir" "$bonsai_dir" "$qwen4_dir" 2>/dev/null || true
