#!/usr/bin/env bash
#
# scripts/download-models.sh — fetch every model artifact the families serve.
#
# Artifacts land under MODEL_ROUTER_MODELS_DIR, in the family/variant layout the
# launchers expect, so this is the single command to run after a fresh clone.
# Downloads resume with curl -C -, so re-running after an interruption is safe.
#
# Usage:
#   scripts/download-models.sh [qwen38|bonsai|qwen4|gsq|muse|all]
#
#   qwen38        IQ3_S base + MTP + mmproj            (~24 GB)
#   bonsai        Bonsai 2.5 27B PTQ1_0 + mmproj       (~6.9 GB, ternary)
#   qwen4         Qwen4 IQ4_XS + IQ3_XXS + mmproj      (~50 GB, Engram shared)
#   gsq           Qwen4 GSQ-RCO IQ3_XXS + ngram Q8_0   (~37 GB, Strata)
#   muse          Muse Glimmer 1.5 30B UD-Q4_K_XL +
#                 dflash Q4_K_M + mmproj Q4_K_M        (~19.2 GB, image + video)
#   all           qwen38 + bonsai + qwen4 + gsq + muse (default)
#
# Disk needed for `all`: ~137 GB.
# `gsq` is the Strata build: its second file is the n-gram table, linked as
# <quant>-00002-of-00002.gguf; the launcher stages that name as the PLE table.
# Artifacts live under MODEL_ROUTER_MODELS_DIR, which defaults to
# <MODEL_ROUTER_DIR>/models (one data root; the family/variant layout below).
set -euo pipefail

# Machine-local overrides (models/slot paths) live outside the repo.
# shellcheck source=lib/env.sh
. "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/lib/env.sh"

models_dir="${MODEL_ROUTER_MODELS_DIR:-${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}/models}"
qwen38_dir="$models_dir/Qwen3.8-27B/IQ3_S-gsq-rco"
bonsai_dir="$models_dir/Bonsai-2.5-27B/PTQ1_0-mtp"
qwen4_dir="$models_dir/Qwen4-35B-A3B"
muse_dir="$models_dir/Muse-Glimmer-1.5-30B/UD-Q4_K_XL"

usable_sha() {  # usable_sha <path> -> hex digest, or empty
  sha256sum -- "$1" 2>/dev/null | cut -d' ' -f1
}

fetch() {  # fetch <url> <dest> <label> [bytes] [sha256]
  local url="$1" dest="$2" label="$3" size="${4:-}" sha="${5:-}"
  mkdir -p -- "$(dirname -- "$dest")"
  printf '==> %s\n' "$label"
  if [[ -n "$size" && -f "$dest" ]]; then
    local have
    have="$(stat -c%s -- "$dest" 2>/dev/null || printf 0)"
    if [[ "$have" == "$size" ]]; then
      # A same-size in-place update (the Qwen4 MTP weights of 2026-12-07 did
      # exactly that) keeps the size, so the hash is the only freshness check.
      local cur=""
      [[ -n "$sha" ]] && cur="$(usable_sha "$dest")"
      if [[ -z "$sha" ]]; then
        printf '    ok (complete): %s\n' "$dest"
        return 0
      fi
      if [[ "$cur" == "$sha" ]]; then
        printf '    ok (complete + sha256): %s\n' "$dest"
        return 0
      fi
      printf '    sha256 mismatch: re-downloading %s\n' "$dest"
      rm -f -- "$dest"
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
  if [[ -n "$sha" ]]; then
    local got_sha
    got_sha="$(usable_sha "$dest")"
    if [[ "$got_sha" != "$sha" ]]; then
      printf 'SHA-256 mismatch: %s (got %s, want %s)\n' "$dest" "$got_sha" "$sha" >&2
      exit 1
    fi
  fi
  printf '    ok: %s\n' "$dest"
}

get_qwen38() {
  local repo="https://huggingface.co/ISTA-DASLab/Qwen3.8-27B-GSQ-RCO-GGUF/resolve/main"
  fetch "$repo/Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf" \
    "$qwen38_dir/Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf" \
    "Qwen3.8-27B IQ3_S base (~11 GB)"
  fetch "$repo/Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf" \
    "$qwen38_dir/Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf" \
    "Qwen3.8-27B IQ3_S MTP draft (~12 GB)"
  fetch "$repo/mmproj-Qwen3.8-27B-BF16.gguf" \
    "$qwen38_dir/mmproj-Qwen3.8-27B-BF16.gguf" \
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
    "Qwen4 35B-A3B mmproj F16 (~0.86 GB, shared)" 899283200 \
    3805de49141d2695d7d399ec67766b9f9d9b5f7b00050c1f3e78b3793be77ac6

  # Hardlinks: the same bytes in both quant dirs without a second copy.
  ln -f -- "$iq4/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf" \
    "$iq3/Qwen4-35B-A3B-UD-IQ3_XXS-00002-of-00002.gguf"
  ln -f -- "$iq4/Qwen4-35B-A3B-mmproj-F16.gguf" \
    "$iq3/Qwen4-35B-A3B-mmproj-F16.gguf"
  printf '    ok: Engram + mmproj hardlinked into %s\n' "$iq3"
}

get_gsq() {
  # Strata's GSQ-RCO build (ISTA-DASLab). The repo ships only
  # "-00001-of-00002.gguf"; the model card's second file is the n-gram table,
  # which the launcher stages under the -00002-of-00002 name and the Strata
  # engine loads as its PLE table. Link it here, relative, as the card does.
  #
  # Q8_0 and not BF16: the engine locks the PLE table in RAM (21.76 GB for
  # Q8_0, 40.96 GB for BF16). On this 62 GiB host the BF16 table does not fit
  # under the container's memory ceiling, so Q8_0 is the one to fetch.
  #
  # The vision projector is the shared unsloth F16 file the qwen4 target
  # downloads; reuse it so all qwen4 variants keep one inode.
  local repo="https://huggingface.co/ISTA-DASLab/Qwen4-35B-A3B-GSQ-RCO-GGUF/resolve/main"
  local unsloth="https://huggingface.co/unsloth/Qwen4-35B-A3B-GGUF/resolve/main"
  local gsq="$qwen4_dir/GSQ-RCO-IQ3_XXS"
  local mmproj="Qwen4-35B-A3B-mmproj-F16.gguf"
  mkdir -p -- "$gsq/ngram"

  fetch "$repo/Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf" \
    "$gsq/Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf" \
    "Qwen4 35B-A3B GSQ-RCO IQ3_XXS body, part 1/2 (~15.5 GB)" \
    15537914144 6c9edd5ee7913f23bb57160408b0f9c7acf9d92354b84dcaba7bdbc0a0e5b033
  fetch "$repo/ngram/Qwen4-35B-A3B-ngram-Q8_0.gguf" \
    "$gsq/ngram/Qwen4-35B-A3B-ngram-Q8_0.gguf" \
    "Qwen4 GSQ-RCO n-gram table Q8_0 (~21.8 GB, part 2/2 = PLE)" \
    21760487616 537fac733dd303202d4d13e517fd27eb0726b4e6452a45ae6540fa5db067ba0e

  if [[ ! -f "$gsq/$mmproj" ]]; then
    if [[ -f "$qwen4_dir/UD-IQ4_XS/$mmproj" ]]; then
      ln -f -- "$qwen4_dir/UD-IQ4_XS/$mmproj" "$gsq/$mmproj"
    else
      fetch "$unsloth/mmproj-F16.gguf" "$gsq/$mmproj" \
        "Qwen4 35B-A3B mmproj F16 (~0.86 GB, shared)" 899283200 \
        3805de49141d2695d7d399ec67766b9f9d9b5f7b00050c1f3e78b3793be77ac6
    fi
  fi

  ln -sfn -- "ngram/Qwen4-35B-A3B-ngram-Q8_0.gguf" \
    "$gsq/Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00002-of-00002.gguf"
  printf '    ok: n-gram table linked as part 2/2\n'
}

get_muse() {
  # One Unsloth repo holds the UD quants, the dflash2 drafter and the mmproj.
  # Both tiers share the weights; the drafter serves the general 1x256k/2x128k
  # tiers and the 1x512k-video tier boots without it. The mmproj is mandatory:
  # every Muse tier is multimodal (image and video), there is no text-only tier.
  local repo="https://huggingface.co/unsloth/Muse-Glimmer-1.5-30B-GGUF/resolve/main"
  fetch "$repo/Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf" \
    "$muse_dir/Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf" \
    "Muse Glimmer 1.5 30B UD-Q4_K_XL body (~14.6 GiB)" \
    15686273120 638bff03d01a73b9a6efb869f8044e629f42664e947d1fc41956cdc192d584fa
  fetch "$repo/dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf" \
    "$muse_dir/dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf" \
    "Muse Glimmer dflash2 drafter Q4_K_M (~1.75 GiB)" \
    1883987232 06617fd223cfaaa9ced6eb06d926a63e28b91f3ddfe9601de39933203f0e4be9
  fetch "$repo/mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf" \
    "$muse_dir/mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf" \
    "Muse Glimmer mmproj Q4_K_M, image + video (~1.55 GiB)" \
    1664293824 117d56155de6e58119cc05d29ec1a7a9870c27430ec519648c3323bd3179a629
}

what="${1:-all}"
case "$what" in
  qwen38)        get_qwen38 ;;
  bonsai)        get_bonsai ;;
  qwen4)         get_qwen4 ;;
  gsq)           get_gsq ;;
  muse)          get_muse ;;
  all)           get_qwen38; get_bonsai; get_qwen4; get_gsq; get_muse ;;
  -h|--help)     sed -n '2,22p' "$0"; exit 0 ;;
  *) printf 'Unknown target: %s (want qwen38|bonsai|qwen4|gsq|muse|all)\n' "$what" >&2
     exit 1 ;;
esac

printf '\nArtifacts:\n'
du -sh -- "$qwen38_dir" "$bonsai_dir" "$qwen4_dir" "$muse_dir" 2>/dev/null || true
