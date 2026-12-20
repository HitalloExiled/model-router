# AGENT.md

Guidance for coding agents working in this repository.

## Branches, merge and push

- One branch per request: create it before the first edit and commit there,
  never on `main`. Name it for the work: `feat/<slug>`, `fix/<slug>`,
  `chore/<slug>`, `refactor/<slug>`, `docs/<slug>`.
- Commit on that branch as the work progresses; leave the branch's tree clean
  when you report back.
- Do not merge and do not push on your own. When the request is done, ask for
  permission to merge into `main` and push, and wait for the answer. The same
  applies to annotated tags and releases (see below).
- Leave `main` untouched until that permission arrives.

## Analyze before reporting done

- Run `make analyze` (`dotnet roslynator analyze ModelRouter.slnx`) before
  reporting any work as complete: it must report `0 diagnostics found`.
- The analyzer rules are a quality gate, not noise. Fix the code; do not
  suppress a rule. A narrow, justified suppression is acceptable only when the
  pattern is inherent to the framework, with the reason written next to it.
- A non-zero exit means diagnostics were found, not that the build failed. Do
  not call a task done while it is non-zero.
- `make build` and `make test` (`-c Release`) are separate gates: run them too
  when the change touches code.

## Release tags

- Tag system milestones with annotated semver tags: `vMAJOR.MINOR.PATCH`.
- `MINOR`: behavior or launcher change. `PATCH`: backward-compatible fix.
- Tag `model-router` for each system milestone: the families (qwen3.8, bonsai2.5,
  qwen4, muse-glimmer) are part of this repo now.
- Never move or reuse a published tag. Push tags explicitly:
  `git push origin vX.Y.Z`.
- Run each engine check (`launchers/*/check.sh`) before tagging.

## llama.cpp image pin

- `launchers/llama.cpp/serve.sh` and the router's `LlamaCppImage` pin
  `ghcr.io/ggml-org/llama.cpp@sha256:d940224284b7cff401b03b7b66e322ab76afbccfb09107d1a13f8e256ddface3`
  (`b13537`, revision `3e09b633`). One image for the whole engine (qwen3.8,
  qwen4 and muse-glimmer, one env: `MODEL_ROUTER_LLAMACPP_IMAGE`). Both files
  must name the same digest.
- Per-build `server-cuda-bNNNNN` tags stopped at `b12429`, so the mutable
  `server-cuda` tag is the only channel and the digest is what actually
  freezes the build.
- `b13537` is the first build with `muse-glimmer-1.5` in `libmtmd`; the
  2026-12-20 A/B measured no qwen4/qwen3.8 regression. A bump moves every
  family at once.
- To bump: pull the new image, boot a profile of each family, smoke test
  reasoning/tool calls/prefix cache, then update both files with the new
  digest.
- Rollback: `ghcr.io/ggml-org/llama.cpp:server-cuda-b12973` via
  `MODEL_ROUTER_LLAMACPP_IMAGE` (and `b12375` before that).
