"""BATCH-FIX4G: the host's declared-path walks (document lease, DeclaredPathKeys.GuardedPaths; job lifecycle start
snapshot, DeclaredPathKeys.LifecycleDocumentPaths) leave a handle-shaped ``project`` (wire ``project_path``) of
``workspace.close_project`` to the action, which names it PROJECT_HANDLE_AS_PATH. Live BATCH-FIX4F (jobs 39a3600d,
e9114533): the walk ran ServerConfig.RequireAllowedPath first and refused ``outside:1-<16 hex>`` with 403
PATH_ALTERNATE_DATA_STREAM_NOT_ALLOWED (its colon), so the action's check never ran. Any other value is still checked."""
from __future__ import annotations

import json
import os
import subprocess
from pathlib import Path

import pytest

from providerdata_cli import ensure_cli

WORK = "C:\\Etch\\instances\\par8\\work\\"
HANDLE = "outside:1-0123456789abcdef"


def _guard(tmp_path: Path, params: dict, action: str, walk: str) -> dict:
    source = tmp_path / "params.json"
    source.write_text(json.dumps(params))
    done = subprocess.run(["dotnet", str(ensure_cli()), "declared-path-guard", "--params", str(source),
                           "--root", WORK, "--action", action, "--walk", walk],
                          check=True, capture_output=True, text=True, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"})
    return json.loads(done.stdout)


@pytest.mark.parametrize("walk", ["lease", "lifecycle"])
def test_handle_given_as_project_is_left_to_close_project(tmp_path, walk):
    assert _guard(tmp_path, {"project_path": HANDLE}, "workspace.close_project", walk) == {"paths": []}


@pytest.mark.parametrize("value", [
    "D:\\Elsewhere\\A.PrjPcb",                      # outside the roots
    WORK.replace("C:", "D:") + "A.PrjPcb:stream",   # a real ADS path (the host's RequireAllowedPath -> 403)
    "outside:1-0123456789ABCDEF",                   # not handle-shaped (upper-case hash)
    "outside:1-0123456789abcdef.PrjPcb",            # not handle-shaped (suffix)
])
def test_close_project_still_checks_every_other_project_value(tmp_path, value):
    # The lease walk is the one that refused live; the lifecycle walk only takes values with a document extension.
    assert _guard(tmp_path, {"project_path": value}, "workspace.close_project", "lease") == {"error": "PATH_NOT_ALLOWED", "path": value}


@pytest.mark.parametrize("walk", ["lease", "lifecycle"])
def test_close_project_path_inside_the_root_is_still_walked(tmp_path, walk):
    path = WORK + "a\\A.PrjPcb"
    assert _guard(tmp_path, {"project_path": path}, "workspace.close_project", walk) == {"paths": [path]}


def test_handle_shape_is_only_left_to_close_project(tmp_path):
    assert _guard(tmp_path, {"project_path": HANDLE}, "workspace.open_project", "lease") == {"error": "PATH_NOT_ALLOWED", "path": HANDLE}
