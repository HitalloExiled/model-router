#!/usr/bin/env bash
#
# scripts/migrate-data-dir.sh — move all persistent state under one root.
#
# Old layout (2026-12-08 and earlier, this machine):
#   MODEL_ROUTER_MODELS_DIR=/Drives/Files/AI/Models       weights (150 GB)
#   MODEL_ROUTER_SLOT_DIR=/Drives/Files/.tmp/slot-cache  KV dumps (24 GB)
#   ~/.local/share/model-router/                         boot/restore logs
#
# New layout (derived from MODEL_ROUTER_DIR):
#   <root>/models/       weights
#   <root>/cache/slots/  KV dumps
#   <root>/data/logs/    backend-boot.log, slot-restore.log
#   <root>/data/strata/  reserved for the Strata engine
#
# The move is an in-place rename when source and destination share a mount
# (this machine: one FUSE/NTFS mount), so ~174 GB moves in seconds. Across
# mounts it falls back to rsync + verification + removal.
#
# After moving, the systemd user unit is regenerated from the repo script and
# ~/.config/environment.d/model-router.conf is rewritten to hold only
# MODEL_ROUTER_DIR (backup kept next to it). The repo .env symlink keeps
# pointing at that file, so nothing else needs editing.
#
# Usage:
#   scripts/migrate-data-dir.sh --root DIR [--dry-run]
#   scripts/migrate-data-dir.sh --root DIR [--old-models DIR]
#                                          [--old-slots DIR] [--old-logs DIR]
#   scripts/migrate-data-dir.sh --root DIR --rollback
#
#   --root DIR        data root (default: $MODEL_ROUTER_DIR, else XDG default)
#   --dry-run         print every action and the checks; change nothing
#   --rollback        undo the migration recorded in <root>/data/migration-state.env
#   --old-models DIR  source weights dir (default: config/env MODEL_ROUTER_MODELS_DIR)
#   --old-slots DIR   source slot dir   (default: config/env MODEL_ROUTER_SLOT_DIR)
#   --old-logs DIR    source logs dir   (default: ~/.local/share/model-router)
#
# Exit: 0 ok (or nothing to do), 1 preflight/error (rollback attempted if the
# migration had already started), 2 bad usage.
set -euo pipefail

UNIT_NAME="model-router.net.service"
UNIT_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
UNIT_FILE="$UNIT_DIR/$UNIT_NAME"
CONF_FILE="${MODEL_ROUTER_ENV_FILE:-${XDG_CONFIG_HOME:-$HOME/.config}/environment.d/model-router.conf}"
PORT="${MODEL_ROUTER_PORT:-18090}"

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd -- "$SCRIPT_DIR/.." && pwd)"

DRY_RUN=0
ROLLBACK=0
ROOT="${MODEL_ROUTER_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/model-router}"
OLD_MODELS_ARG=""
OLD_SLOTS_ARG=""
OLD_LOGS_ARG=""

MIG_LIVE=0
MIG_ROLLING=0
STATE_FILE=""

log()  { printf '%s\n' "$*"; }
warn() { printf 'warning: %s\n' "$*" >&2; }

usage() { sed -n '2,42p' "$0"; exit "${1:-0}"; }

while (( $# )); do
  case "$1" in
    --root)       ROOT="${2:?--root needs a value}"; shift 2 ;;
    --root=*)     ROOT="${1#--root=}"; shift ;;
    --dry-run)    DRY_RUN=1; shift ;;
    --rollback)   ROLLBACK=1; shift ;;
    --old-models) OLD_MODELS_ARG="${2:?--old-models needs a value}"; shift 2 ;;
    --old-models=*) OLD_MODELS_ARG="${1#--old-models=}"; shift ;;
    --old-slots)  OLD_SLOTS_ARG="${2:?--old-slots needs a value}"; shift 2 ;;
    --old-slots=*) OLD_SLOTS_ARG="${1#--old-slots=}"; shift ;;
    --old-logs)   OLD_LOGS_ARG="${2:?--old-logs needs a value}"; shift 2 ;;
    --old-logs=*) OLD_LOGS_ARG="${1#--old-logs=}"; shift ;;
    -h|--help)    usage 0 ;;
    *) printf 'Unknown arg: %s\n' "$1" >&2; usage 2 ;;
  esac
done

ROOT="$(realpath -m -- "$ROOT")"
STATE_FILE="$ROOT/data/migration-state.env"

cfg_get() {
  # Last uncommented KEY=VALUE wins; surrounding quotes are stripped.
  local key="$1" file="$2"
  [[ -r "$file" ]] || return 0
  sed -n "s/^[[:space:]]*${key}=//p" "$file" | tail -n 1 \
    | sed -e 's/^"\(.*\)"$/\1/' -e "s/^'\(.*\)'$/\1/"
}

old_value() {
  # --flag > environment > config file
  local arg="$1" envname="$2"
  if [[ -n "$arg" ]]; then printf '%s\n' "$arg"; return 0; fi
  local envval="${!envname:-}"
  if [[ -n "$envval" ]]; then printf '%s\n' "$envval"; return 0; fi
  cfg_get "$envname" "$CONF_FILE"
}

OLD_MODELS="$(old_value "$OLD_MODELS_ARG" MODEL_ROUTER_MODELS_DIR)"
OLD_SLOTS="$(old_value "$OLD_SLOTS_ARG" MODEL_ROUTER_SLOT_DIR)"
if [[ -n "$OLD_LOGS_ARG" ]]; then
  OLD_LOGS="$OLD_LOGS_ARG"
elif [[ -n "${MODEL_ROUTER_LOG_DIR:-}" ]]; then
  OLD_LOGS="$MODEL_ROUTER_LOG_DIR"
else
  OLD_LOGS="$HOME/.local/share/model-router"
fi
[[ -n "$OLD_MODELS" ]] && OLD_MODELS="$(realpath -m -- "$OLD_MODELS")"
[[ -n "$OLD_SLOTS" ]] && OLD_SLOTS="$(realpath -m -- "$OLD_SLOTS")"
OLD_LOGS="$(realpath -m -- "$OLD_LOGS")"

NEW_MODELS="$ROOT/models"
NEW_SLOTS="$ROOT/cache/slots"
NEW_LOGS="$ROOT/data/logs"

run() {
  if (( DRY_RUN )); then printf '  [dry-run] %s\n' "$*"; else "$@"; fi
}

die() { printf 'error: %s\n' "$*" >&2; exit 1; }

same_device() {
  [[ -e "$1" ]] || return 1
  local probe
  probe="$(dirname -- "$2")"
  while [[ ! -e "$probe" && "$probe" != "/" && "$probe" != "." ]]; do
    probe="$(dirname -- "$probe")"
  done
  [[ "$(stat -c %d -- "$1")" == "$(stat -c %d -- "$probe")" ]]
}

dir_empty() { [[ -d "$1" && -z "$(ls -A -- "$1" 2>/dev/null)" ]]; }

broken_symlinks() {
  find "$1" -xtype l -print 2>/dev/null || true
}

is_service_active() { systemctl --user is-active --quiet "$UNIT_NAME" 2>/dev/null; }

stop_service() {
  if is_service_active; then
    log "stopping $UNIT_NAME (the router drains and saves warm slots on SIGTERM)"
    run systemctl --user stop "$UNIT_NAME"
    return 0
  fi
  log "$UNIT_NAME is not running"
}

start_service() {
  run systemctl --user daemon-reload
  run systemctl --user enable "$UNIT_NAME"
  run systemctl --user start "$UNIT_NAME"
}

# environment.d is only read when the user manager starts. Drop the old
# per-directory variables from the live manager environment too, or the
# service inherits MODEL_ROUTER_MODELS_DIR pointing at the moved tree.
unset_legacy_env() {
  run systemctl --user unset-environment \
    MODEL_ROUTER_MODELS_DIR MODEL_ROUTER_SLOT_DIR \
    MODEL_ROUTER_GGUF_DIR MODEL_ROUTER_BONSAI_DIR MODEL_ROUTER_QWEN4_DIR
}

wait_health() {
  (( DRY_RUN )) && return 0
  local i body
  for i in $(seq 1 60); do
    if body="$(curl -fsS -m 3 "http://127.0.0.1:${PORT}/health" 2>/dev/null)"; then
      if grep -Fq "$ROOT" <<<"$body"; then
        log "router healthy on :${PORT} (root=$ROOT)"
        return 0
      fi
      warn "router answers on :${PORT} but /health does not mention $ROOT yet"
    fi
    sleep 1
  done
  die "router did not become healthy on :${PORT} within 60s"
}

# Move one directory to a new path. Rename on the same mount, otherwise rsync
# with verification and only then remove the source.
move_tree() {
  local src="$1" dst="$2" label="$3"
  if [[ ! -e "$src" ]]; then
    if [[ -d "$dst" ]] && ! dir_empty "$dst"; then
      log "$label: $src is gone and $dst is populated — already migrated"
    else
      warn "$label: $src does not exist, nothing to move"
    fi
    return 0
  fi
  if [[ -e "$dst" ]]; then
    if dir_empty "$dst"; then
      run rmdir -- "$dst"
    else
      die "$label: destination $dst is not empty; refusing to overwrite (move it away or pass a clean --root)"
    fi
  fi
  run mkdir -p -- "$(dirname -- "$dst")"
  if same_device "$src" "$dst"; then
    log "$label: rename $src -> $dst (same mount)"
    run mv -- "$src" "$dst"
  else
    log "$label: $src and $dst are on different mounts; rsync + verify"
    run rsync -aH --remove-source-files -- "$src/" "$dst/"
    if (( ! DRY_RUN )) && find "$src" -type f -print -quit | grep -q .; then
      die "$label: rsync left files behind in $src; not removing the source"
    fi
    run rm -rf -- "$src"
  fi
}

# Logs live as loose files in the old dir, so merge the contents.
move_logs() {
  local src="$1" dst="$2"
  [[ -d "$src" ]] || { warn "logs: $src does not exist, nothing to move"; return 0; }
  if dir_empty "$src"; then
    log "logs: $src is empty"
    return 0
  fi
  run mkdir -p -- "$dst"
  if same_device "$src" "$dst"; then
    log "logs: move contents of $src -> $dst"
    if (( DRY_RUN )); then
      printf '  [dry-run] mv %s/* %s/\n' "$src" "$dst"
    else
      find "$src" -mindepth 1 -maxdepth 1 -exec mv -t "$dst" -- {} +
    fi
  else
    log "logs: $src and $dst are on different mounts; rsync + verify"
    run rsync -a --remove-source-files -- "$src/" "$dst/"
    if (( ! DRY_RUN )) && find "$src" -type f -print -quit | grep -q .; then
      die "logs: rsync left files behind in $src; not removing the source"
    fi
    run rmdir -- "$src" 2>/dev/null || true
  fi
}

write_config() {
  local tmp
  log "writing $CONF_FILE (only MODEL_ROUTER_DIR)"
  if (( DRY_RUN )); then
    printf '  [dry-run] MODEL_ROUTER_DIR=%s\n' "$ROOT"
    return 0
  fi
  tmp="$(mktemp "${CONF_FILE}.XXXXXX")"
  cat >"$tmp" <<EOF
# Machine-local model-router paths (systemd user manager environment).
# Single data root: cache/, data/ and models/ are derived from it.
MODEL_ROUTER_DIR=$ROOT
EOF
  chmod 600 "$tmp"
  mv -- "$tmp" "$CONF_FILE"
}

restore_config() {
  local bak="$1"
  if [[ -n "$bak" && -f "$bak" ]]; then
    log "restoring $CONF_FILE from $bak"
    run cp -a -- "$bak" "$CONF_FILE"
  else
    warn "no config backup to restore"
  fi
}

restore_unit() {
  local bak="$1"
  if [[ -n "$bak" && -f "$bak" ]]; then
    log "restoring $UNIT_FILE from $bak"
    run cp -a -- "$bak" "$UNIT_FILE"
  else
    warn "no unit backup to restore"
  fi
}

# Undo the recorded migration. Best effort: log what cannot be undone and keep
# the old paths usable with a symlink into the new root.
do_rollback() {
  MIG_ROLLING=1
  trap - ERR
  set +e
  printf '\n=== rollback ===\n'
  [[ -f "$STATE_FILE" ]] && . "$STATE_FILE"
  stop_service
  if [[ -n "${MIG_OLD_MODELS:-}" ]]; then
    move_back "$NEW_MODELS" "$MIG_OLD_MODELS" "models"
  fi
  if [[ -n "${MIG_OLD_SLOTS:-}" ]]; then
    move_back "$NEW_SLOTS" "$MIG_OLD_SLOTS" "slots"
  fi
  if [[ -n "${MIG_OLD_LOGS:-}" && -d "$NEW_LOGS" ]]; then
    mkdir -p "$MIG_OLD_LOGS"
    find "$NEW_LOGS" -mindepth 1 -maxdepth 1 -exec mv -t "$MIG_OLD_LOGS" -- {} + 2>/dev/null
  fi
  restore_config "${MIG_CONFIG_BAK:-}"
  restore_unit "${MIG_UNIT_BAK:-}"
  systemctl --user daemon-reload 2>/dev/null
  start_service
  wait_health
  printf 'rollback finished\n'
  exit 1
}

move_back() {
  local from="$1" to="$2" label="$3"
  [[ -e "$from" ]] || { log "rollback $label: $from absent, skip"; return 0; }
  if [[ -e "$to" ]]; then
    if dir_empty "$to"; then rmdir -- "$to"; else
      warn "rollback $label: $to not empty; leaving $from in place"
      return 0
    fi
  fi
  mkdir -p "$(dirname -- "$to")"
  if mv -- "$from" "$to" 2>/dev/null; then
    log "rollback $label: $from -> $to"
  elif same_device "$from" "$to"; then
    warn "rollback $label failed; leaving $from in place"
  else
    rsync -aH --remove-source-files -- "$from/" "$to/" && rm -rf -- "$from" \
      && log "rollback $label: rsync $from -> $to"
  fi
}

abort() {
  printf 'error: %s\n' "$*" >&2
  if (( MIG_LIVE )) && (( ! MIG_ROLLING )); then
    do_rollback
  fi
  exit 1
}
trap 'abort "command failed at line $LINENO"' ERR

# ---- rollback mode -------------------------------------------------------

if (( ROLLBACK )); then
  [[ -f "$STATE_FILE" ]] || die "no migration state at $STATE_FILE; nothing to roll back"
  MIG_LIVE=1
  do_rollback
fi

# ---- preflight (also the whole of --dry-run) -----------------------------

log "root:       $ROOT"
log "models:     ${OLD_MODELS:-<none>} -> $NEW_MODELS"
log "slots:      ${OLD_SLOTS:-<none>} -> $NEW_SLOTS"
log "logs:       $OLD_LOGS -> $NEW_LOGS"

for pair in "${OLD_MODELS:-}|$NEW_MODELS" "${OLD_SLOTS:-}|$NEW_SLOTS"; do
  src="${pair%%|*}" dst="${pair#*|}"
  [[ -n "$src" && -e "$src" ]] || continue
  if [[ -e "$dst" ]] && ! dir_empty "$dst"; then
    die "destination $dst already exists and is not empty; refusing to overwrite $src"
  fi
  if same_device "$src" "$dst"; then
    log "mount check: $(basename "$src") shares a mount with $ROOT (rename, instant)"
  else
    warn "mount check: $(basename "$src") is on another mount (rsync copy + verify)"
  fi
done

if [[ -n "$OLD_MODELS" && -d "$OLD_MODELS" ]]; then
  broken="$(broken_symlinks "$OLD_MODELS")"
  if [[ -n "$broken" ]]; then
    warn "broken symlinks under $OLD_MODELS (before moving):"
    printf '%s\n' "$broken" | sed 's/^/  /' >&2
    die "fix the symlinks first; a relative ngram link must survive the move"
  fi
  log "symlink check: no broken links under $OLD_MODELS"
fi

if (( DRY_RUN )); then
  log ""
  log "dry-run plan:"
  log "  1. back up $CONF_FILE and $UNIT_FILE"
  stop_service
  log "  2. move models/slots (rename when possible) and merge logs"
  move_tree "${OLD_MODELS:-$NEW_MODELS}" "$NEW_MODELS" "models"
  move_tree "${OLD_SLOTS:-$NEW_SLOTS}" "$NEW_SLOTS" "slots"
  move_logs "$OLD_LOGS" "$NEW_LOGS"
  log "  3. write the config:"
  write_config
  log "  4. clear the old variables from the user manager environment"
  unset_legacy_env
  log "  5. regenerate $UNIT_FILE with $REPO_DIR/scripts/setup-service.sh --root $ROOT --no-start"
  log "  6. start $UNIT_NAME and wait for /health"
  log ""
  log "dry-run: nothing changed"
  exit 0
fi

# ---- live migration ------------------------------------------------------

MIG_LIVE=1

run mkdir -p -- "$ROOT/models" "$ROOT/cache/slots" "$ROOT/data/logs" "$ROOT/data/strata"

stamp="$(date +%Y%m%d-%H%M%S)"
config_bak="$CONF_FILE.bak-$stamp"
unit_bak=""
[[ -f "$CONF_FILE" ]] && cp -a -- "$CONF_FILE" "$config_bak"
if [[ -f "$UNIT_FILE" ]]; then
  mkdir -p -- "$ROOT/data/backups"
  unit_bak="$ROOT/data/backups/$UNIT_NAME.bak-$stamp"
  cp -a -- "$UNIT_FILE" "$unit_bak"
fi

{
  printf 'MIG_OLD_MODELS=%q\n' "$OLD_MODELS"
  printf 'MIG_OLD_SLOTS=%q\n' "$OLD_SLOTS"
  printf 'MIG_OLD_LOGS=%q\n' "$OLD_LOGS"
  printf 'MIG_CONFIG=%q\n' "$CONF_FILE"
  printf 'MIG_CONFIG_BAK=%q\n' "$config_bak"
  printf 'MIG_UNIT_BAK=%q\n' "$unit_bak"
} >"$STATE_FILE"

stop_service

move_tree "${OLD_MODELS:-/nonexistent/old-models}" "$NEW_MODELS" "models"
move_tree "${OLD_SLOTS:-/nonexistent/old-slots}" "$NEW_SLOTS" "slots"
move_logs "$OLD_LOGS" "$NEW_LOGS"

broken="$(broken_symlinks "$NEW_MODELS")"
if [[ -n "$broken" ]]; then
  printf 'broken symlinks after the move:\n%s\n' "$broken" >&2
  abort "the model tree has broken symlinks at the new location"
fi
log "symlink check: model tree is intact at $NEW_MODELS"

write_config

unset_legacy_env

MODEL_ROUTER_DIR="$ROOT" MODEL_ROUTER_MAIN_DIR="$REPO_DIR" \
  "$REPO_DIR/scripts/setup-service.sh" --root "$ROOT" --no-start

start_service
wait_health

log ""
log "migration complete:"
log "  models: $NEW_MODELS"
log "  slots:  $NEW_SLOTS"
log "  logs:   $NEW_LOGS"
log "  config: $CONF_FILE (backup: $config_bak)"
log "  state:  $STATE_FILE (undo: $0 --root $ROOT --rollback)"