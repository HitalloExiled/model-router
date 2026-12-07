#!/usr/bin/env bash
# bonsai-stack check: serve-bonsai.sh syntax + estimate/dry-run forwarding.
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT

bash -n "$root/serve-bonsai.sh"

# Slot key: a dump is valid only for its exact boot geometry. The key must be
# stable, scoped (weights file alone is not enough), and available before the
# image/model gates because the router asks for it at stop/boot time.
mkdir -p "$tmp/slot-cache"
slot_key() {
  MODEL_ROUTER_BONSAI_DIR="$tmp/no-model" \
    MODEL_ROUTER_SLOT_CACHE_DIR="$tmp/slot-cache" \
    "$root/serve-bonsai.sh" "$@"
}
quad_key="$(slot_key --profile quad128 --slot-key)"
[[ "$quad_key" =~ ^bonsai-[0-9a-f]{10}$ ]]
[[ "$quad_key" == "$(slot_key --profile quad128 --slot-key)" ]]
[[ "$quad_key" != "$(slot_key --profile duo200 --slot-key)" ]]
[[ "$quad_key" != "$(slot_key --profile quad128 --mmproj on --slot-key)" ]]
[[ "$quad_key" != "$(slot_key --profile quad128 --context 262144 --slot-key)" ]]
pq2_key="$(MODEL_ROUTER_BONSAI_KV_TYPE=pq2_0m \
  MODEL_ROUTER_BONSAI_DIR="$tmp/no-model" MODEL_ROUTER_SLOT_CACHE_DIR="$tmp/slot-cache" \
  "$root/serve-bonsai.sh" --profile quad128 --slot-key)"
[[ "$quad_key" != "$pq2_key" ]]

# File math on stubs (needs the fork image for the inspect gate).
if command -v docker >/dev/null 2>&1 && \
   docker image inspect "${MODEL_ROUTER_BONSAI_IMAGE:-bonsai-llama-4090:sm89}" >/dev/null 2>&1; then
  mkdir -- "$tmp/gguf"
  truncate -s 6232818944 "$tmp/gguf/Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf"
  truncate -s 629246976 "$tmp/gguf/Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf"

  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile quad128 --estimate | grep -qE '~[0-9]+ MiB'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile quad128 --dry-run | grep -q -- '--parallel 4'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile quad128 --dry-run | grep -q -- '--no-kv-unified'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile octo64 --dry-run | grep -q -- '--parallel 8'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile max --dry-run | grep -q -- '--parallel 1'
  # Full-window tiers: 2x256K and 3x256K. trio256 is the 24GB ceiling.
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo256 --dry-run | grep -q -- '--parallel 2'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo256 --dry-run | grep -q -- '-c 524288'
  # duo200: two 200K sessions, the shape that fits MTP.
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo200 --dry-run | grep -q -- '--parallel 2'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo200 --dry-run | grep -q -- '-c 409600'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile trio256 --dry-run | grep -q -- '--parallel 3'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile trio256 --dry-run | grep -q -- '-c 786432'
  # trio200 keeps 3 slots with ~4 GiB of headroom.
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile trio200 --dry-run | grep -q -- '--parallel 3'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile trio200 --dry-run | grep -q -- '-c 614400'
  # 128K ladder: 5 and 6 slots. hexa128 is the 128K ceiling.
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile penta128 --dry-run | grep -q -- '--parallel 5'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile penta128 --dry-run | grep -q -- '-c 655360'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile hexa128 --dry-run | grep -q -- '--parallel 6'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile hexa128 --dry-run | grep -q -- '-c 786432'
  # hexa64: 6x64K, the 64K tier that carries MTP (the octo64 shape minus two
  # slots, which is what buys the draft contexts).
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile hexa64 --dry-run | grep -q -- '--parallel 6'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile hexa64 --dry-run | grep -q -- '-c 393216'
    # MTP rides on the model's own nextn head. auto enables it only where a
  # draft context per slot still leaves the 2 GiB reserve (measured: max,
  # duo256, duo200, duo128, quad128, vision; hexa64 derived from the same
  # per-slot draft cost).
  for p in max duo256 duo200 duo128 quad128 hexa64 vision; do
    MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
      "$root/serve-bonsai.sh" --profile "$p" --dry-run | grep -q -- '--spec-type draft-mtp'
  done
  for p in trio256 trio200 penta128 hexa128 octo64; do
    ! MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
      "$root/serve-bonsai.sh" --profile "$p" --dry-run | grep -q -- '--spec-type'
  done
  ! MODEL_ROUTER_BONSAI_MTP=off MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile max --dry-run | grep -q -- '--spec-type'
  MODEL_ROUTER_BONSAI_MTP=on MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile octo64 --dry-run 2>/dev/null | grep -q -- '--spec-type draft-mtp'
  # docker run does not inherit the host env: the launcher must forward the
  # switches llama.cpp reads via getenv(), and only where they apply.
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile max --dry-run | grep -q -- 'LLAMA_MTP_PREFILL_LEAN=1'
  ! MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile trio256 --dry-run | grep -q -- 'LLAMA_MTP_PREFILL_LEAN'
  GGML_CUDA_PREFILL_OPT=1 MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile max --dry-run | grep -q -- 'GGML_CUDA_PREFILL_OPT=1'
  # KV type override (experiment): default q4_0, env and experiment.env apply,
  # env wins over the file, unknown values fail, and the estimate halves the KV.
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo200 --dry-run | grep -q -- '--cache-type-k q4_0'
  MODEL_ROUTER_BONSAI_KV_TYPE=pq2_0m MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo200 --dry-run | grep -q -- '--cache-type-k pq2_0m'
  MODEL_ROUTER_BONSAI_KV_TYPE=pq2_0m MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo200 --dry-run | grep -q -- '--cache-type-v pq2_0m'
  rc=0
  MODEL_ROUTER_BONSAI_KV_TYPE=bogus MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo200 --dry-run >/dev/null 2>&1 || rc=$?
  [[ "$rc" == "1" ]]
  printf 'MODEL_ROUTER_BONSAI_KV_TYPE=q4_0\nMODEL_ROUTER_BONSAI_MTP=off\nBOGUS=1\n' > "$tmp/experiment.env"
  MODEL_ROUTER_BONSAI_EXPERIMENT_ENV="$tmp/experiment.env" MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" \
    MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo200 --dry-run 2>/dev/null | grep -q -- '--cache-type-k q4_0'
  ! MODEL_ROUTER_BONSAI_EXPERIMENT_ENV="$tmp/experiment.env" MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" \
    MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile max --dry-run 2>/dev/null | grep -q -- '--spec-type'
  printf 'MODEL_ROUTER_BONSAI_KV_TYPE=q4_0\n' > "$tmp/experiment.env"
  MODEL_ROUTER_BONSAI_KV_TYPE=pq2_0m MODEL_ROUTER_BONSAI_EXPERIMENT_ENV="$tmp/experiment.env" \
    MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo200 --dry-run | grep -q -- '--cache-type-k pq2_0m'
  # pq2_0m: raw block ratio is half (9 MiB/1k), but the f16 MMA prefill scratch
  # makes the measured effective cost 12.8 MiB/1k: duo200 400K -> 5120 MiB.
  MODEL_ROUTER_BONSAI_KV_TYPE=pq2_0m MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" \
    MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo200 --estimate | grep -q -- 'kv ~5120 MiB'
  # trio256 and hexa128 must fit the 24 GB card with the mmproj resident.
  trio_mib="$(MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile trio256 --mmproj on --estimate | \
    sed -n 's/.*= ~\([0-9]*\) MiB.*/\1/p')"
  [[ -n "$trio_mib" ]] && (( trio_mib < 24000 ))
  hexa_mib="$(MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile hexa128 --mmproj on --estimate | \
    sed -n 's/.*= ~\([0-9]*\) MiB.*/\1/p')"
  [[ -n "$hexa_mib" ]] && (( hexa_mib < 24000 ))
  # Doubled quota: quad128 must carry twice the total context of duo128.
  duo="$(MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile duo128 --dry-run)"
  printf '%s' "$duo" | grep -q -- '-c 262144'
  MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
    "$root/serve-bonsai.sh" --profile quad128 --dry-run | grep -q -- '-c 524288'
  # The 2 GiB reserve gate, with a mocked nvidia-smi so it is deterministic.
  # At 24,000 MiB free, trio256 + mmproj needs ~22.5 GiB and would leave
  # ~1.4 GiB, so it must be refused (exit 3); trio200 + mmproj leaves ~4.4 GiB
  # and must pass. The reserve stays overridable per launch.
  mkdir -- "$tmp/bin"
  cat > "$tmp/bin/nvidia-smi" <<'MOCK'
#!/usr/bin/env bash
printf '24000, 24564\n'
MOCK
  chmod +x "$tmp/bin/nvidia-smi"
  rc=0
  PATH="$tmp/bin:$PATH" MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" \
    "$root/serve-bonsai.sh" --profile trio256 --mmproj on --dry-run \
    >/dev/null 2>&1 || rc=$?
  [[ "$rc" == "3" ]]
  PATH="$tmp/bin:$PATH" MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" \
    "$root/serve-bonsai.sh" --profile trio200 --mmproj on --dry-run | \
    grep -q -- '--parallel 3'
  PATH="$tmp/bin:$PATH" MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" \
    "$root/serve-bonsai.sh" --profile trio256 --mmproj on --min-headroom 1024 \
    --dry-run 2>/dev/null | grep -q -- '--parallel 3'
  # A stock llama.cpp tag must be refused (exit 4), not launched.
  if docker image inspect ghcr.io/ggml-org/llama.cpp:server-cuda-b11854 >/dev/null 2>&1; then
    rc=0
    MODEL_ROUTER_BONSAI_IMAGE=ghcr.io/ggml-org/llama.cpp:server-cuda-b11854 \
      MODEL_ROUTER_BONSAI_DIR="$tmp/gguf" MODEL_ROUTER_NO_VRAM_CHECK=1 \
      "$root/serve-bonsai.sh" --profile max --dry-run >/dev/null 2>&1 || rc=$?
    [[ "$rc" == "4" ]]
  fi
fi

printf '%s\n' 'bonsai-stack checks passed.'
