"""Client side of etch's optional profiler (docs/PROFILING.md).

The plugin records spans (GET /v1/profile, /v1/profile/trace); this module records the client's own spans (request
round trips, artifact transfers, job polling) while ``etch ... --profile`` runs, merges them into the plugin's Chrome
trace as a separate "etch client" track (pid 2), and renders ``etch profile report``. Off unless enabled: every hook is
one attribute check. Span details are route templates and sizes only, never file names or parameter values.
"""
from __future__ import annotations

import contextlib
import json
import re
import threading
import time
from pathlib import Path
from typing import Any, Iterator

CLIENT_PID = 2
_ID = re.compile(r"(?<=/v1/jobs/)[^/?]+|(?<=/v1/ipc-sessions/)[^/?]+|(?<=/artifacts/)(?!content)[^/?]+")


def route_template(method: str, path: str) -> str:
    """``GET /v1/jobs/{id}``: method plus route without query, ids replaced (the plugin's http.request detail)."""
    return f"{method} {_ID.sub('{id}', path.partition('?')[0])}"


class ClientProfiler:
    """In-memory client spans (Chrome trace "X" events, Unix microseconds). Thread-safe; bounded."""

    MAX_EVENTS = 100_000

    def __init__(self) -> None:
        self.enabled = False
        self.events: list[dict] = []
        self.job_ids: list[str] = []
        self._local = threading.local()
        self._lock = threading.Lock()

    def start(self) -> None:
        with self._lock:
            self.enabled, self.events, self.job_ids = True, [], []

    def stop(self) -> None:
        self.enabled = False

    @contextlib.contextmanager
    def span(self, name: str, detail: str | None = None) -> Iterator[dict]:
        """A client span; yields its args dict (add sizes/counts). No-op when off."""
        if not self.enabled:
            yield {}
            return
        depth = getattr(self._local, "depth", 0)
        self._local.depth = depth + 1
        args: dict[str, Any] = {} if detail is None else {"detail": detail}
        started = time.time_ns()
        try:
            yield args
        finally:
            self._local.depth = depth
            ended = time.time_ns()
            with self._lock:
                if len(self.events) < self.MAX_EVENTS:
                    self.events.append({"name": name, "cat": "client", "ph": "X", "ts": started / 1000.0,
                                        "dur": (ended - started) / 1000.0, "pid": CLIENT_PID,
                                        "tid": threading.get_ident() % 1_000_000, "args": args})

    def note_job(self, job_id: str | None) -> None:
        if self.enabled and job_id and job_id not in self.job_ids:
            self.job_ids.append(job_id)

    def trace_events(self) -> list[dict]:
        with self._lock:
            events = list(self.events)
        tids = sorted({event["tid"] for event in events})
        meta = [{"name": "process_name", "ph": "M", "pid": CLIENT_PID, "tid": 0, "args": {"name": "etch client"}}]
        meta += [{"name": "thread_name", "ph": "M", "pid": CLIENT_PID, "tid": tid, "args": {"name": f"client thread {i}"}}
                 for i, tid in enumerate(tids)]
        return meta + sorted(events, key=lambda event: (event["ts"], -event["dur"]))

    def summary(self) -> dict:
        """Totals per client span name (ms): what the client spent waiting on the network, polling or transferring."""
        rows: dict[str, dict] = {}
        with self._lock:
            events = list(self.events)
        for event in events:
            row = rows.setdefault(event["name"], {"name": event["name"], "count": 0, "total_ms": 0.0})
            row["count"] += 1
            row["total_ms"] += event["dur"] / 1000.0
        wall = (max(e["ts"] + e["dur"] for e in events) - min(e["ts"] for e in events)) / 1000.0 if events else 0.0
        return {"wall_ms": round(wall, 3), "spans": sorted(({**r, "total_ms": round(r["total_ms"], 3)} for r in rows.values()),
                                                          key=lambda r: -r["total_ms"])}


#: The process-wide client profiler (ManagedBridge hooks record into it while ``--profile`` runs).
CLIENT = ClientProfiler()


def merge_trace(server_trace: dict, client_events: list[dict]) -> dict:
    """The plugin's trace plus the client track: one file Perfetto/speedscope open as two processes."""
    merged = dict(server_trace)
    merged["traceEvents"] = list(server_trace.get("traceEvents") or []) + list(client_events)
    other = dict(server_trace.get("otherData") or {})
    other["client_events"] = sum(1 for event in client_events if event.get("ph") == "X")
    merged["otherData"] = other
    merged.setdefault("displayTimeUnit", "ms")
    return merged


def write_trace(path: Path, trace: dict) -> Path:
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name("." + path.name + ".tmp")
    temporary.write_text(json.dumps(trace, separators=(",", ":")), encoding="utf-8")
    temporary.replace(path)
    return path


def _ms(value: Any) -> str:
    return f"{float(value or 0):10.1f}"


def report_lines(report: dict, *, client: dict | None = None, top: int = 15) -> list[str]:
    """`etch profile report`: status, the top spans by self time, the per-action breakdown, the client summary."""
    events = report.get("events") or {}
    overhead = report.get("overhead") or {}
    state = "on" if report.get("enabled") else "off"
    scope = (report.get("options") or {}).get("scope", "all")
    lines = [f"profiling {state}  scope {scope if isinstance(scope, str) else ','.join(scope)}  wall {float(report.get('wall_ms') or 0):.1f} ms  "
             f"events {events.get('recorded', 0)} (retained {events.get('retained', 0)}, dropped {events.get('dropped', 0)})",
             f"profiler overhead ~{overhead.get('estimated_ms', 0)} ms ({overhead.get('estimated_pct_of_wall', 0)}% of wall, "
             f"{overhead.get('ns_per_span', 0)} ns/span)"]
    if report.get("job_filter"):
        lines.append("jobs: " + ", ".join(report["job_filter"]))
    spans = (report.get("spans") or [])[:top]
    if not spans:
        return lines + ["no spans recorded (start with `etch profile start`, or run a command with --profile)"]
    lines += ["", f"top {len(spans)} spans by self time", f"{'self ms':>10} {'self%':>6} {'total ms':>10} {'count':>7} {'p50':>8} {'p95':>8} {'max':>8}  name"]
    for row in spans:
        lines.append(f"{_ms(row.get('self_ms'))} {float(row.get('self_pct') or 0):6.1f} {_ms(row.get('total_ms'))} {row.get('count', 0):>7} "
                     f"{float(row.get('p50_ms') or 0):8.1f} {float(row.get('p95_ms') or 0):8.1f} {float(row.get('max_ms') or 0):8.1f}  {row.get('name')}")
    for action in report.get("actions") or []:
        lines += ["", f"{action.get('action')}: {action.get('jobs')} job(s), {float(action.get('total_ms') or 0):.1f} ms total, "
                      f"{float(action.get('mean_ms') or 0):.1f} ms mean, {action.get('wall_pct', 0)}% of wall"]
        for row in (action.get("top") or [])[:top]:
            lines.append(f"  {_ms(row.get('self_ms'))} {float(row.get('self_pct') or 0):6.1f}%  x{row.get('count', 0):<5} {row.get('name')}")
    if client and client.get("spans"):
        lines += ["", f"client: {client.get('wall_ms', 0):.1f} ms wall"]
        for row in client["spans"][:top]:
            lines.append(f"  {_ms(row.get('total_ms'))} ms  x{row.get('count', 0):<5} {row.get('name')}")
        server_ms = sum(float(action.get("total_ms") or 0) for action in report.get("actions") or [])
        http_ms = next((float(r["total_ms"]) for r in client["spans"] if r["name"] == "client.http"), 0.0)
        if server_ms and client.get("wall_ms"):
            lines.append(f"  server job time {server_ms:.1f} ms of {client['wall_ms']:.1f} ms client wall "
                         f"(network, queueing outside jobs and client work: {max(0.0, client['wall_ms'] - server_ms):.1f} ms; "
                         f"HTTP round trips {http_ms:.1f} ms)")
    return lines
