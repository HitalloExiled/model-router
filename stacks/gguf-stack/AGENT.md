# AGENT.md

Guidance for coding agents working in this repository.

## Release tags

- Tag system milestones with annotated semver tags: `vMAJOR.MINOR.PATCH`.
- `MINOR`: behavior or launcher change. `PATCH`: backward-compatible fix.
- Tag `model-router` for each system milestone: the stacks (gguf, bonsai,
  qwen4) are part of this repo now.
- Never move or reuse a published tag. Push tags explicitly:
  `git push origin vX.Y.Z`.
- Run `./check.sh` before tagging.

## llama.cpp image pin

- `serve-llama.sh` and the router's `LLAMA_IMAGE` pin
  `ghcr.io/ggml-org/llama.cpp:server-cuda@sha256:ae96e52f8b2106ea82bad786ee2d08bb9b0a8c93403df9c27ae1bf065a118089`
  (`b12464`, revision `d3c3e24`, 2026-11-17). Both must name the same digest.
- Per-build `server-cuda-bNNNNN` tags stopped at `b12429`, so the mutable
  `server-cuda` tag is the only channel and the digest is what actually
  freezes the build.
- `qwen4-stack` pins its own digest (`b12973`); bumping one family must not
  silently move the other.
- To bump: pull the new image, boot a profile, smoke test
  reasoning/tool calls/prefix cache, then update both files with the new
  digest.
- Rollback: `ghcr.io/ggml-org/llama.cpp:server-cuda-b12375` via
  `MODEL_ROUTER_LLAMA_IMAGE` (and `b12110`/v0.9.0 before that).
