# A/B: llama.cpp vs Strata

Reproducible comparison of the two inference engines behind the same router API.
The harness only uses `/v1/chat/completions`, `/v1/models`, `/health` and
`/admin/backend/stop`; it does not add a production code path.

- `prompts.jsonl` — the deterministic corpus, the three prefill targets and the
  tool/vision prompts.
- `checks.jsonl` — the objective expectations for the 10 tool calls (name +
  arguments) and the 3 images (the word that must appear in the answer).
- `bench.py` — driver; `run.sh` is the thin wrapper.
- Result files are written under `--out` (default
  `/tmp/opencode/ab-engines/<timestamp>/`):
  `results.jsonl`, `checks-results.jsonl`, `vram.csv`, `docker.csv`,
  `router-<n>-<engine>.log`, `meta.json`, and at the end `summary.csv`,
  `summary.json`, `verdict.txt`.

## Method

- 3 ABBA cycles: `llama.cpp, strata, strata, llama.cpp`. Cycle 1 is warm-up and
  is **excluded** from the medians; `bench.py` marks it in every row.
- Tiers: `qwen4:UD-IQ4_XS:2x128k`, `qwen4:UD-IQ3_XXS:1x256k`,
  `qwen4:GSQ-RCO-IQ3_XXS:2x192k`.
- Loads: ~8k, ~32k and ~95k tokens of the corpus; `prompt_n` is recorded, so
  the real token counts are in the data.
- Per load: cold prefill (`max_tokens=1`), 512-token decode, and a prefix-cache
  hit (same messages + one turn). Quality: 10 tool calls and 3 images on the
  last tier of each unit.
- Timing: `timings.prompt_ms` / `predicted_ms` from the response plus the wall
  clock; VRAM sampled at 1 Hz and `docker stats` every 5 s.
- If Strata cannot boot a tier and the router falls back, the row records the
  real `actual_engine` and the loads are skipped: the two engines are never
  mixed in one row.

## Fairness caveats

- Slot persistence is **off** (`MODEL_ROUTER_SLOT_PERSIST=0`) for both engines,
  so "prefill frio" is actually cold and a restored llama.cpp slot does not
  flatter one side. In production llama.cpp restores warm dumps on tier swaps,
  which makes its real swap cost lower than measured here; Strata v1 has no
  slot save/restore at all.
- The GPU must be idle: stop OpenCode sandbox sessions, builds and other
  containers first. `meta.json` records the driver, images and git revision.
- Strata needs ~22 GiB free and `prefill=512 vram-reserve-mib=300` (already in
  `launchers/strata/serve.sh`). The first boot of an unprepared variant pays
  the Strata prepare step; that is measured as boot and is why cycle 1 is
  discarded.
- The default service is stopped by the harness. Start it again with
  `systemctl --user start model-router.net.service` when the run is over.

## Verdict criteria (from the plan)

Strata becomes the default only if (1) decode median is ≥ +10% on 2x128k and
1x256k in at least 2 of the 4 contexts and never worse than -5%, or cold
prefill at 32k/95k is ≥ 20% faster; (2) quality is equal (10/10 tool calls,
same vision accuracy); (3) 0 OOM/restarts in 3 cycles and boot ≤ llama.cpp +
30 s; (4) fallback is rare in daily models. Otherwise the default stays
`llama.cpp` and Strata stays opt-in behind `MODEL_ROUTER_INFERENCE_ENGINE=strata`.
The measured numbers (not this file) are what changes the default.