"""Job progress on the command line.

The host reports ``progress`` on the job status route (``GET /v1/jobs/{id}``) while a job is queued or running:
``{label, done, total, rate, eta_s, elapsed_s, stalled, queue_ahead}``. While the CLI waits for a job it shows:

* on a terminal (stderr is a TTY): one line, redrawn in place, with a bar and the ETA, cleared when the job ends;
* when stderr is piped: a plain line when the step changes, and at most every ``plain_interval_s`` otherwise;
* with ``--json``: nothing (the caller does not install the display).

Older hosts without ``progress`` fall back to the ``/v1/activity`` lines (``etch_daily.ActivityProgress``) on a TTY.
Nothing here ever fails a job wait.
"""
from __future__ import annotations

import math
import shutil
import sys
import time
from typing import Any, Callable, TextIO

BAR_WIDTH = 24


def format_count(done: Any, total: Any) -> str:
    if not isinstance(done, (int, float)) or isinstance(done, bool):
        return ""
    if isinstance(total, (int, float)) and not isinstance(total, bool):
        return f"{_number(done)} / {_number(total)}"
    return f"{_number(done)} done"


def _number(value: float) -> str:
    return str(int(round(value))) if abs(value - round(value)) < 1e-9 else f"{value:.1f}"


def format_eta(seconds: Any) -> str:
    """Same wording as the panel: "almost done", "about 35 s left", "about 2 min left", "about 1 h 5 min left"."""
    if not isinstance(seconds, (int, float)) or isinstance(seconds, bool) or math.isnan(seconds) or seconds < 0:
        return ""
    if seconds < 5:
        return "almost done"
    if seconds < 60:
        return f"about {int(math.ceil(seconds / 5) * 5)} s left"
    if seconds < 3600:
        return f"about {max(1, int(round(seconds / 60)))} min left"
    hours = int(seconds // 3600)
    rest = int(round((seconds - hours * 3600) / 60))
    if rest == 60:
        hours, rest = hours + 1, 0
    return f"about {hours} h left" if rest == 0 else f"about {hours} h {rest} min left"


def format_elapsed(seconds: Any) -> str:
    whole = int(seconds) if isinstance(seconds, (int, float)) and not isinstance(seconds, bool) and seconds > 0 else 0
    return f"{whole // 3600}:{whole // 60 % 60:02d}:{whole % 60:02d}" if whole >= 3600 else f"{whole // 60}:{whole % 60:02d}"


def fraction(progress: dict) -> float | None:
    done, total = progress.get("done"), progress.get("total")
    if isinstance(done, (int, float)) and isinstance(total, (int, float)) and total > 0:
        return min(1.0, max(0.0, done / total))
    return None


def bar(value: float | None, width: int = BAR_WIDTH, tick: int = 0) -> str:
    """``[#########...............]``; an unknown fraction is a moving ``<=>`` block (ASCII only: any console)."""
    if value is None:
        block = max(3, width // 4)
        start = tick % max(1, width - block + 1)
        return "[" + "." * start + "<" + "=" * (block - 2) + ">" + "." * (width - start - block) + "]"
    filled = int(round(value * width))
    return "[" + "#" * filled + "." * (width - filled) + "]"


def timing(progress: dict) -> str:
    elapsed = format_elapsed(progress.get("elapsed_s"))
    if progress.get("stalled"):
        return elapsed + ", waiting"
    eta = format_eta(progress.get("eta_s"))
    return f"{elapsed}, {eta}" if eta else elapsed


def line(job: dict, progress: dict, *, tick: int = 0, width: int | None = None, with_bar: bool = True) -> str:
    """One progress line: ``render.library [####......] 12 / 40  Rendering R1  0:42, about 2 min left``."""
    action = str(job.get("action") or "job")
    label = str(progress.get("label") or job.get("status") or "")
    if job.get("status") == "queued":
        text = f"{action} {label}"
    else:
        parts = [action, bar(fraction(progress), tick=tick) if with_bar else "",
                 format_count(progress.get("done"), progress.get("total")), label, timing(progress)]
        text = "  ".join(part for part in parts if part)
    if width is not None and len(text) > width:
        text = text[: max(0, width - 3)] + "..."
    return text


class JobProgressDisplay:
    """``ManagedBridge.on_poll`` handler: shows the job's ``progress`` (see the module docstring)."""

    def __init__(self, *, stream: TextIO | None = None, tty: bool | None = None,
                 fallback: Callable[[dict, float], Any] | None = None, plain_interval_s: float = 10.0,
                 clock: Callable[[], float] = time.monotonic):
        self.stream = stream or sys.stderr
        self.tty = self.stream.isatty() if tty is None else tty
        self.fallback = fallback
        self.plain_interval_s = plain_interval_s
        self._clock = clock
        self._shown = 0          # characters of the line on screen (TTY)
        self._tick = 0
        self._last_plain_key: tuple | None = None
        self._last_plain_at = -math.inf

    def __call__(self, job: dict, elapsed: float) -> None:
        try:
            progress = job.get("progress")
            if not isinstance(progress, dict):
                if self.fallback is not None and self.tty:
                    self.fallback(job, elapsed)
                return
            if self.tty:
                self._draw(line(job, progress, tick=self._tick, width=self._width()))
                self._tick += 1
            else:
                self._plain(job, progress)
        except Exception:  # noqa: BLE001 - the display must never fail a job wait
            pass

    def finish(self, job: dict | None = None) -> None:
        """Clear the TTY line when the job ends (before the result is printed)."""
        try:
            if self.tty and self._shown:
                self.stream.write("\r" + " " * self._shown + "\r")
                self.stream.flush()
                self._shown = 0
        except Exception:  # noqa: BLE001
            pass

    def _width(self) -> int:
        return max(20, shutil.get_terminal_size((100, 24)).columns - 1)

    def _draw(self, text: str) -> None:
        pad = max(0, self._shown - len(text))
        self.stream.write("\r" + text + " " * pad)
        self.stream.flush()
        self._shown = len(text)

    def _plain(self, job: dict, progress: dict) -> None:
        key = (job.get("status"), progress.get("label"), progress.get("total"))
        now = self._clock()
        if key == self._last_plain_key and now - self._last_plain_at < self.plain_interval_s:
            return
        self._last_plain_key, self._last_plain_at = key, now
        print("etch: progress " + line(job, progress, with_bar=False), file=self.stream)


class FamilyEta:
    """ETA over a fixed list of steps (the self test's families): the average step time so far times the steps left."""

    def __init__(self, total: int, clock: Callable[[], float] = time.monotonic):
        self.total = total
        self._clock = clock
        self._started = clock()
        self.done = 0

    def step_done(self) -> None:
        self.done += 1

    def text(self) -> str:
        if self.done <= 0 or self.total <= 0:
            return f"[{self.done}/{self.total}]"
        average = (self._clock() - self._started) / self.done
        eta = format_eta(average * (self.total - self.done)) if self.done < self.total else ""
        return f"[{self.done}/{self.total}{', ' + eta if eta else ''}]"
