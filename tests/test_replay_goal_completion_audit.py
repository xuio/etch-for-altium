from __future__ import annotations

import importlib.util
from pathlib import Path

import pytest


SCRIPT = Path(__file__).parents[1] / "scripts" / "replay_goal_completion_audit.py"
SPEC = importlib.util.spec_from_file_location("replay_goal_completion_audit", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def bundle(kind: str, value: int) -> dict:
    return {"library_kind": kind, "resources": [{
        "address": f"{kind.lower()}.fixture.one", "spec": {"value": value},
    }]}


def test_exact_specs_accepts_runtime_only_bundle_metadata() -> None:
    desired = bundle("PcbLib", 1)
    state = {**desired, "serial": 9, "resources": [
        {**desired["resources"][0], "unique_id": "runtime-only"}]}
    MODULE.assert_exact_specs(state, desired, "PcbLib")


def test_exact_specs_rejects_stale_native_state() -> None:
    with pytest.raises(ValueError, match="native state differs from desired"):
        MODULE.assert_exact_specs(bundle("SchLib", 1), bundle("SchLib", 2), "SchLib")


def test_exact_specs_rejects_wrong_library_kind() -> None:
    with pytest.raises(ValueError, match="wrong library kind"):
        MODULE.assert_exact_specs(bundle("SchLib", 1), bundle("SchLib", 1), "PcbLib")
