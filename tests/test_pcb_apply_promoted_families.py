"""The PcbDoc apply promoted-family guard admits every family the apply step handles (C04 live finding).

The guard refused free text/fill/region updates with UNPROMOTED_DESIGN_OPERATION although plan and the apply step
support them: a family wired into apply (an ``*Affected = operationAddresses.Any(...)`` predicate) must also pass the guard.
"""
from __future__ import annotations

import re
from pathlib import Path

SOURCE = (Path(__file__).resolve().parents[1]
          / "native/managed-plugin/src/Etch.Plugin/DesignPcbStateActions.cs").read_text(encoding="utf-8")


def _guard() -> str:
    start = SOURCE.index("var unsupported = operations.Where(")
    return SOURCE[start:SOURCE.index('"UNPROMOTED_DESIGN_OPERATION"', start)]


def test_every_family_the_apply_step_handles_passes_the_promoted_guard():
    guard = _guard()
    prefixes = re.findall(r'Affected = operationAddresses\.Any\(address => address\.StartsWith\("([^"]+)"', SOURCE)
    predicates = re.findall(r"Affected = operationAddresses\.Any\(([A-Za-z_.]+)\)", SOURCE)
    assert "pcb/keepout/" in prefixes and "PcbFreePrimitiveState.IsAddress" in predicates
    missing = [p for p in prefixes if f'"{p}"' not in guard] + [p for p in predicates if f"{p}(address)" not in guard]
    assert not missing, f"apply handles these families but the promoted guard refuses them: {missing}"
