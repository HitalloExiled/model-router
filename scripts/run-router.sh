#!/usr/bin/env bash
#
# scripts/run-router.sh — run the model router in the foreground.
#
# Same env the systemd unit uses, so behaviour is identical; handy for a
# terminal session, debugging, or a machine without systemd. Ctrl-C stops it
# (and the idle backends keep their normal 900 s unload).
#
# Usage:
#   scripts/run-router.sh [--port N] [--backend-port N] [--idle SEC]
#
# Prefer the unit for day-to-day use:
#   systemctl --user start model-router
#
# A second instance (--port) still shares backend :8080 and the docker
# containers, so use it for debugging, not side by side with the unit.
set -euo pipefail

# Machine-local overrides (models/slot paths) live outside the repo.
# shellcheck source=lib/env.sh
. "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/lib/env.sh"

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
# Launchers are grouped by engine: llama.cpp/, prism/, strata/.
launchers_dir="$root/launchers"
# The router is the .NET 11 AOT port (single-file ELF).
router_bin="${MODEL_ROUTER_BIN:-$root/src/ModelRouter/bin/Release/net11.0/linux-x64/publish/model-router}"

port="${MODEL_ROUTER_PORT:-18090}"
backend_port="${MODEL_ROUTER_BACKEND_PORT:-8080}"
idle="${MODEL_ROUTER_IDLE_SEC:-21600}"
# Data root: cache/, data/ and models/ derive from it (see Paths.cs). Safe to
# run without any override; set MODEL_ROUTER_DIR to reuse a real install.
: "${MODEL_ROUTER_DIR:=${XDG_DATA_HOME:-$HOME/.local/share}/model-router}"
export MODEL_ROUTER_DIR

while (( $# )); do
  case "$1" in
    --port)         port="${2:?--port needs a value}"; shift 2 ;;
    --port=*)       port="${1#--port=}"; shift ;;
    --backend-port) backend_port="${2:?--backend-port needs a value}"; shift 2 ;;
    --backend-port=*) backend_port="${1#--backend-port=}"; shift ;;
    --idle)         idle="${2:?--idle needs seconds}"; shift 2 ;;
    --idle=*)       idle="${1#--idle=}"; shift ;;
    -h|--help)      sed -n '2,13p' "$0"; exit 0 ;;
    *) printf 'Unknown arg: %s\n' "$1" >&2; exit 1 ;;
  esac
done

port_busy() {
  if command -v ss >/dev/null 2>&1; then
    [[ -n "$(ss -H -ltn "sport = :$1" 2>/dev/null)" ]]
  else
    ! (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null
  fi
}

if port_busy "$port"; then
  printf 'error: port %s is already in use\n' "$port" >&2
  printf '       The systemd unit? systemctl --user status model-router\n' >&2
  printf '       Another shell? Try --port %s\n' "$((port + 1))" >&2
  exit 1
fi

if command -v docker >/dev/null 2>&1 && ! docker info >/dev/null 2>&1; then
  printf 'warning: docker is not reachable; the router will start but cannot boot a backend\n' >&2
fi

export MODEL_ROUTER_QWEN38_SERVE_SH="${MODEL_ROUTER_QWEN38_SERVE_SH:-$launchers_dir/llama.cpp/serve.sh}"
export MODEL_ROUTER_BONSAI_SERVE_SH="${MODEL_ROUTER_BONSAI_SERVE_SH:-$launchers_dir/prism/serve.sh}"
export MODEL_ROUTER_QWEN4_SERVE_SH="${MODEL_ROUTER_QWEN4_SERVE_SH:-$launchers_dir/llama.cpp/serve.sh}"
export MODEL_ROUTER_MUSE_SERVE_SH="${MODEL_ROUTER_MUSE_SERVE_SH:-$launchers_dir/llama.cpp/serve.sh}"
export MODEL_ROUTER_STRATA_SERVE_SH="${MODEL_ROUTER_STRATA_SERVE_SH:-$launchers_dir/strata/serve.sh}"
# One data root: the launchers append <FamilyDir>/<variant> to its models/.
# MODEL_ROUTER_MODELS_DIR/SLOT_DIR stay as one-off overrides for a bench copy.
export MODEL_ROUTER_PRISM_IMAGE="${MODEL_ROUTER_PRISM_IMAGE:-prism:sm89}"
export MODEL_ROUTER_LLAMACPP_IMAGE="${MODEL_ROUTER_LLAMACPP_IMAGE:-ghcr.io/ggml-org/llama.cpp@sha256:d940224284b7cff401b03b7b66e322ab76afbccfb09107d1a13f8e256ddface3}"
export MODEL_ROUTER_PORT="$port"
export MODEL_ROUTER_BACKEND_PORT="$backend_port"
export MODEL_ROUTER_IDLE_SEC="$idle"

printf 'router:  http://127.0.0.1:%s (backend :%s, idle %ss)\n' \
  "$port" "$backend_port" "$idle"
printf 'logs:    this terminal; backend boot log: %s/data/logs/backend-boot.log\n' "$MODEL_ROUTER_DIR"
printf 'stop:    Ctrl-C\n\n'

if [[ ! -x "$router_bin" ]]; then
  printf 'error: .NET router not built: %s\n' "$router_bin" >&2
  printf '       Build it with: %s/scripts/build-router.sh\n' "$root" >&2
  exit 1
fi
exec "$router_bin"
