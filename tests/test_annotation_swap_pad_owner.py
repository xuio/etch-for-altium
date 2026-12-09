"""design.annotation_swap.inspect pad ownership rows: the single board walk must give the exact rows of the former
per-component scan (one board walk per component), on a synthetic board of about 1000 parts, within a time bound."""
import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
pytestmark = pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")


def selftest(components, pads_per_component, seed):
    result = subprocess.run(
        ["dotnet", str(CLI), "annotation-swap-pad-owner-selftest", "--components", str(components),
         "--pads-per-component", str(pads_per_component), "--seed", str(seed)],
        capture_output=True, text=True)
    assert result.returncode in (0, 3), result.stderr
    return json.loads(result.stdout)


@pytest.mark.parametrize("components,pads,seed", [(1046, 8, 7), (1082, 6, 11), (97, 3, 1), (1, 1, 0), (0, 4, 2)])
def test_single_walk_rows_identical_to_per_component_scan(components, pads, seed):
    body = selftest(components, pads, seed)
    assert body["eligible"] is True
    assert body["identical"] is True
    # every component row + every pad row (duplicate pad names inside a component become unowned rows, not lost)
    assert body["row_count"] == body["components"] + body["pads"]


def test_single_walk_time_bound_on_1000_part_board():
    body = selftest(1046, 8, 7)
    assert body["pads"] > 8000
    assert body["single_walk_ms"] < 2000
