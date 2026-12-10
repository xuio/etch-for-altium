"""deploy-managed-worker.ps1 -SkipBuild deploys the build for the target Altium's .NET runtime (net8.0 for 26.10,
net10.0 for 26.12), never simply the newest build folder, and refuses when that build is missing, when an explicit
build targets a newer runtime, or when the installed Altium versions disagree and no -AltiumSystem names the target.
Runs the script's own etch-runtime-pick block under PowerShell; skipped on hosts without PowerShell."""
import json
from pathlib import Path
import shutil
import subprocess

import pytest

ROOT = Path(__file__).resolve().parents[1]
HARNESS = ROOT / "tests/fixtures/powershell/runtime-pick-harness.ps1"
SCRIPT = ROOT / "windows/deploy-managed-worker.ps1"

EXPECTED = {
    "skipbuild_target_2610_takes_net8": "net8.0-windows",
    "skipbuild_target_2612_takes_net10": "net10.0-windows",
    "skipbuild_single_install_2610_takes_net8": "net8.0-windows",
    "skipbuild_mixed_installs_refused": "refused",
    "skipbuild_no_altium_refused": "refused",
    "skipbuild_explicit_net10_for_2610_refused": "refused",
    "skipbuild_explicit_net8_for_2612_allowed": "net8.0-windows",
    "skipbuild_missing_target_build_refused": "refused",
    "fresh_build_takes_newest": "net10.0-windows",
}


@pytest.fixture(scope="module")
def picks(tmp_path_factory):
    shell = shutil.which("pwsh") or shutil.which("powershell")
    if not shell:
        pytest.skip("PowerShell is not installed on this host")
    root = tmp_path_factory.mktemp("runtime-pick")
    result = subprocess.run([shell, "-NoProfile", "-NonInteractive", "-File", str(HARNESS), "-Script", str(SCRIPT),
                             "-Root", str(root)], capture_output=True, text=True, timeout=120)
    assert result.returncode == 0, result.stdout + result.stderr
    lines = [json.loads(line) for line in result.stdout.splitlines() if line.startswith("{")]
    return {line["case"]: line for line in lines}


@pytest.mark.parametrize("case", sorted(EXPECTED))
def test_skip_build_picks_the_target_runtime(picks, case):
    assert picks[case]["result"] == EXPECTED[case], picks[case]["message"]


def test_refusals_name_the_way_out(picks):
    assert "-AltiumSystem" in picks["skipbuild_mixed_installs_refused"]["message"]
    assert "build-plugin.ps1" in picks["skipbuild_missing_target_build_refused"]["message"]


def test_script_routes_every_pick_through_the_block():
    text = SCRIPT.read_text(encoding="utf-8")
    block = text.split("# >>> etch-runtime-pick", 1)[1].split("# <<< etch-runtime-pick", 1)[0]
    rest = text.replace(block, "")
    assert "$BuildOutput=Select-EtchBuildOutput" in rest and "'net*-windows'" not in rest
    assert "[string]$AltiumSystem=''" in text
