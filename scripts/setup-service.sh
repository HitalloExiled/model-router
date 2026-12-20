#!/usr/bin/env bash
#
# scripts/setup-service.sh — install/refresh the .NET router systemd user service.
#
#   model-router.net.service  ->  .NET router on :18090 (AOT binary)
#
# Usage:
#   scripts/setup-service.sh [--print] [--no-start] [--root DIR]
#                            [--port N] [--backend-port N] [--idle SEC]
#
# --print        print the unit and exit (do not touch systemd)
# --no-start     write the unit and enable it, but do not start/restart now
# --root DIR     data root (default: $MODEL_ROUTER_DIR, else
#                ${XDG_DATA_HOME:-~/.local/share}/model-router)
#
# MODEL_ROUTER_DIR is the DATA root: cache/, data/ and models/ are derived
# from it. The checkout is MODEL_ROUTER_INSTALL_DIR (this checkout, unless
# MODEL_ROUTER_MAIN_DIR points elsewhere, e.g. a worktree without
# external/prism-ml).
set -euo pipefail

ROOT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
MAIN_DIR="${MODEL_ROUTER_MAIN_DIR:-$ROOT_DIR}"
DATA_ROOT="${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}"
UNIT_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
UNIT_NAME="model-router.net.service"
UNIT_FILE="$UNIT_DIR/$UNIT_NAME"
DOTNET="${DOTNET:-/usr/lib64/dotnet/dotnet}"
AOT_BIN="${ROOT_DIR}/src/ModelRouter/bin/Release/net11.0/linux-x64/publish/model-router"
MANAGED_DLL="${ROOT_DIR}/src/ModelRouter/bin/Release/net11.0/model-router.dll"

PORT="${MODEL_ROUTER_PORT:-18090}"
BACKEND_PORT="${MODEL_ROUTER_BACKEND_PORT:-8080}"
IDLE_SEC="${MODEL_ROUTER_IDLE_SEC:-21600}"
PRISM_IMAGE="${MODEL_ROUTER_PRISM_IMAGE:-prism:sm89}"
LLAMACPP_IMAGE="${MODEL_ROUTER_LLAMACPP_IMAGE:-ghcr.io/ggml-org/llama.cpp@sha256:d940224284b7cff401b03b7b66e322ab76afbccfb09107d1a13f8e256ddface3}"
PRINT=0
NO_START=0

while (( $# )); do
  case "$1" in
    --print) PRINT=1; shift ;;
    --no-start) NO_START=1; shift ;;
    --root) DATA_ROOT="${2:?--root needs a value}"; shift 2 ;;
    --root=*) DATA_ROOT="${1#--root=}"; shift ;;
    --port) PORT="${2:?--port needs a value}"; shift 2 ;;
    --port=*) PORT="${1#--port=}"; shift ;;
    --backend-port) BACKEND_PORT="${2:?--backend-port needs a value}"; shift 2 ;;
    --backend-port=*) BACKEND_PORT="${1#--backend-port=}"; shift ;;
    --idle) IDLE_SEC="${2:?--idle needs a value}"; shift 2 ;;
    --idle=*) IDLE_SEC="${1#--idle=}"; shift ;;
    -h|--help) sed -n '2,21p' "$0"; exit 0 ;;
    *) printf 'Unknown arg: %s\n' "$1" >&2; exit 1 ;;
  esac
done

DATA_ROOT="$(realpath -m -- "$DATA_ROOT")"

if [[ -x "$AOT_BIN" ]]; then
  EXEC_START="$AOT_BIN"
else
  EXEC_START="$DOTNET $MANAGED_DLL"
fi

unit() {
  # The heredoc below is intentionally unquoted so ${PORT}, ${ROOT_DIR}, etc.
  # expand. Never put a backtick or $(...) in the body: the shell would run it
  # right here while generating the unit instead of writing it to the file.
  cat <<UNIT
[Unit]
Description=Model router (.NET 11) — :${PORT}

[Service]
Type=simple
# KillMode=mixed: SIGTERM only reaches the router. The router saves the warm
# slots and then stops the container itself; control-group would also signal
# the docker run client, killing llama-server mid-save and truncating dumps.
KillMode=mixed
TimeoutStopSec=900
WorkingDirectory=${ROOT_DIR}
ExecStart=${EXEC_START}
Environment=MODEL_ROUTER_PORT=${PORT}
Environment=MODEL_ROUTER_BACKEND_PORT=${BACKEND_PORT}
Environment=MODEL_ROUTER_IDLE_SEC=${IDLE_SEC}
Environment="MODEL_ROUTER_DIR=${DATA_ROOT}"
Environment="MODEL_ROUTER_INSTALL_DIR=${MAIN_DIR}"
Environment="MODEL_ROUTER_QWEN38_SERVE_SH=${MAIN_DIR}/launchers/llama.cpp/serve.sh"
Environment="MODEL_ROUTER_BONSAI_SERVE_SH=${MAIN_DIR}/launchers/prism/serve.sh"
Environment="MODEL_ROUTER_QWEN4_SERVE_SH=${MAIN_DIR}/launchers/llama.cpp/serve.sh"
Environment="MODEL_ROUTER_MUSE_SERVE_SH=${MAIN_DIR}/launchers/llama.cpp/serve.sh"
Environment="MODEL_ROUTER_STRATA_SERVE_SH=${MAIN_DIR}/launchers/strata/serve.sh"
Environment=MODEL_ROUTER_PRISM_IMAGE=${PRISM_IMAGE}
Environment=MODEL_ROUTER_LLAMACPP_IMAGE=${LLAMACPP_IMAGE}
Environment=DOTNET_ROOT=/usr/lib64/dotnet
Restart=on-failure
RestartSec=5

[Install]
WantedBy=default.target
UNIT
}

if (( PRINT )); then
  unit
  exit 0
fi

# Create the data root before the first boot so the router/launcher never race
# on it. Best effort: FUSE/NTFS may ignore modes.
mkdir -p "$DATA_ROOT" "$DATA_ROOT/cache" "$DATA_ROOT/data/logs" \
  "$DATA_ROOT/data/strata" "$DATA_ROOT/models" 2>/dev/null || true

mkdir -p "$UNIT_DIR" 2>/dev/null || true
if [[ ! -w "$UNIT_DIR" ]]; then
  printf 'error: cannot write the user unit dir: %s\n' "$UNIT_DIR" >&2
  printf '       run this from a normal shell (the agent sandbox may be read-only)\n' >&2
  exit 1
fi

if [[ ! -x "$AOT_BIN" && ! -f "$MANAGED_DLL" ]]; then
  printf 'error: router not built (missing %s and %s)\n' "$AOT_BIN" "$MANAGED_DLL" >&2
  printf '       build it with: %s/scripts/build-router.sh\n' "$ROOT_DIR" >&2
  exit 1
fi

unit > "$UNIT_FILE"
systemctl --user daemon-reload
systemctl --user enable "$UNIT_NAME"

if (( ! NO_START )); then
  systemctl --user restart "$UNIT_NAME"
  for _ in $(seq 1 30); do
    if curl -s -m 2 "http://127.0.0.1:${PORT}/health" >/dev/null 2>&1; then
      printf 'model-router.net healthy on :%s\n' "$PORT"
      exit 0
    fi
    sleep 1
  done
  printf 'error: model-router.net did not become healthy on :%s\n' "$PORT" >&2
  systemctl --user status "$UNIT_NAME" --no-pager >&2 || true
  exit 1
fi

printf 'model-router.net installed (start skipped)\n'