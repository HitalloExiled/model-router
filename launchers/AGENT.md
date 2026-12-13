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
  qwen4) are part of this repo now.
- Never move or reuse a published tag. Push tags explicitly:
  `git push origin vX.Y.Z`.
- Run each engine check (`launchers/*/check.sh`) before tagging.

## llama.cpp image pin

- `launchers/llama.cpp/serve.sh` and the router's `Qwen38Image` pin
  `ghcr.io/ggml-org/llama.cpp:server-cuda@sha256:ae96e52f8b2106ea82bad786ee2d08bb9b0a8c93403df9c27ae1bf065a118089`
  (`b12464`, revision `d3c3e24`, 2026-11-17). Both must name the same digest.
- Per-build `server-cuda-bNNNNN` tags stopped at `b12429`, so the mutable
  `server-cuda` tag is the only channel and the digest is what actually
  freezes the build.
- `qwen4` pins its own digest (`b12973`); bumping one family must not
  silently move the other.
- To bump: pull the new image, boot a profile, smoke test
  reasoning/tool calls/prefix cache, then update both files with the new
  digest.
- Rollback: `ghcr.io/ggml-org/llama.cpp:server-cuda-b12375` via
  `MODEL_ROUTER_QWEN38_IMAGE` (and `b12110`/v0.9.0 before that).
