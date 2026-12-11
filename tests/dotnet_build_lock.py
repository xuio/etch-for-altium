"""Tool-project locks for tests that `dotnet build`/`dotnet run` a project (BATCH-FIX16 census).

`project_lock` (dotnet_lock.py) serialises one project's obj/ folder. Etch.ProviderData is a shared ProjectReference
of several tool projects (ProviderDataCli, PluginCoreTests, ReadCoreTests, the native smokes, Plugin, Worker), so two
workers building two different projects still built Etch.ProviderData's obj/ at once. `tool_lock` therefore takes the
shared Etch.ProviderData lock first (one fixed order: no deadlock), then the project's own lock."""
from __future__ import annotations

from contextlib import ExitStack, contextmanager
from pathlib import Path
from typing import Iterator

from dotnet_lock import project_lock

ROOT = Path(__file__).resolve().parents[1]
PROVIDER_DATA = ROOT / "native/managed-plugin/src/Etch.ProviderData/Etch.ProviderData.csproj"


def _project_file(project: Path) -> Path:
    project = Path(project)
    if project.is_dir():
        found = sorted(project.glob("*.csproj"))
        return found[0] if found else project / f"{project.name}.csproj"
    return project


def lock_order(project: Path) -> list[Path]:
    """The locks to take, in order: Etch.ProviderData first when the project references it, then the project."""
    path = _project_file(project)
    if path == PROVIDER_DATA:
        return [PROVIDER_DATA]
    try:
        text = path.read_text(encoding="utf-8")
    except OSError:
        text = ""
    references = "Etch.ProviderData.csproj" in text
    return [PROVIDER_DATA, path] if references else [path]


@contextmanager
def tool_lock(project: Path) -> Iterator[None]:
    with ExitStack() as stack:
        for path in lock_order(project):
            stack.enter_context(project_lock(path))
        yield
