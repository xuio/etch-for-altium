"""Run the offline native smokes (render framing, pixel comparison policy, document sync contract) from pytest."""

import os
from pathlib import Path
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock

TESTS = Path(__file__).resolve().parents[1] / "native/managed-plugin/tests"


@pytest.mark.skipif(shutil.which("dotnet") is None, reason="dotnet SDK missing")
@pytest.mark.parametrize("project", ["RenderedObjectBoundsSmoke", "NativeRenderPixelComparisonSmoke",
                                     "ManagedDocumentSyncContractSmoke"])
def test_native_smoke_passes(project):
    with tool_lock(TESTS / project):
        run = subprocess.run(["dotnet", "run", "--project", project], cwd=TESTS, capture_output=True, text=True,
                             timeout=600, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"})
    assert run.returncode == 0, (run.stdout + run.stderr)[-4000:]
