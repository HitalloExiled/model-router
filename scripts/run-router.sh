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
parent="$(cd -- "$root/.." && pwd)"
# The router is the .NET 11 AOT port (single-file ELF).
router_bin="${MODEL_ROUTER_BIN:-$root/src/ModelRouter/bin/Release/net11.0/linux-x64/publish/model-router}"

stack() {
  local d
  for d in "$root/stacks/$1" "$root/$1" "$parent/$1" "$parent/model-router/$1"; do
    if [[ -d "$d" ]] && [[ -n "$(ls -A "$d" 2>/dev/null)" ]]; then printf '%s' "$d"; return; fi
  done
  printf '%s' "$parent/$1"
}

port="${MODEL_ROUTER_PORT:-18089}"
backend_port="${MODEL_ROUTER_BACKEND_PORT:-8080}"
idle="${MODEL_ROUTER_IDLE_SEC:-21600}"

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

export MODEL_ROUTER_LLAMA_SERVE_SH="${MODEL_ROUTER_LLAMA_SERVE_SH:-$(stack gguf-stack)/serve-llama.sh}"
export MODEL_ROUTER_BONSAI_SERVE_SH="${MODEL_ROUTER_BONSAI_SERVE_SH:-$(stack bonsai-stack)/serve-bonsai.sh}"
export MODEL_ROUTER_QWEN4_SERVE_SH="${MODEL_ROUTER_QWEN4_SERVE_SH:-$(stack qwen4-stack)/serve-qwen4.sh}"
# Artifact dirs and image names stay on the MODEL_ROUTER_* names they ship with:
# the serve scripts in stacks/ read them.
export MODEL_ROUTER_GGUF_DIR="${MODEL_ROUTER_GGUF_DIR:-$(stack gguf-stack)/models}"
export MODEL_ROUTER_BONSAI_DIR="${MODEL_ROUTER_BONSAI_DIR:-$(stack bonsai-stack)/models}"
export MODEL_ROUTER_QWEN4_DIR="${MODEL_ROUTER_QWEN4_DIR:-$(stack qwen4-stack)/models}"
export MODEL_ROUTER_BONSAI_IMAGE="${MODEL_ROUTER_BONSAI_IMAGE:-bonsai-llama-4090:sm89}"
export MODEL_ROUTER_QWEN4_IMAGE="${MODEL_ROUTER_QWEN4_IMAGE:-ghcr.io/ggml-org/llama.cpp@sha256:aeea46f3c9140f5d63c15a17a3386499980b60ad993b683a562a48417b037085}"
export MODEL_ROUTER_PORT="$port"
export MODEL_ROUTER_BACKEND_PORT="$backend_port"
export MODEL_ROUTER_IDLE_SEC="$idle"

printf 'router:  http://127.0.0.1:%s (backend :%s, idle %ss)\n' \
  "$port" "$backend_port" "$idle"
printf 'logs:    this terminal; backend boot log: ~/.local/share/model-router/backend-boot.log\n'
printf 'stop:    Ctrl-C\n\n'

if [[ ! -x "$router_bin" ]]; then
  printf 'error: .NET router not built: %s\n' "$router_bin" >&2
  printf '       Build it with: %s/scripts/build-router.sh\n' "$root" >&2
  exit 1
fi
exec "$router_bin"
