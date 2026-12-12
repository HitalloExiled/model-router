#!/usr/bin/env bash
#
# benchmarks/ab-engines/run.sh — llama.cpp vs Strata, through the public API.
#
# The harness owns the router: it stops model-router.net.service, starts the AOT
# binary with the requested engine, measures, and stops it. The default service
# is started again by the operator afterwards (`systemctl --user start
# model-router`).
#
# Data root: $MODEL_ROUTER_DIR (falls back to the value in the unit's
# Environment=). Checkout: the repo containing this script.
#
# Examples:
#   ./run.sh                                   # full matrix, 3 ABBA cycles
#   ./run.sh --quick                           # 1 cycle, 1 tier, one load
#   ./run.sh --engines llama.cpp --loads 8192  # single-engine smoke
#   ./run.sh --out /tmp/opencode/ab-engines/try
#
# Raw results go to /tmp/opencode/ab-engines/<timestamp>/ by default.
set -euo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

if [[ -z "${MODEL_ROUTER_DIR:-}" ]]; then
  MODEL_ROUTER_DIR="$(systemctl --user show -p Environment model-router.net.service 2>/dev/null \
    | tr ' ' '\n' | sed -n 's/^MODEL_ROUTER_DIR=//p' | head -1)"
fi
if [[ -z "${MODEL_ROUTER_DIR:-}" ]]; then
  printf 'error: MODEL_ROUTER_DIR is not set and the unit does not provide it\n' >&2
  exit 1
fi
: "${MODEL_ROUTER_INSTALL_DIR:=$(cd -- "$here/../.." && pwd)}"
export MODEL_ROUTER_DIR MODEL_ROUTER_INSTALL_DIR

exec python3 "$here/bench.py" "$@"