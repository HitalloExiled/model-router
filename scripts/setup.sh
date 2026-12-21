#!/usr/bin/env bash
#
# scripts/setup.sh — Build the full model-serving stack from scratch.
#
# What it does:
#   1. Checks prerequisites (docker, nvidia-smi, nvidia-docker runtime).
#   2. Ensures the Docker image of every engine:
#        ghcr.io/ggml-org/llama.cpp@sha256:...   (pulled from ghcr.io)
#        prism:sm89                              (built from external/prism-ml submodule)
#   3. Checks model artifacts for all families (see scripts/download-models.sh).
#   4. Installs systemd user unit: model-router.net.service
#   5. Starts/enables the router so model serving works on demand.
#   6. Verifies /health and runs each engine's check.sh.
#
# Safe to re-run: every step is idempotent.
#
# Manual steps NOT covered (must be done once per machine):
#   - Install Docker CE + nvidia-container-toolkit
#   - Add user to docker group: sudo usermod -aG docker $USER
#   - Download model artifacts (~137 GB for the default set): scripts/download-models.sh all
set -euo pipefail

# Machine-local overrides (models/slot paths) live outside the repo.
# shellcheck source=lib/env.sh
. "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/lib/env.sh"
export LC_ALL=C LC_NUMERIC=C

# ---------------------------------------------------------------------------
# Paths (all relative to this script's location)
# ---------------------------------------------------------------------------
SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd -- "${SCRIPT_DIR}/.." && pwd)"

# One launcher per family, grouped by engine under launchers/<engine>/.
LAUNCHERS="${ROOT_DIR}/launchers"
MODEL_ROUTER="${ROOT_DIR}"
# The router is the .NET 11 AOT port (single-file ELF); MODEL_ROUTER_BIN
# overrides the binary path.
ROUTER_BIN="${MODEL_ROUTER_BIN:-${ROOT_DIR}/src/ModelRouter/bin/Release/net11.0/linux-x64/publish/model-router}"

PRISM_IMAGE="${MODEL_ROUTER_PRISM_IMAGE:-prism:sm89}"

ROUTER_PORT="${MODEL_ROUTER_PORT:-18090}"
BACKEND_PORT="${MODEL_ROUTER_BACKEND_PORT:-8080}"
IDLE_SEC="${MODEL_ROUTER_IDLE_SEC:-21600}"

# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------
log() { printf '[setup] %s\n' "$*"; }

require_cmd() {
  if ! command -v "$1" >/dev/null 2>&1; then
    printf 'error: required command not found: %s\n' "$1" >&2
    exit 1
  fi
}

require_file() {
  if [[ ! -e "$1" ]]; then
    printf 'error: required path missing: %s\n' "$1" >&2
    exit 1
  fi
}

# ---------------------------------------------------------------------------
# 1. Prerequisites
# ---------------------------------------------------------------------------
log "Checking prerequisites..."
require_cmd docker
require_cmd nvidia-smi

if ! docker info >/dev/null 2>&1; then
  printf 'error: docker daemon is not reachable\n' >&2
  printf '       Start it: sudo systemctl start docker\n' >&2
  printf '       (If using Docker Desktop, open the app first)\n' >&2
  exit 1
fi

# Docker Desktop writes credsStore=desktop into ~/.docker/config.json. On a
# machine without that helper every pull/build fails while resolving image
# metadata ("error getting credentials"), so point this script at a clean
# config dir. Public images need no credentials at all.
docker_creds_broken() {
  local cfg="${HOME}/.docker/config.json" store
  [[ -f "$cfg" ]] || return 1
  store="$(sed -n 's/.*"credsStore"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' \
    "$cfg" | head -1)"
  [[ -n "$store" ]] || return 1
  ! command -v "docker-credential-${store}" >/dev/null 2>&1
}
if docker_creds_broken; then
  export DOCKER_CONFIG="${TMPDIR:-/tmp}/model-router-docker"
  mkdir -p "$DOCKER_CONFIG"
  printf '{}\n' > "${DOCKER_CONFIG}/config.json"
  log "docker credential helper missing; using clean DOCKER_CONFIG=${DOCKER_CONFIG}"
fi

if ! nvidia-smi --query-gpu=name --format=csv,noheader >/dev/null 2>&1; then
  printf 'error: nvidia-smi cannot see a GPU\n' >&2
  exit 1
fi

# Verify GPU access from inside a container
if ! docker run --rm --gpus all nvidia/cuda:12.4.1-base-ubuntu22.04 nvidia-smi -L >/dev/null 2>&1; then
  printf 'warning: docker --gpus all could not reach GPU\n' >&2
  printf '       Ensure nvidia-container-toolkit is installed:\n' >&2
  printf '       sudo dnf install nvidia-container-toolkit\n' >&2
  printf '       sudo nvidia-ctk runtime configure --runtime=docker\n' >&2
  printf '       sudo systemctl restart docker\n' >&2
fi
log "docker daemon ok; GPU visible"

# ---------------------------------------------------------------------------
# 2. Docker images
# ---------------------------------------------------------------------------
log "Ensuring docker images..."

LLAMACPP_IMAGE="${MODEL_ROUTER_LLAMACPP_IMAGE:-ghcr.io/ggml-org/llama.cpp@sha256:d940224284b7cff401b03b7b66e322ab76afbccfb09107d1a13f8e256ddface3}"

# One build for the whole llama.cpp engine (qwen3.8, qwen4 and muse-glimmer).
# Pinned by digest because the mutable server-cuda tag has moved past it.
if ! docker image inspect "${LLAMACPP_IMAGE}" >/dev/null 2>&1; then
  log "Pulling ${LLAMACPP_IMAGE} (first time, ~7GB)..."
  docker pull "${LLAMACPP_IMAGE}"
fi

# Bonsai: PrismML fork of llama.cpp, built from the external/prism-ml
# submodule at the tagged gitlink. Stock llama.cpp cannot load the ternary
# packs and would emit garbage, so the label gate below is mandatory.
if ! docker image inspect "${PRISM_IMAGE}" >/dev/null 2>&1; then
  if [[ ! -f "${ROOT_DIR}/external/prism-ml/CMakeLists.txt" ]]; then
    printf 'error: external/prism-ml submodule is not initialized\n' >&2
    printf '       Run: git -C %s submodule update --init external/prism-ml\n' "${ROOT_DIR}" >&2
    exit 1
  fi
  bonsai_tag="$(git -C "${ROOT_DIR}/external/prism-ml" describe --tags 2>/dev/null || printf 'unknown')"
  log "Building ${PRISM_IMAGE} from external/prism-ml (${bonsai_tag}, ~4 min)..."
  # The Dockerfile lives in launchers/prism/ but the context is the repo root so that
  # COPY external/prism-ml/ sees the fork (see the root .dockerignore).
  ( cd "${ROOT_DIR}" && docker build -f "${LAUNCHERS}/prism/Dockerfile" \
      --build-arg PRISM_TAG="${bonsai_tag}" -t "${PRISM_IMAGE}" . )
fi
if [[ -z "$(docker image inspect \
    -f '{{ index .Config.Labels "org.prismml.ternary" }}' \
    "${PRISM_IMAGE}" 2>/dev/null)" ]]; then
  printf 'error: %s is not a PrismML ternary build\n' "${PRISM_IMAGE}" >&2
  printf '       Stock llama.cpp mis-loads PTQ1_0/PQ2_0; rebuild it from external/prism-ml.\n' >&2
  exit 1
fi

docker images --format '{{.Repository}}:{{.Tag}} {{.Size}}' \
  | grep -E 'llama.cpp|bonsai' || true

# ---------------------------------------------------------------------------
# 3. Model artifacts check
# ---------------------------------------------------------------------------
log "Checking model artifacts..."

DATA_ROOT="${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}"
MODELS_DIR="${MODEL_ROUTER_MODELS_DIR:-${DATA_ROOT}/models}"
QWEN38_DIR="${MODELS_DIR}/Qwen3.8-27B/IQ3_S-gsq-rco"
BONSAI_DIR="${MODELS_DIR}/Bonsai-2.5-27B/PTQ1_0-mtp"
QWEN4_DIR="${MODELS_DIR}/Qwen4-35B-A3B"
MUSE_DIR="${MODELS_DIR}/Muse-Glimmer-1.5-30B/UD-Q4_K_XL"
QWEN38_BASE="${QWEN38_DIR}/Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf"
QWEN38_MTP="${QWEN38_DIR}/Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf"
QWEN38_MM="${QWEN38_DIR}/mmproj-Qwen3.8-27B-BF16.gguf"
BONSAI_BASE="${BONSAI_DIR}/Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf"
BONSAI_MM="${BONSAI_DIR}/Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf"
QWEN4_IQ4_DIR="${QWEN4_DIR}/UD-IQ4_XS"
QWEN4_IQ4="${QWEN4_IQ4_DIR}/Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf"
QWEN4_ENGRAM="${QWEN4_IQ4_DIR}/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf"
QWEN4_MM="${QWEN4_IQ4_DIR}/Qwen4-35B-A3B-mmproj-F16.gguf"
MUSE_BASE="${MUSE_DIR}/Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf"
MUSE_DRAFT="${MUSE_DIR}/dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf"
MUSE_MM="${MUSE_DIR}/mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf"

MISSING=0
missing() {
  printf 'warning: %s not found: %s\n' "$1" "$2" >&2
  MISSING=1
}
[[ -f "${QWEN38_BASE}" ]] || missing "qwen3.8 base model" "${QWEN38_BASE}"
[[ -f "${QWEN38_MTP}" ]] || missing "qwen3.8 MTP draft" "${QWEN38_MTP}"
[[ -f "${QWEN38_MM}" ]] || missing "qwen3.8 vision projector" "${QWEN38_MM}"
[[ -f "${BONSAI_BASE}" ]] || missing "Bonsai ternary weights" "${BONSAI_BASE}"
[[ -f "${BONSAI_MM}" ]] || missing "Bonsai vision projector" "${BONSAI_MM}"
[[ -f "${QWEN4_IQ4}" ]] || missing "Qwen4 IQ4_XS body" "${QWEN4_IQ4}"
[[ -f "${QWEN4_ENGRAM}" ]] || missing "Qwen4 Engram shard" "${QWEN4_ENGRAM}"
[[ -f "${QWEN4_MM}" ]] || missing "Qwen4 vision projector" "${QWEN4_MM}"
[[ -f "${MUSE_BASE}" ]] || missing "Muse Glimmer weights" "${MUSE_BASE}"
[[ -f "${MUSE_DRAFT}" ]] || missing "Muse Glimmer dflash2 drafter" "${MUSE_DRAFT}"
[[ -f "${MUSE_MM}" ]] || missing "Muse Glimmer vision/video projector" "${MUSE_MM}"

if [[ "${MISSING}" -eq 1 ]]; then
  printf '\n' >&2
  printf 'Download the missing artifacts (~137 GB for the default set):\n' >&2
  printf '  %s/scripts/download-models.sh all\n' "${ROOT_DIR}" >&2
  printf '  # or one stack: qwen38 | bonsai | qwen4 | gsq | muse\n' >&2
fi

# ---------------------------------------------------------------------------
# 4. systemd user unit
# ---------------------------------------------------------------------------
if [[ ! -x "${ROUTER_BIN}" ]]; then
  log "Building the .NET router (${ROUTER_BIN})..."
  bash "${SCRIPT_DIR}/build-router.sh"
fi

# Single source of truth for the unit (setup-service.sh): it owns the
# ExecStart, the KillMode/TimeoutStopSec shutdown contract and the image envs.
# Keeping a second heredoc here is what let the installed unit drift.
log "Installing systemd user unit: model-router.net.service"
export MODEL_ROUTER_DIR="${DATA_ROOT}"
export MODEL_ROUTER_PRISM_IMAGE="${PRISM_IMAGE}"
export MODEL_ROUTER_LLAMACPP_IMAGE="${LLAMACPP_IMAGE}"
bash "${SCRIPT_DIR}/setup-service.sh" \
  --port "${ROUTER_PORT}" --backend-port "${BACKEND_PORT}" --idle "${IDLE_SEC}"

# ---------------------------------------------------------------------------
# 5. Wait for router to be healthy
# ---------------------------------------------------------------------------
log "Waiting for router health check on :${ROUTER_PORT}..."
for i in $(seq 1 60); do
  if curl -s -m 5 "http://127.0.0.1:${ROUTER_PORT}/health" >/dev/null 2>&1; then
    log "Router is healthy."
    break
  fi
  if [[ "$i" -eq 60 ]]; then
    printf 'error: router did not become healthy in time\n' >&2
    journalctl --user -u model-router.net.service --no-pager -n 20 >&2 || true
    exit 1
  fi
  sleep 2
done

# ---------------------------------------------------------------------------
# 5b. Validate families
# ---------------------------------------------------------------------------
log "Running family validation checks..."
bash "${LAUNCHERS}/llama.cpp/check.sh" 2>&1 | tail -1
bash "${LAUNCHERS}/prism/check.sh" 2>&1 | tail -1
bash "${LAUNCHERS}/strata/check.sh" 2>&1 | tail -1

# ---------------------------------------------------------------------------
# 6. Report
# ---------------------------------------------------------------------------
log "Setup complete."
echo
echo "Router:   http://127.0.0.1:${ROUTER_PORT}/health"
echo "Backend:  http://127.0.0.1:${BACKEND_PORT}/health"
echo "Unit:     systemctl --user {start,stop,status} model-router.net.service"
echo "Logs:     journalctl --user -u model-router.net.service -f"
echo
echo "Engines:"
echo "  llama.cpp:    ${LAUNCHERS}/llama.cpp/serve.sh"
echo "  prism:        ${LAUNCHERS}/prism/serve.sh"
echo "  strata:       ${LAUNCHERS}/strata/serve.sh"
echo "  router:       ${ROOT_DIR}"
echo
echo "Pick a model in OpenCode (provider 'local'):"
echo "  local/qwen3.8:IQ3_S-gsq-rco:{1x64k,1x96k,1x200k,1x256k,2x96k,2x128k,4x64k,1x64k-vision}"
echo "  local/bonsai-2.5:PTQ1_0-mtp:{1x256k,2x256k,2x200k,3x256k,3x200k,2x128k,4x128k,5x128k,6x128k,6x64k,8x64k,1x64k-vision}"
echo "  local/qwen4:UD-IQ4_XS:2x128k   (default)"
echo "  local/qwen4:UD-IQ3_XXS:{1x128k,1x200k,1x256k}"
echo "  local/qwen4:GSQ-RCO-IQ3_XXS:{1x256k,1x384k,1x512k,2x128k,2x192k,2x256k,3x128k,4x128k}  (opt-in)"
echo "  local/muse-glimmer:UD-Q4_K_XL:{1x256k,2x128k,1x512k-video}  (vision + video)"
echo
echo "Run in the foreground (debugging, no systemd):"
echo "  ${ROOT_DIR}/scripts/run-router.sh"
echo
echo "Tip: images in chat load mmproj on the same tier; after IDLE_SEC"
echo "(${IDLE_SEC}s) of no requests the backend stops to free VRAM."
