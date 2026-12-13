#!/usr/bin/env python3
"""A/B harness: llama.cpp vs Strata, driven only through the router's public API.

The harness owns the router process (it stops the systemd unit first), so the
engine flag can change between units. Each measurement is a normal
/v1/chat/completions request; timings come from the response `timings` block
(both engines emit it) and the wall clock. Quality is checked against
checks.jsonl (tool calls and readable images).

Raw output goes to --out: results.jsonl, checks-results.jsonl, vram.csv,
docker.csv, router-<n>-<engine>.log, meta.json and, at the end, summary.csv,
summary.json and verdict.txt.

Run from run.sh. Nothing is written outside --out and /tmp/opencode.
"""
from __future__ import annotations

import argparse
import base64
import csv
import datetime as dt
import json
import os
import shutil
import signal
import statistics
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
INSTALL = Path(os.environ.get("MODEL_ROUTER_INSTALL_DIR") or HERE.parents[1]).resolve()
DATA_ROOT = Path(os.environ.get("MODEL_ROUTER_DIR") or "").resolve() if os.environ.get("MODEL_ROUTER_DIR") else None
BIN = INSTALL / "src/ModelRouter/bin/Release/net11.0/linux-x64/publish/model-router"
SERVICE = "model-router.net.service"
ENGINE_ORDER = ["llama.cpp", "strata"]
DEFAULT_TIERS = [
    "qwen4:UD-IQ4_XS:2x128k",
    "qwen4:UD-IQ3_XXS:1x256k",
    "qwen4:GSQ-RCO-IQ3_XXS:2x192k",
]
BOOT_TIMEOUT = 3600
REQUEST_TIMEOUT = 1800


def utcnow() -> str:
    return dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds")


def log(msg: str) -> None:
    print(f"[{utcnow()}] {msg}", flush=True)


def read_jsonl(path: Path) -> list[dict]:
    out = []
    for line in path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if line:
            out.append(json.loads(line))
    return out


def http_json(port: int, path: str, body: dict | None = None, timeout: int = 60):
    url = f"http://127.0.0.1:{port}{path}"
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, headers={"Content-Type": "application/json"})
    t0 = time.perf_counter()
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            raw = r.read()
            wall = time.perf_counter() - t0
            try:
                js = json.loads(raw)
            except Exception:
                js = None
            return r.status, js, wall, raw[:4000].decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        wall = time.perf_counter() - t0
        raw = e.read()
        try:
            js = json.loads(raw)
        except Exception:
            js = None
        return e.code, js, wall, raw[:4000].decode("utf-8", "replace")
    except Exception as e:  # connection refused, timeout, ...
        return 0, None, time.perf_counter() - t0, repr(e)


def health(port: int):
    _, js, _, _ = http_json(port, "/health", timeout=10)
    return js or {}


def port_closed(port: int) -> bool:
    status, _, _, _ = http_json(port, "/health", timeout=2)
    return status == 0


class Router:
    """Owns one router process for one engine unit."""

    def __init__(self, engine: str, port: int, backend_port: int, out: Path, slot_persist: bool):
        self.engine = engine
        self.port = port
        self.backend_port = backend_port
        self.out = out
        self.slot_persist = slot_persist
        self.proc: subprocess.Popen | None = None
        self.log_path: Path | None = None
        self.seq = 0
        self.shutdown_s: float | None = None

    def env(self) -> dict:
        env = {k: v for k, v in os.environ.items() if not k.startswith("MODEL_ROUTER_")}
        env.update({
            "MODEL_ROUTER_DIR": str(DATA_ROOT),
            "MODEL_ROUTER_INSTALL_DIR": str(INSTALL),
            "MODEL_ROUTER_PORT": str(self.port),
            "MODEL_ROUTER_BACKEND_PORT": str(self.backend_port),
            "MODEL_ROUTER_IDLE_SEC": "21600",
            "MODEL_ROUTER_INFERENCE_ENGINE": self.engine,
            "MODEL_ROUTER_SLOT_PERSIST": "1" if self.slot_persist else "0",
            "MODEL_ROUTER_QWEN38_SERVE_SH": str(INSTALL / "launchers/llama.cpp/serve.sh"),
            "MODEL_ROUTER_BONSAI_SERVE_SH": str(INSTALL / "launchers/prism/serve.sh"),
            "MODEL_ROUTER_QWEN4_SERVE_SH": str(INSTALL / "launchers/llama.cpp/serve.sh"),
            "MODEL_ROUTER_STRATA_SERVE_SH": str(INSTALL / "launchers/strata/serve.sh"),
        })
        return env

    def _stop_service(self) -> None:
        subprocess.run(["systemctl", "--user", "stop", SERVICE],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=900)
        # The unit saves warm slots on SIGTERM; wait for the port to close.
        deadline = time.time() + 900
        while time.time() < deadline:
            if port_closed(self.port):
                return
            time.sleep(2)

    def start(self, timeout: int = 180) -> None:
        if not BIN.exists():
            raise SystemExit(f"router binary missing: {BIN}\nrun scripts/build-router.sh")
        self._stop_service()
        # Best-effort stop of a leftover backend from a previous unit.
        http_json(self.port, "/admin/backend/stop", timeout=900)
        deadline = time.time() + 120
        while time.time() < deadline and not port_closed(self.port):
            time.sleep(1)
        self.seq += 1
        self.log_path = self.out / f"router-{self.seq:02d}-{self.engine.replace('.', '')}.log"
        self.proc = subprocess.Popen(
            [str(BIN)], env=self.env(), stdout=self.log_path.open("w"),
            stderr=subprocess.STDOUT, start_new_session=True,
        )
        deadline = time.time() + timeout
        last = {}
        while time.time() < deadline:
            last = health(self.port)
            if last.get("status") == "router-ok":
                got = last.get("engine")
                if got == self.engine:
                    log(f"router up: engine={got} pid={self.proc.pid}")
                    return
                raise SystemExit(f"router reports engine={got!r}, wanted {self.engine!r}")
            if self.proc.poll() is not None:
                raise SystemExit(f"router exited rc={self.proc.returncode}; see {self.log_path}")
            time.sleep(1)
        raise SystemExit(f"router did not answer /health; last={last}")

    def stop(self) -> None:
        if self.proc is None:
            return
        t0 = time.perf_counter()
        http_json(self.port, "/admin/backend/stop", timeout=900)
        self.proc.terminate()
        try:
            self.proc.wait(timeout=600)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait(timeout=30)
        self.shutdown_s = time.perf_counter() - t0
        self.proc = None
        deadline = time.time() + 120
        while time.time() < deadline and not port_closed(self.port):
            time.sleep(1)


TOOL_DEFS = [
    {"type": "function", "function": {
        "name": "get_weather", "description": "Get the current weather for a city",
        "parameters": {"type": "object", "properties": {"city": {"type": "string"}}, "required": ["city"]}}},
    {"type": "function", "function": {
        "name": "get_time", "description": "Get the current time in a timezone",
        "parameters": {"type": "object", "properties": {"timezone": {"type": "string"}}, "required": ["timezone"]}}},
    {"type": "function", "function": {
        "name": "search_docs", "description": "Search the local documentation",
        "parameters": {"type": "object", "properties": {"query": {"type": "string"}}, "required": ["query"]}}},
    {"type": "function", "function": {
        "name": "convert_units", "description": "Convert a value between units",
        "parameters": {"type": "object", "properties": {
            "value": {"type": "number"}, "from": {"type": "string"}, "to": {"type": "string"}},
            "required": ["value", "from", "to"]}}},
]


def chat_body(model: str, messages: list, max_tokens: int = 512, tools: list | None = None) -> dict:
    body = {"model": model, "messages": messages, "max_tokens": max_tokens,
            "temperature": 0, "seed": 1234}
    if tools:
        body["tools"] = tools
        body["tool_choice"] = "auto"
    return body


def timings(js: dict | None) -> dict:
    if not js:
        return {}
    t = js.get("timings") or {}
    out = {
        "prompt_n": t.get("prompt_n"),
        "prompt_ms": t.get("prompt_ms"),
        "cache_n": t.get("cache_n"),
        "predicted_n": t.get("predicted_n"),
        "predicted_ms": t.get("predicted_ms"),
        "decode_tps": t.get("predicted_per_second"),
        "prefill_tps": t.get("prompt_per_second"),
        "finish": (js.get("choices") or [{}])[0].get("finish_reason"),
    }
    return out


def _one_match(got, want) -> bool:
    if isinstance(want, str) and isinstance(got, str):
        return want.strip().lower() == got.strip().lower()
    if isinstance(want, (int, float)) and isinstance(got, (int, float)):
        return abs(float(want) - float(got)) <= 1e-6
    return got == want


def args_match(got: dict, want: dict) -> bool:
    for k, v in want.items():
        if k not in got:
            return False
        # A list is the set of accepted spellings ("km" or "kilometers").
        options = v if isinstance(v, list) else [v]
        if not any(_one_match(got[k], o) for o in options):
            return False
    return True


def build_filler(corpus: str, target_tokens: int) -> str:
    # Qwen tokenizes this corpus at ~5 chars/token; the numbered markers break
    # the merge across repeated block boundaries so the ratio stays stable and
    # the real prompt_n is close to the target. The count is always recorded.
    n = int(target_tokens * 5.0)
    parts = []
    total = 0
    i = 0
    while total < n:
        piece = f"[{i:05d}] {corpus} "
        parts.append(piece)
        total += len(piece)
        i += 1
    return "".join(parts)[:n]


class Sampler(threading.Thread):
    """Samples nvidia-smi every second and docker stats every fifth second."""

    def __init__(self, out: Path):
        super().__init__(daemon=True)
        self.out = out
        self.stop_ev = threading.Event()
        self.vram = open(out / "vram.csv", "w", newline="", encoding="utf-8")
        self.vram_w = csv.writer(self.vram)
        self.vram_w.writerow(["ts", "used_mib", "free_mib"])
        self.docker = open(out / "docker.csv", "w", newline="", encoding="utf-8")
        self.docker_w = csv.writer(self.docker)
        self.docker_w.writerow(["ts", "id", "name", "mem", "cpu"])

    def run(self) -> None:
        i = 0
        while not self.stop_ev.is_set():
            try:
                r = subprocess.run(
                    ["nvidia-smi", "--query-gpu=memory.used,memory.free", "--format=csv,noheader,nounits"],
                    capture_output=True, text=True, timeout=10)
                used, free = [x.strip() for x in r.stdout.strip().split(",")[:2]]
                self.vram_w.writerow([utcnow(), used, free])
                self.vram.flush()
            except Exception:
                pass
            if i % 5 == 0:
                try:
                    r = subprocess.run(
                        ["docker", "stats", "--no-stream", "--format", "{{.ID}}|{{.Name}}|{{.MemUsage}}|{{.CPUPerc}}"],
                        capture_output=True, text=True, timeout=20)
                    for line in r.stdout.splitlines():
                        parts = line.split("|")
                        if len(parts) == 4:
                            self.docker_w.writerow([utcnow(), *parts])
                    self.docker.flush()
                except Exception:
                    pass
            i += 1
            self.stop_ev.wait(1)

    def stop(self) -> None:
        self.stop_ev.set()
        self.join(timeout=30)
        self.vram.close()
        self.docker.close()


class Recorder:
    def __init__(self, out: Path):
        self.out = out
        self.results = (out / "results.jsonl").open("a", encoding="utf-8")
        self.checks = (out / "checks-results.jsonl").open("a", encoding="utf-8")
        self.meta: list[dict] = []

    def add(self, row: dict) -> None:
        self.results.write(json.dumps(row, ensure_ascii=False) + "\n")
        self.results.flush()

    def check(self, row: dict) -> None:
        self.checks.write(json.dumps(row, ensure_ascii=False) + "\n")
        self.checks.flush()

    def close(self) -> None:
        self.results.close()
        self.checks.close()


def make_images(out: Path, words: list[str]) -> dict[str, Path]:
    imgdir = out / "img"
    imgdir.mkdir(exist_ok=True)
    made = {}
    try:
        from PIL import Image, ImageDraw, ImageFont
    except Exception:
        return made
    for word in words:
        p = imgdir / f"{word}.png"
        img = Image.new("RGB", (720, 260), "white")
        d = ImageDraw.Draw(img)
        try:
            font = ImageFont.truetype("/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf", 110)
        except Exception:
            font = ImageFont.load_default()
        d.text((28, 62), word, fill="black", font=font)
        img.save(p)
        made[word] = p
    return made


def load_images(checks: list[dict], out: Path) -> dict[str, str]:
    words = [c["word"] for c in checks if c.get("kind") == "vision"]
    paths = make_images(out, words)
    b64 = {}
    for word, p in paths.items():
        b64[word] = base64.b64encode(p.read_bytes()).decode()
    return b64


def record_measurement(rec: Recorder, base: dict, kind: str, status: int, js, wall: float,
                       extra: dict | None = None) -> None:
    row = dict(base)
    row.update({"kind": kind, "ts": utcnow(), "status": status, "wall_s": round(wall, 3)})
    row.update(timings(js))
    if extra:
        row.update(extra)
    rec.add(row)


def run_quality(port: int, model: str, prompts: list[dict], checks: list[dict],
                images: dict[str, str], rec: Recorder, base: dict) -> None:
    tool_prompts = {p["id"]: p for p in prompts if p.get("kind") == "tool"}
    for c in [c for c in checks if c.get("kind") == "tool"]:
        p = tool_prompts.get(c["id"], {"prompt": c["id"]})
        status, js, wall, raw = http_json(
            port, "/v1/chat/completions",
            chat_body(model, [{"role": "user", "content": p["prompt"]}], max_tokens=256, tools=TOOL_DEFS),
            timeout=REQUEST_TIMEOUT)
        name = args = None
        detail = ""
        if status == 200 and js:
            msg = (js.get("choices") or [{}])[0].get("message") or {}
            calls = msg.get("tool_calls") or []
            if calls:
                fn = calls[0].get("function") or {}
                name = fn.get("name")
                try:
                    args = json.loads(fn.get("arguments") or "{}")
                except Exception:
                    args = {}
                detail = f"{name} {json.dumps(args, ensure_ascii=False)}"
            else:
                detail = "no tool_call content=" + str(msg.get("content"))[:140]
        else:
            detail = f"status={status} {raw[:140]}"
        passed = status == 200 and name == c["name"] and isinstance(args, dict) and args_match(args, c["args"])
        rec.check({**base, "kind": "tool", "id": c["id"], "pass": passed,
                   "name": name, "args": args, "detail": detail, "wall_s": round(wall, 3)})
        log(f"    tool {c['id']}: {'PASS' if passed else 'FAIL'} {detail}")

    for c in [c for c in checks if c.get("kind") == "vision"]:
        word = c["word"]
        data = images.get(word)
        if not data:
            rec.check({**base, "kind": "vision", "id": c["id"], "pass": False, "detail": "no image (PIL missing)"})
            continue
        content = [
            {"type": "text", "text": f"What word is written in the image? Reply with only the word."},
            {"type": "image_url", "image_url": {"url": "data:image/png;base64," + data}},
        ]
        status, js, wall, raw = http_json(
            port, "/v1/chat/completions",
            chat_body(model, [{"role": "user", "content": content}], max_tokens=256),
            timeout=REQUEST_TIMEOUT)
        passed = status == 200 and word.lower() in raw.lower()
        rec.check({**base, "kind": "vision", "id": c["id"], "pass": passed,
                   "word": word, "detail": raw[:160], "wall_s": round(wall, 3)})
        log(f"    vision {word}: {'PASS' if passed else 'FAIL'}")


def run_unit(engine: str, cycle: int, order_idx: int, tiers: list[str], loads: list[int],
             prompts: list[dict], checks: list[dict], images: dict[str, str],
             args, out: Path, rec: Recorder) -> None:
    log(f"=== cycle {cycle} unit {order_idx}: engine={engine} ===")
    router = Router(engine, args.port, args.backend_port, out, args.slot_persist)
    try:
        router.start()
        corpus = next(p["text"] for p in prompts if p.get("kind") == "corpus")
        question = next(p.get("question", "Reply READY.") for p in prompts if p.get("kind") == "load")
        for ti, tier in enumerate(tiers):
            base = {"engine": engine, "cycle": cycle, "round": (cycle - 1) * 2 + (order_idx // 2),
                    "tier": tier, "boot_kind": "cold" if ti == 0 else "swap"}
            status, js, wall, raw = http_json(
                args.port, "/v1/chat/completions",
                chat_body(tier, [{"role": "user", "content": "Reply with exactly: OK"}], max_tokens=8),
                timeout=BOOT_TIMEOUT)
            h = health(args.port)
            actual = h.get("engine")
            record_measurement(rec, {**base, "actual_engine": actual, "fallback": h.get("engine_fallback")},
                               "boot", status, js, wall)
            log(f"  boot {tier}: HTTP {status} {wall:.1f}s actual={actual} fallback={h.get('engine_fallback')}")
            if status != 200:
                log(f"  {tier}: boot failed ({status}); skipping loads")
                continue
            if actual != engine:
                log(f"  {tier}: fell back to {actual}; not mixing engines, skipping loads")
                continue

            for target in loads:
                filler = build_filler(corpus, target)
                # A unique first line per target keeps the prefill cold: the
                # prefix cache is keyed from token 0, and without this the 95k
                # prompt would reuse the 8k/32k prefix measured just before.
                header = f"[workload {target} tokens]\n"
                msgs = [{"role": "user", "content":
                         header + "Read the notes below and answer the final question.\n\n" + filler +
                         "\n\nQuestion: " + question}]
                label = f"{target // 1000}k"

                status, js, wall, _ = http_json(
                    args.port, "/v1/chat/completions",
                    chat_body(tier, msgs, max_tokens=1), timeout=REQUEST_TIMEOUT)
                record_measurement(rec, base, "prefill", status, js, wall, {"load": label, "target": target})
                log(f"    prefill {label}: HTTP {status} {wall:.1f}s {timings(js)}")

                status, js, wall, _ = http_json(
                    args.port, "/v1/chat/completions",
                    chat_body(tier, msgs, max_tokens=512), timeout=REQUEST_TIMEOUT)
                record_measurement(rec, base, "decode", status, js, wall, {"load": label, "target": target})
                log(f"    decode  {label}: HTTP {status} {wall:.1f}s tps={timings(js).get('decode_tps')}")

                cache_msgs = msgs + [
                    {"role": "assistant", "content": "READY"},
                    {"role": "user", "content": "Repeat the word."},
                ]
                status, js, wall, _ = http_json(
                    args.port, "/v1/chat/completions",
                    chat_body(tier, cache_msgs, max_tokens=1), timeout=REQUEST_TIMEOUT)
                record_measurement(rec, base, "cache", status, js, wall, {"load": label, "target": target})
                log(f"    cache   {label}: HTTP {status} {wall:.1f}s cache_n={timings(js).get('cache_n')}")

        if args.quality and tiers:
            base = {"engine": engine, "cycle": cycle, "round": (cycle - 1) * 2 + (order_idx // 2),
                    "tier": tiers[-1], "actual_engine": health(args.port).get("engine")}
            run_quality(args.port, tiers[-1], prompts, checks, images, rec, base)
    finally:
        router.stop()
        rec.meta.append({"engine": engine, "cycle": cycle, "unit": order_idx,
                         "shutdown_s": round(router.shutdown_s or 0, 2), "log": str(router.log_path)})


def summarize(out: Path, tiers: list[str]) -> dict:
    all_rows = read_jsonl(out / "results.jsonl")
    checks = read_jsonl(out / "checks-results.jsonl")
    # Drop cycle 1 (warm-up) and any row whose actual engine differs. Load rows
    # carry no actual_engine: they are only recorded when the boot row matched,
    # so a missing key means "same engine".
    rows = [r for r in all_rows if r.get("cycle", 1) > 1 and r.get("status") == 200
            and r.get("actual_engine", r.get("engine")) == r.get("engine")]
    groups: dict[tuple, list] = {}
    for r in rows:
        key = (r["engine"], r["tier"], r["kind"], r.get("load", "-"))
        groups.setdefault(key, []).append(r)

    summary = []
    for key, rs in sorted(groups.items()):
        engine, tier, kind, load = key
        for metric in ("wall_s", "prompt_ms", "cache_n", "predicted_ms", "decode_tps", "prefill_tps"):
            vals = [r[metric] for r in rs if isinstance(r.get(metric), (int, float))]
            if not vals:
                continue
            vals_sorted = sorted(vals)
            p95 = vals_sorted[min(len(vals_sorted) - 1, int(round(0.95 * (len(vals_sorted) - 1))))]
            summary.append({"engine": engine, "tier": tier, "kind": kind, "load": load,
                            "metric": metric, "n": len(vals), "median": round(statistics.median(vals), 3),
                            "p95": round(p95, 3)})
    with (out / "summary.csv").open("w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=["engine", "tier", "kind", "load", "metric", "n", "median", "p95"])
        w.writeheader()
        w.writerows(summary)
    (out / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")

    # Verdict inputs, not an automatic decision.
    def cell(engine, tier, kind, load, metric="decode_tps", field="median"):
        for s in summary:
            if (s["engine"], s["tier"], s["kind"], s["load"], s["metric"]) == (
                    engine, tier, kind, load, metric):
                return s[field]
        return None

    def med(rs, field):
        vals = [r[field] for r in rs if isinstance(r.get(field), (int, float))]
        return round(statistics.median(vals), 3) if vals else None

    def ratio(engine_a, engine_b, tier, kind, load, metric):
        a = cell(engine_a, tier, kind, load, metric)
        b = cell(engine_b, tier, kind, load, metric)
        return (a, b, b / a if a and b else None)

    lines = []
    decode_ratios = []
    ttft_ratios = []
    for tier in tiers:
        for load in ("8k", "32k", "95k"):
            a, b, r = ratio("llama.cpp", "strata", tier, "decode", load, "decode_tps")
            if r is not None:
                lines.append(f"decode {tier} {load}: llama={a} strata={b} strata/llama={r:.3f}")
                decode_ratios.append((tier, load, r))
        for load in ("32k", "95k"):
            a, b, r = ratio("llama.cpp", "strata", tier, "prefill", load, "prompt_ms")
            if r is not None:
                lines.append(f"prefill {tier} {load}: llama={a}ms strata={b}ms strata/llama={r:.3f}")
                ttft_ratios.append((tier, load, r))
        for boot_kind in ("cold", "swap"):
            a = med([r for r in all_rows if r.get("cycle", 1) > 1 and r["kind"] == "boot"
                        and r["engine"] == "llama.cpp" and r["tier"] == tier
                        and r.get("boot_kind") == boot_kind], "wall_s")
            b = med([r for r in all_rows if r.get("cycle", 1) > 1 and r["kind"] == "boot"
                        and r["engine"] == "strata" and r["tier"] == tier
                        and r.get("boot_kind") == boot_kind], "wall_s")
            if a is not None and b is not None:
                lines.append(f"boot {tier} {boot_kind}: llama={a}s strata={b}s delta={b - a:+.1f}s")
    for kind in ("tool", "vision"):
        for engine in ENGINE_ORDER:
            cs = [c for c in checks if c.get("kind") == kind and c.get("engine") == engine
                  and c.get("cycle", 1) > 1]
            if cs:
                ok = sum(1 for c in cs if c.get("pass"))
                lines.append(f"quality {kind} {engine}: {ok}/{len(cs)}")

    # Criteria from the plan. Decode compares the two tiers named there
    # (2x128k and 1x256k); the harness measured 8k/32k/95k instead of
    # 1k/8k/32k/95k, so "at least 2 of the measured contexts" is used.
    criterion_tiers = [t for t in tiers if "2x128k" in t or "1x256k" in t]
    c1_tiers = [x for x in decode_ratios if x[0] in criterion_tiers]
    faster = [x for x in c1_tiers if x[2] >= 1.10]
    worst = min((x[2] for x in c1_tiers), default=None)
    c1_decode = len(faster) >= 2 and worst is not None and worst >= 0.95
    c1_ttft = any(x[0] in criterion_tiers and x[2] <= 0.80 for x in ttft_ratios)
    c1 = c1_decode or c1_ttft
    lines.append(f"criterion 1 decode: +10% in {len(faster)}/{len(c1_tiers)} contexts, "
                 f"worst={worst:.3f} -> {'PASS' if c1_decode else 'FAIL'}"
                 if worst is not None else "criterion 1 decode: no data")
    lines.append(f"criterion 1 ttft (>=20% faster at 32k/95k): "
                 f"{'PASS' if c1_ttft else 'FAIL'}")

    quality_ok = True
    for kind in ("tool", "vision"):
        for engine in ENGINE_ORDER:
            cs = [c for c in checks if c.get("kind") == kind and c.get("engine") == engine
                  and c.get("cycle", 1) > 1]
            if cs and any(not c.get("pass") for c in cs):
                quality_ok = False
    c2 = quality_ok
    lines.append(f"criterion 2 quality: {'PASS' if c2 else 'FAIL'}")

    failures = [r for r in all_rows if r.get("cycle", 1) > 1
                and (r.get("status") != 200 or r.get("fallback"))]
    c3_stable = not failures
    max_boot_delta = None
    for tier in tiers:
        a = cell("llama.cpp", tier, "boot", "-", "wall_s")
        b = cell("strata", tier, "boot", "-", "wall_s")
        if a is not None and b is not None:
            d = b - a
            max_boot_delta = d if max_boot_delta is None else max(max_boot_delta, d)
    c3_boot = max_boot_delta is not None and max_boot_delta <= 30
    c3 = c3_stable and c3_boot
    lines.append(f"criterion 3 stability: failures={len(failures)} "
                 f"max_boot_delta={max_boot_delta:+.1f}s "
                 f"-> {'PASS' if c3 else 'FAIL'}"
                 if max_boot_delta is not None else f"criterion 3 stability: failures={len(failures)}")
    lines.append("criterion 4 fallback: strata supports only the qwen4 variants of the matrix; "
                 "qwen3.8/Bonsai fall back (see s8) -> note")

    decision = "strata" if (c1 and c2 and c3) else "llama.cpp"
    lines.append(f"DECISION: default={decision} "
                 f"(decode={'pass' if c1_decode else 'fail'}, ttft={'pass' if c1_ttft else 'fail'}, "
                 f"quality={'pass' if c2 else 'fail'}, stability={'pass' if c3 else 'fail'})")
    if decision == "llama.cpp":
        lines.append("Strata stays opt-in via MODEL_ROUTER_INFERENCE_ENGINE=strata; "
                     "the global flag cannot be default per tier.")
    (out / "verdict.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")
    return {"groups": len(summary), "verdict": lines, "decision": decision}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--engines", default="llama.cpp,strata")
    ap.add_argument("--tiers", default=",".join(DEFAULT_TIERS))
    ap.add_argument("--loads", default="8192,32768,95000")
    ap.add_argument("--cycles", type=int, default=3)
    ap.add_argument("--order", default="llama.cpp,strata,strata,llama.cpp")
    ap.add_argument("--port", type=int, default=18090)
    ap.add_argument("--backend-port", type=int, default=8080)
    ap.add_argument("--out", default="")
    ap.add_argument("--slot-persist", action="store_true",
                    help="keep the slot cache (default off: cold, engine-neutral prefill)")
    ap.add_argument("--no-quality", dest="quality", action="store_false")
    ap.add_argument("--quick", action="store_true")
    args = ap.parse_args()

    if DATA_ROOT is None or not str(DATA_ROOT):
        raise SystemExit("MODEL_ROUTER_DIR must point at the data root")
    engines = [e.strip() for e in args.engines.split(",") if e.strip()]
    tiers = [t.strip() for t in args.tiers.split(",") if t.strip()]
    loads = [int(x) for x in args.loads.split(",") if x.strip()]
    order = [e.strip() for e in args.order.split(",") if e.strip()]
    if len(engines) == 1:
        order = engines[:]
    if args.quick:
        tiers = tiers[:1]
        loads = loads[:1]
        args.cycles = 1
    out = Path(args.out) if args.out else Path("/tmp/opencode/ab-engines") / dt.datetime.now().strftime("%Y%m%d-%H%M%S")
    out.mkdir(parents=True, exist_ok=True)

    prompts = read_jsonl(HERE / "prompts.jsonl")
    checks = read_jsonl(HERE / "checks.jsonl")
    images = load_images(checks, out)

    meta = {
        "started": utcnow(), "install": str(INSTALL), "root": str(DATA_ROOT),
        "binary": str(BIN), "tiers": tiers, "loads": loads, "cycles": args.cycles,
        "order": order, "slot_persist": args.slot_persist,
        "git": subprocess.run(["git", "-C", str(INSTALL), "rev-parse", "HEAD"],
                              capture_output=True, text=True).stdout.strip(),
        "driver": subprocess.run(["nvidia-smi", "--query-gpu=driver_version,name",
                                  "--format=csv,noheader"], capture_output=True, text=True).stdout.strip(),
        "images": subprocess.run(["docker", "images", "--format", "{{.Repository}}:{{.Tag}} {{.ID}}"],
                                 capture_output=True, text=True).stdout.splitlines(),
    }

    rec = Recorder(out)
    sampler = Sampler(out)
    sampler.start()
    try:
        for cycle in range(1, args.cycles + 1):
            for idx, engine in enumerate(order):
                if engine not in engines:
                    continue
                run_unit(engine, cycle, idx, tiers, loads, prompts, checks, images, args, out, rec)
    finally:
        sampler.stop()
        rec.close()
        meta["finished"] = utcnow()
        meta["units"] = rec.meta
        (out / "meta.json").write_text(json.dumps(meta, indent=2), encoding="utf-8")
        result = summarize(out, tiers)
        log(f"summary written to {out} ({result['groups']} groups)")
        print("\n".join(result["verdict"]))
    return 0


if __name__ == "__main__":
    sys.exit(main())