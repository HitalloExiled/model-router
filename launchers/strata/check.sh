#!/usr/bin/env bash
# strata check: serve.sh syntax, profile/tier parsing, stage layout, slot key,
# dry-run env translation, fast-boot gating, fast-fail exit mapping and the
# no-download contract.
#
# Hermetic: a stub `docker` on PATH answers image inspect and (for the exit
# tests) run, so this never pulls the image, touches the GPU or downloads.
set -euo pipefail

# The caller's runtime env must not steer the translation asserts: the router
# exports MODEL_ROUTER_STRATA_PLE_IO=mmap, which the fast-path config below
# does not carry, so every fast-boot test would silently fall back.
unset MODEL_ROUTER_STRATA_PLE_IO

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT

bash -n "$root/serve.sh"

# ---- stub docker ----
mkdir -p "$tmp/bin"
cat > "$tmp/bin/docker" <<'SH'
#!/usr/bin/env bash
case "$1" in
  image)
    [[ "${STUB_IMAGE_FAIL:-0}" == "1" ]] && exit 1
    for a in "$@"; do last="$a"; done
    case " $* " in *" -f "*) printf '%s\n' "${STUB_IMAGE_ID:-$last}" ;; esac
    exit 0 ;;
  container)
    # 1 = no container with that name (the real docker's answer when absent).
    exit "${STUB_CONTAINER_EXISTS:-1}" ;;
  rm)
    [[ -n "${STUB_RM_LOG:-}" ]] && printf '%s\n' "$*" >> "$STUB_RM_LOG"
    exit 0 ;;
  run)
    [[ -n "${STUB_RUN_TEXT:-}" ]] && printf '%s\n' "$STUB_RUN_TEXT"
    exit "${STUB_RUN_EXIT:-0}" ;;
  *) exit 0 ;;
esac
SH
chmod +x "$tmp/bin/docker"
export PATH="$tmp/bin:$PATH"

# ---- model tree (sparse stubs; only sizes/names matter) ----
mods="$tmp/models"
mkdir -p "$mods/Qwen4-35B-A3B/UD-IQ3_XXS" \
         "$mods/Qwen4-35B-A3B/GSQ-RCO-IQ3_XXS" \
         "$mods/Qwen3.8-27B/IQ3_S-gsq-rco" \
         "$mods/Bonsai-2.5-27B/PTQ1_0-mtp"
q4ud="$mods/Qwen4-35B-A3B/UD-IQ3_XXS"
q4gsq="$mods/Qwen4-35B-A3B/GSQ-RCO-IQ3_XXS"
q38="$mods/Qwen3.8-27B/IQ3_S-gsq-rco"
bon="$mods/Bonsai-2.5-27B/PTQ1_0-mtp"
truncate -s 17214963808 "$q4ud/Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf"
truncate -s 15537914144 "$q4ud/Qwen4-35B-A3B-UD-IQ3_XXS-00002-of-00002.gguf"
truncate -s 899283200  "$q4ud/Qwen4-35B-A3B-mmproj-F16.gguf"
truncate -s 15537914144 "$q4gsq/Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf"
truncate -s 21760487616 "$q4gsq/Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00002-of-00002.gguf"
truncate -s 12100000000 "$q38/Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf"
truncate -s 11800000000 "$q38/Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf"
truncate -s 899283200  "$q38/mmproj-Qwen3.8-27B-BF16.gguf"
truncate -s 6200000000 "$bon/Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf"
truncate -s 600000000  "$bon/Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf"

data="$tmp/data"
export MODEL_ROUTER_MODELS_DIR="$mods"
export MODEL_ROUTER_STRATA_DATA_DIR="$data"
run() { "$root/serve.sh" "$@"; }
slot_key() { run "$@"; }

# ---- CLI contract ----
run --help >/dev/null
list="$(run --list)"
grep -q '^qwen4:UD-IQ3_XXS$' <<<"$list"
grep -q 'Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf' <<<"$list"
est="$(run --profile qwen4:UD-IQ3_XXS:1x256k --estimate)"
grep -q 'Estimate: qwen4:UD-IQ3_XXS:1x256k' <<<"$est"

# Only <family>:<variant>:<tier> is accepted.
! run --profile iq4xs-2x128k --slot-key >/dev/null 2>&1
! run --profile 2x128k --slot-key >/dev/null 2>&1
! run --profile qwen4:UD-IQ3_XXS --slot-key >/dev/null 2>&1
! run --profile qwen3.8:IQ3_S-gsq-rco:2x128k:extra --slot-key >/dev/null 2>&1
! run --profile llama:UD-IQ3_XXS:1x256k --slot-key >/dev/null 2>&1
! run --profile qwen4:UD-IQ3_XXS:256k --slot-key >/dev/null 2>&1
! run --profile "qwen4:../UD-IQ3_XXS:1x256k" --slot-key >/dev/null 2>&1

# ---- slot key ----
key="$(slot_key --profile qwen4:UD-IQ3_XXS:1x256k --slot-key)"
[[ "$key" =~ ^strata-[0-9a-f]{10}$ ]]
[[ "$key" == "$(slot_key --profile qwen4:UD-IQ3_XXS:1x256k --slot-key)" ]]
[[ "$key" != "$(slot_key --profile qwen4:GSQ-RCO-IQ3_XXS:1x256k --slot-key)" ]]
[[ "$key" != "$(slot_key --profile qwen4:UD-IQ3_XXS:1x128k --slot-key)" ]]
[[ "$key" != "$(slot_key --profile qwen4:UD-IQ3_XXS:1x256k --context 65536 --slot-key)" ]]
[[ "$key" != "$(slot_key --profile qwen4:UD-IQ3_XXS:1x256k --parallel 2 --slot-key)" ]]
[[ "$key" != "$(slot_key --profile qwen4:UD-IQ3_XXS:1x256k --mmproj on --slot-key)" ]]
[[ "$key" != "$(MODEL_ROUTER_STRATA_IMAGE=other:tag slot_key --profile qwen4:UD-IQ3_XXS:1x256k --slot-key)" ]]
# Works before the image/model gates (the router asks at stop/boot time).
[[ "$(MODEL_ROUTER_MODELS_DIR="$tmp/empty" slot_key --profile qwen4:UD-IQ3_XXS:1x256k --slot-key)" =~ ^strata- ]]

# ---- dry-run: env translation ----
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- 'MODEL_PATH=/model' <<<"$out"
grep -q -- 'FAMILY=qwen4-35b-a3b' <<<"$out"
grep -q -- 'MODEL=UD-IQ3_XXS' <<<"$out"
grep -q -- 'CONTEXT=262144' <<<"$out"
grep -q -- 'PARALLEL=1' <<<"$out"
grep -q -- 'KV=q4_0' <<<"$out"
grep -q -- 'VISION=off' <<<"$out"
grep -q -- 'DRAFTING=off' <<<"$out"
grep -q -- 'STRATA_SET=prefill=512' <<<"$out"
grep -q -- 'vram-reserve-mib=300' <<<"$out"
# The memory ceiling: 1x256k -> 4096 MiB cache, 8192 MiB floor, 42 GiB cgroup.
grep -q -- 'conversation-cache-mib=4096' <<<"$out"
grep -q -- 'conversation-cache-min-free-mib=8192' <<<"$out"
grep -q -- '--memory 42g' <<<"$out"
grep -q -- '--memory-swap 42g' <<<"$out"
grep -q -- '--cidfile ' <<<"$out"
grep -q -- 'HF_HUB_OFFLINE=1' <<<"$out"
grep -q -- '--label model-router.engine=strata' <<<"$out"
grep -q -- '--name model-router-strata' <<<"$out"
grep -q -- '--label model-router.profile=qwen4:UD-IQ3_XXS:1x256k' <<<"$out"
grep -q -- '--label model-router.mmproj=off' <<<"$out"
grep -q -- ':/model:ro' <<<"$out"
grep -q -- ':/src:ro' <<<"$out"
grep -q -- ':/data:z' <<<"$out"
# The engine's --help probe segfaults upstream (issue #7754); core=0 keeps the
# 129 MB core dump out of systemd-coredump in both boot modes.
grep -q -- '--ulimit core=0' <<<"$out"
grep -q -- 'ghcr.io/niko1221/strata:0.2.31-cuda13' <<<"$out"
! grep -qE 'curl|wget|hf download|huggingface-cli' <<<"$out"

out="$(run --profile qwen4:GSQ-RCO-IQ3_XXS:2x192k --no-vram-check --dry-run)"
grep -q -- 'CONTEXT=393216' <<<"$out"
grep -q -- 'PARALLEL=2' <<<"$out"
grep -q -- 'MODEL=GSQ-RCO-IQ3_XXS' <<<"$out"
# 2x192k is the tier that peaked at 51.5 GB before the ceiling: 6 GiB cache,
# 8 GiB floor, 44 GiB cgroup.
grep -q -- 'conversation-cache-mib=6144' <<<"$out"
grep -q -- '--memory 44g' <<<"$out"
# PLE table residency rides in STRATA_SET. The launcher default is auto (no
# flag: the engine's residency policy); an install sets
# MODEL_ROUTER_STRATA_PLE_IO=mmap to put the table in reclaimable page cache
# instead of mlock'ing 20.3 GiB, and a ple-io= inside STRATA_SET wins.
! grep -q -- 'ple-io=' <<<"$out"
out="$(MODEL_ROUTER_STRATA_PLE_IO=mmap run --profile qwen4:GSQ-RCO-IQ3_XXS:2x192k --no-vram-check --dry-run)"
grep -q -- 'ple-io=mmap' <<<"$out"
out="$(MODEL_ROUTER_STRATA_PLE_IO=ram run --profile qwen4:GSQ-RCO-IQ3_XXS:2x192k --no-vram-check --dry-run)"
grep -q -- 'ple-io=ram' <<<"$out"
! grep -q -- 'ple-io=mmap' <<<"$out"
out="$(MODEL_ROUTER_STRATA_PLE_IO=auto run --profile qwen4:GSQ-RCO-IQ3_XXS:2x192k --no-vram-check --dry-run)"
! grep -q -- 'ple-io=' <<<"$out"
out="$(MODEL_ROUTER_STRATA_SET='ple-io=direct' \
  run --profile qwen4:GSQ-RCO-IQ3_XXS:2x192k --no-vram-check --dry-run)"
grep -q -- 'ple-io=direct' <<<"$out"
! grep -q -- 'ple-io=mmap' <<<"$out"
! MODEL_ROUTER_STRATA_PLE_IO=bogus run --profile qwen4:GSQ-RCO-IQ3_XXS:2x192k --no-vram-check --dry-run >/dev/null 2>&1
# The env wins over a ple-io= already in STRATA_SET? No: the explicit --set
# entry is the caller's own pin, so the default of the knob never duplicates it.
out="$(MODEL_ROUTER_STRATA_PLE_IO=mmap MODEL_ROUTER_STRATA_SET='ple-io=direct' \
  run --profile qwen4:GSQ-RCO-IQ3_XXS:2x192k --no-vram-check --dry-run)"
grep -q -- 'ple-io=direct' <<<"$out"
! grep -q -- 'ple-io=mmap' <<<"$out"

out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --context 65536 --parallel 1 --no-vram-check --dry-run)"
grep -q -- 'CONTEXT=65536' <<<"$out"
grep -q -- 'PARALLEL=1' <<<"$out"

# Vision: auto turns on for a -vision tier, explicit on for any tier; the
# staged reader must be named mmproj* (the image's scanner requires it).
out="$(run --profile qwen4:UD-IQ3_XXS:1x64k-vision --no-vram-check --dry-run)"
grep -q -- 'VISION=on' <<<"$out"
grep -q -- 'CONTEXT=65536' <<<"$out"
[[ -L "$data/stage/UD-IQ3_XXS/mmproj-BF16.gguf" ]]
[[ "$(readlink "$data/stage/UD-IQ3_XXS/mmproj-BF16.gguf")" == /src/* ]]
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --mmproj on --no-vram-check --dry-run)"
grep -q -- 'VISION=on' <<<"$out"

# The stage carries the body and the second shard, both as /src symlinks.
[[ -L "$data/stage/UD-IQ3_XXS/Qwen4-35B-A3B-UD-IQ3_XXS-00001-of-00002.gguf" ]]
[[ "$(readlink "$data/stage/UD-IQ3_XXS/Qwen4-35B-A3B-UD-IQ3_XXS-00002-of-00002.gguf")" == /src/* ]]

# ---- fast boot: a prepared tier starts serve.server directly ----
# Build the pieces the fast path needs, next to the staged symlinks.
prep="$data/Strata-data/models/qwen4-35b-a3b/prepared/UD-IQ3_XXS"
mkdir -p "$prep" "$data/Strata-data/packs/qwen4-35b-a3b-ud-iq3_xxs/tokenizer" \
         "$data/state/strata/launch"
: > "$prep/x.prepared.json"
: > "$prep/trunk.gguf"
: > "$prep/expert-profile.bin"
cat > "$data/state/strata/launch/mr-qwen4-ud-iq3_xxs-1x256k.json" <<'JSON'
{
  "tokenizer": "/data/Strata-data/packs/qwen4-35b-a3b-ud-iq3_xxs/tokenizer",
  "args": ["--pack", "/data/Strata-data/packs/qwen4-35b-a3b-ud-iq3_xxs",
           "--native", "/data/Strata-data/models/qwen4-35b-a3b/prepared/UD-IQ3_XXS/trunk.gguf",
           "--expert-profile", "/data/Strata-data/models/qwen4-35b-a3b/prepared/UD-IQ3_XXS/expert-profile.bin",
           "--kv", "q4_0", "--max-context", "262144",
           "--prefill", "512", "--vram-reserve-mib", "300",
           "--conversation-cache-mib", "4096",
           "--conversation-cache-min-free-mib", "8192"]
}
JSON

sidecar="$data/state/strata/launch/mr-qwen4-ud-iq3_xxs-1x256k.json.image"

# A config with no sidecar has unknown provenance: the entrypoint rewrites it.
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- 'MODEL_PATH=/model' <<<"$out"
grep -q -- 'model-router.boot=entrypoint' <<<"$out"
[[ ! -e "$sidecar" ]]
# The entrypoint marks the config only once the server reports ready; a boot
# that dies before it must not vouch for a config it never rewrote.
STUB_RUN_TEXT='not ready yet' \
  run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check >/dev/null
[[ ! -e "$sidecar" ]]
# A leftover container holding the fixed name (crash, killed docker client) is
# dropped before the start: `docker run --name` would otherwise fail with "name
# is already in use".
rmlog="$tmp/rm.log"
STUB_CONTAINER_EXISTS=0 STUB_RM_LOG="$rmlog" STUB_RUN_TEXT='not ready yet' \
  run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check >/dev/null 2>&1
grep -qx 'rm -f model-router-strata' "$rmlog"
STUB_RUN_TEXT='Serving on port 18093. Watch it: x' \
  run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check >/dev/null
grep -qx 'ghcr.io/niko1221/strata:0.2.31-cuda13' "$sidecar"

out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- '-m serve.server --engine strata' <<<"$out"
grep -q -- '--config /data/state/strata/launch/mr-qwen4-ud-iq3_xxs-1x256k.json' <<<"$out"
grep -q -- '--slot-save-path /data/Strata-data/slots' <<<"$out"
grep -q -- '--parallel 1' <<<"$out"
grep -q -- 'STRATA_NO_ACQUIRE=1' <<<"$out"
grep -q -- 'model-router.boot=fast' <<<"$out"
# The entrypoint's settings are not used in this mode.
! grep -q -- 'MODEL_PATH=/model' <<<"$out"

# An install that sets the env asks for --ple-io, and this config predates it:
# the key is in STRATA_SET but absent from the config, so the boot takes the
# entrypoint once and rewrites the config with the flag.
out="$(MODEL_ROUTER_STRATA_PLE_IO=mmap run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- 'model-router.boot=entrypoint' <<<"$out"
grep -q -- 'ple-io=mmap' <<<"$out"

# A different context is not the config's: fall back to the entrypoint.
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --context 65536 --no-vram-check --dry-run)"
grep -q -- 'MODEL_PATH=/model' <<<"$out"
grep -q -- 'model-router.boot=entrypoint' <<<"$out"

# A vision request against a text-only config falls back too.
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --mmproj on --no-vram-check --dry-run)"
grep -q -- 'VISION=on' <<<"$out"
grep -q -- 'model-router.boot=entrypoint' <<<"$out"

# Text and vision keep separate presets: a prepared vision config plus its
# image sidecar takes the fast path.
vision_cfg="$data/state/strata/launch/mr-qwen4-ud-iq3_xxs-1x256k-vision.json"
sed 's/"--kv"/"--vision", "--kv"/; s/^{/{"vision": {"mmproj": "\/model\/mmproj-BF16.gguf"},/' \
  "$data/state/strata/launch/mr-qwen4-ud-iq3_xxs-1x256k.json" > "$vision_cfg"
cp "$sidecar" "${vision_cfg}.image"
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --mmproj on --no-vram-check --dry-run)"
grep -q -- 'model-router.boot=fast' <<<"$out"
grep -q -- '--config /data/state/strata/launch/mr-qwen4-ud-iq3_xxs-1x256k-vision.json' <<<"$out"
rm -f "$vision_cfg" "${vision_cfg}.image"

# A config whose sidecar names another image is not trusted: the entrypoint
# rebuilds it and the mismatch drops the stale sidecar.
printf 'sha256:another-image\n' > "$sidecar"
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- 'MODEL_PATH=/model' <<<"$out"
[[ ! -e "$sidecar" ]]
# Without a ready line the sidecar stays gone, so the retry is still entrypoint.
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- 'model-router.boot=entrypoint' <<<"$out"
# A ready entrypoint writes it, so the boot after that one is fast again.
STUB_RUN_TEXT='Serving on port 18093. Watch it: x' \
  run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check >/dev/null
[[ -s "$sidecar" ]]
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- 'model-router.boot=fast' <<<"$out"

# A prepared file the config names is gone: fall back.
mv "$prep/trunk.gguf" "$tmp/trunk.saved"
out="$(run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- 'MODEL_PATH=/model' <<<"$out"
mv "$tmp/trunk.saved" "$prep/trunk.gguf"

# A --set value the config does not carry: fall back.
out="$(MODEL_ROUTER_STRATA_SET='prefill=1024 vram-reserve-mib=300' \
  run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- 'MODEL_PATH=/model' <<<"$out"

# The knob itself turns it off.
out="$(MODEL_ROUTER_STRATA_FAST_BOOT=0 run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run)"
grep -q -- 'MODEL_PATH=/model' <<<"$out"
grep -q -- 'model-router.boot=entrypoint' <<<"$out"
grep -q -- '--ulimit core=0' <<<"$out"

# ---- family mapping and body selection ----
out="$(run --profile qwen3.8:IQ3_S-gsq-rco:1x96k --no-vram-check --dry-run)"
grep -q -- 'FAMILY=qwen3.8-27b' <<<"$out"
grep -q -- 'MODEL=IQ3_S-gsq-rco' <<<"$out"
[[ -L "$data/stage/IQ3_S-gsq-rco/Qwen3.8-27B-GSQ-RCO-IQ3_S.gguf" ]]
# The *-mtp.gguf sidecar is a drafter, not the model: it must not be staged.
[[ ! -e "$data/stage/IQ3_S-gsq-rco/Qwen3.8-27B-GSQ-RCO-IQ3_S-mtp.gguf" ]]

out="$(run --profile bonsai-2.5:PTQ1_0-mtp:1x256k --no-vram-check --dry-run)"
grep -q -- 'FAMILY=bonsai-2.5-27b' <<<"$out"
# Bonsai's only file is *-mtp.gguf; it is the model and must be staged.
[[ -L "$data/stage/PTQ1_0-mtp/Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf" ]]

# muse-glimmer has no Strata build: the launcher itself answers exit 4, before
# any model or image gate, so the router caches the incompatibility.
run --profile muse-glimmer:UD-Q4_K_XL:1x256k --dry-run >/dev/null 2>&1 \
  && { printf 'expected incompatibility exit for muse-glimmer\n' >&2; exit 1; } || [[ $? -eq 4 ]]

# ---- gates ----
# Missing vision encoder is exit 2.
! run --profile qwen4:GSQ-RCO-IQ3_XXS:1x256k --mmproj on --no-vram-check --dry-run >/dev/null 2>&1
# Missing model is exit 2.
! MODEL_ROUTER_MODELS_DIR="$tmp/empty" run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run >/dev/null 2>&1
# Missing (or stubbed-uninspectable) image is exit 2.
! STUB_IMAGE_FAIL=1 run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check --dry-run >/dev/null 2>&1

# ---- fast-fail mapping: an incompatibility is exit 4; anything else keeps rc ----
STUB_RUN_EXIT=5 STUB_RUN_TEXT='strata: this model type is not supported by the Strata engine' \
  run --profile bonsai-2.5:PTQ1_0-mtp:1x256k --no-vram-check >/dev/null 2>&1 \
  && { printf 'expected incompatibility exit\n' >&2; exit 1; } || [[ $? -eq 4 ]]
STUB_RUN_EXIT=5 STUB_RUN_TEXT='something unrelated broke' \
  run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check >/dev/null 2>&1 \
  && { printf 'expected exit 5\n' >&2; exit 1; } || [[ $? -eq 5 ]]
# The image validates catalog names before loading and reports an unknown
# family/variant/size with exit 2: those are incompatibilities, not missing
# files (the launcher's own gates already took exit 2 for that).
STUB_RUN_EXIT=2 STUB_RUN_TEXT="strata: There is no model called 'PTQ1_0-mtp'. Did you mean 'IQ1_M'?" \
  run --profile bonsai-2.5:PTQ1_0-mtp:1x256k --no-vram-check >/dev/null 2>&1 \
  && { printf 'expected incompatibility exit\n' >&2; exit 1; } || [[ $? -eq 4 ]]
STUB_RUN_EXIT=2 STUB_RUN_TEXT='strata: There is no model family called '\''bonsai-2.5-27b'\''.' \
  run --profile bonsai-2.5:PTQ1_0-mtp:1x256k --no-vram-check >/dev/null 2>&1 \
  && { printf 'expected incompatibility exit\n' >&2; exit 1; } || [[ $? -eq 4 ]]
STUB_RUN_EXIT=2 STUB_RUN_TEXT='strata: Qwen3.8-Flash-Next has no size GSQ-RCO-IQ3_S. It offers: Q2_0' \
  run --profile qwen3.8:IQ3_S-gsq-rco:1x96k --no-vram-check >/dev/null 2>&1 \
  && { printf 'expected incompatibility exit\n' >&2; exit 1; } || [[ $? -eq 4 ]]
# A runtime failure with exit 2 (e.g. OOM) must not be cached as unsupported.
STUB_RUN_EXIT=2 STUB_RUN_TEXT='CUDA out of memory' \
  run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check >/dev/null 2>&1 \
  && { printf 'expected exit 2\n' >&2; exit 1; } || [[ $? -eq 2 ]]
STUB_RUN_EXIT=0 run --profile qwen4:UD-IQ3_XXS:1x256k --no-vram-check >/dev/null

printf '%s\n' 'strata checks passed.'