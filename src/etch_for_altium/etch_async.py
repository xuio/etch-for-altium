"""Long calls return a job handle: a call that has not finished after ``wait_seconds`` answers
``{job_id, status: "running", eta_s?, progress?}`` and keeps running; ``etch_job`` / ``etch job <id> --wait``
fetch the final reply later.

The MCP server runs each tool call on a worker thread (:class:`PendingCalls`); the final reply that ``etch_job``
returns is the tool's own reply (same shape, same inline cap) as if the call had answered synchronously. The CLI
has no process that outlives the command, so there the handle names the host job and ``etch job <id> --wait``
returns that job."""
from __future__ import annotations

import contextlib
import contextvars
import threading
import time
import uuid
from collections import OrderedDict
from typing import Any, Callable, Iterator

#: Default seconds a call waits before it answers with a handle (MCP); 0 = handle at once.
DEFAULT_WAIT_S = 25.0
#: Longest wait one call or one etch_job may ask for.
MAX_WAIT_S = 600.0
#: Finished calls kept for re-reads (oldest dropped first); unfinished calls are never dropped.
KEEP_DONE = 32

_SUBMITTED: contextvars.ContextVar[list[str] | None] = contextvars.ContextVar("etch_async_submitted", default=None)
#: Host job warnings seen by the current call (per call, so concurrent calls never mix or clear each other's).
_WARNINGS: contextvars.ContextVar[list[str] | None] = contextvars.ContextVar("etch_async_warnings", default=None)


def wait_seconds(value: Any, default: float = DEFAULT_WAIT_S) -> float:
    """``wait_seconds`` as a number in [0, MAX_WAIT_S] (larger values are capped); None/"" = ``default``."""
    if value is None or value == "":
        return default
    message = f"wait_seconds must be a number of seconds from 0 to {MAX_WAIT_S:.0f} (0 = return a job handle at once)"
    if isinstance(value, bool) or not isinstance(value, (int, float, str)):
        raise ValueError(message)
    try:
        seconds = float(value)
    except ValueError:
        raise ValueError(message) from None
    if seconds != seconds or seconds < 0:
        raise ValueError(message)
    return min(seconds, MAX_WAIT_S)


def note_submitted(job: Any) -> None:
    """Record a host job id submitted by the current call (ManagedBridge.submit calls this)."""
    ids = _SUBMITTED.get()
    if ids is not None and isinstance(job, dict) and job.get("id"):
        ids.append(str(job["id"]))


def note_warning(warning: str) -> None:
    """Record a host job warning for the current call (ManagedBridge.wait_job calls this; each text once)."""
    seen = _WARNINGS.get()
    if seen is not None and warning not in seen:
        seen.append(warning)


@contextlib.contextmanager
def collect_warnings() -> Iterator[list[str]]:
    """Collect the host job warnings of the calls made inside the block (this thread/context only)."""
    seen: list[str] = []
    token = _WARNINGS.set(seen)
    try:
        yield seen
    finally:
        _WARNINGS.reset(token)


def running_handle(job_id: str, job: dict | None = None, *, elapsed_s: float | None = None,
                   next_hint: str | None = None) -> dict[str, Any]:
    """The handle of an unfinished call: job_id, status running, eta_s and a compact progress when the host
    reports them, the host's queued state, the seconds waited so far and the next call to make."""
    job = job if isinstance(job, dict) else {}
    progress = job.get("progress") if isinstance(job.get("progress"), dict) else {}
    value: dict[str, Any] = {"job_id": job_id, "status": "running"}
    if job.get("status") == "queued":
        value["job_status"] = "queued"
    eta = progress.get("eta_s")
    if isinstance(eta, (int, float)) and not isinstance(eta, bool):
        value["eta_s"] = round(eta)
    compact = {key: progress[key] for key in ("label", "done", "total", "stalled", "queue_ahead")
               if progress.get(key) not in (None, "", False)}
    if compact:
        value["progress"] = compact
    if elapsed_s is not None:
        value["elapsed_s"] = round(elapsed_s, 1)
    if next_hint:
        value["next"] = next_hint
    return value


class PendingCall:
    def __init__(self, name: str):
        self.id = uuid.uuid4().hex           # 32 hex: the same pattern as a host job id
        self.name = name
        self.host_ids: list[str] = []
        self.started = time.monotonic()
        self.done = threading.Event()
        self.value: Any = None
        self.error: BaseException | None = None

    @property
    def handle_id(self) -> str:
        """The host job id once one is known (so `etch job <id>` works too), else the call's own id."""
        return self.host_ids[0] if self.host_ids else self.id

    def elapsed(self) -> float:
        return time.monotonic() - self.started

    def result(self) -> Any:
        if self.error is not None:
            raise self.error
        return self.value


class PendingCalls:
    """Tool calls that outlived their wait, by call id and by every host job id they submitted."""

    def __init__(self, keep_done: int = KEEP_DONE):
        self._calls: OrderedDict[str, PendingCall] = OrderedDict()
        self._lock = threading.Lock()
        self._keep_done = keep_done

    def run(self, fn: Callable[[], Any], wait_s: float, *, name: str = "") -> tuple[PendingCall, bool]:
        """Start ``fn`` on a worker thread and wait up to ``wait_s``: (call, finished). An unfinished call is
        registered; a finished one is not (its reply goes out now)."""
        call = PendingCall(name)
        context = contextvars.copy_context()      # the caller's context vars (read-only run flag) follow the call

        def body() -> None:
            _SUBMITTED.set(call.host_ids)
            try:
                call.value = fn()
            except BaseException as exc:      # noqa: BLE001  (handed to whoever reads the reply)
                call.error = exc
            finally:
                call.done.set()

        threading.Thread(target=context.run, args=(body,), name=f"etch-call-{name}", daemon=True).start()
        if call.done.wait(max(0.0, wait_s)):
            return call, True
        with self._lock:
            self._calls[call.id] = call
            self._trim()
        return call, False

    def get(self, job_id: str) -> PendingCall | None:
        with self._lock:
            call = self._calls.get(job_id)
            if call is not None:
                return call
            return next((item for item in self._calls.values() if job_id in item.host_ids), None)

    def _trim(self) -> None:
        finished = [key for key, call in self._calls.items() if call.done.is_set()]
        for key in finished[:max(0, len(finished) - self._keep_done)]:
            del self._calls[key]
