"""One `dotnet run`/`dotnet build` of a tool project at a time across pytest-xdist workers (BATCH-FIX12 F12):
module-scoped fixtures run once per worker, so parallel workers built the same project at once and collided on its
obj/bin files (IOException on PluginCoreTests.runtimeconfig.json). The lock is an advisory file lock in the project's
obj folder; the second worker waits, then finds the build up to date. Hosts without fcntl run unlocked."""
from contextlib import contextmanager
from pathlib import Path
from typing import Iterator

try:
    import fcntl
except ImportError:  # Windows: no xdist build race observed there; run unlocked
    fcntl = None


@contextmanager
def project_lock(project: Path) -> Iterator[None]:
    if fcntl is None:
        yield
        return
    lock = Path(project).parent / "obj" / f".pytest-{Path(project).stem}.lock"
    lock.parent.mkdir(parents=True, exist_ok=True)
    with open(lock, "a+", encoding="utf-8") as handle:
        fcntl.flock(handle, fcntl.LOCK_EX)
        try:
            yield
        finally:
            fcntl.flock(handle, fcntl.LOCK_UN)
