#!/usr/bin/env bash
#
# scripts/stop-backend.sh — stop the resident backend safely.
#
# The router drains in-flight streams, saves warm slots to the slot cache and
# only then stops the container. Use this (or POST /admin/backend/stop)
# instead of `docker stop`: the bare stop skips the save and costs a full
# re-prefill on the next boot.
#
# Usage:
#   scripts/stop-backend.sh [--port N]
set -euo pipefail

# shellcheck source=lib/env.sh
. "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/lib/env.sh"

port="${MODEL_ROUTER_PORT:-18090}"
while (( $# )); do
  case "$1" in
    --port)   port="${2:?--port needs a value}"; shift 2 ;;
    --port=*) port="${1#--port=}"; shift ;;
    -h|--help) sed -n '2,12p' "$0"; exit 0 ;;
    *) printf 'Unknown arg: %s\n' "$1" >&2; exit 1 ;;
  esac
done

base="http://127.0.0.1:${port}"
if ! curl -fsS -m 5 "$base/health" >/dev/null 2>&1; then
  printf 'error: router is not answering at %s/health\n' "$base" >&2
  printf '       Start it with scripts/run-router.sh or the systemd unit.\n' >&2
  exit 1
fi

printf 'Stopping backend through %s/admin/backend/stop ...\n' "$base"
# Drain (up to MODEL_ROUTER_DRAIN_TIMEOUT) + slot save + docker stop.
if ! response="$(curl -fsS -m 600 -X POST "$base/admin/backend/stop" 2>&1)"; then
  printf 'error: stop failed: %s\n' "$response" >&2
  exit 1
fi
printf '%s\n' "$response"