"""The `system` family's hand proof (script apply) and the docs route table, both checked against the code."""
from __future__ import annotations

import importlib.util
import inspect
from pathlib import Path

import pytest

from etch_for_altium import etch_upgrade_families as fam

ROOT = Path(__file__).resolve().parents[1]
DOC = ROOT / "docs" / "ALTIUM-UPDATES.md"
SCRIPT_ACTIONS = ("system.script.plan", "system.script.apply")


def _script():
    spec = importlib.util.spec_from_file_location("make_altium_compat_list", ROOT / "scripts/make_altium_compat_list.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _entry() -> dict:
    return {"altium_version": "26.12.0", "altium_modules_sha256": {}, "families": ["pcb"], "selftest_receipt_sha256": None}


def test_system_family_has_a_hand_proof_entry_for_script_apply():
    proof = fam.MAINTAINER_PROVEN["system"]
    assert "system.script.apply" in proof["routes"]
    assert "proof_job" in proof, "the live sealed-approval proof needs a job id field"
    assert proof["proof_job"] is None or (isinstance(proof["proof_job"], str) and proof["proof_job"].strip())
    assert any("approval" in limit for limit in proof["limits"])


def test_the_self_test_never_runs_a_script():
    for route in fam.ROUTES:
        assert not set(route.actions) & set(SCRIPT_ACTIONS), route.route
    for case in fam.CASES:
        assert "system.script" not in inspect.getsource(case.run), case.family
    for route in fam.ROUTES:
        if route.run is not None:
            assert "system.script" not in inspect.getsource(route.run), route.route


def test_proven_system_is_refused_until_the_proof_job_is_recorded(monkeypatch):
    script = _script()
    monkeypatch.setitem(script.MAINTAINER_PROVEN, "system", {**fam.MAINTAINER_PROVEN["system"], "proof_job": None})
    with pytest.raises(script.ListError, match="proof_job"):
        script.with_proven(_entry(), ["system"])
    monkeypatch.setitem(script.MAINTAINER_PROVEN, "system", {**fam.MAINTAINER_PROVEN["system"], "proof_job": "  "})
    with pytest.raises(script.ListError, match="proof_job"):
        script.with_proven(_entry(), ["system"])
    monkeypatch.setitem(script.MAINTAINER_PROVEN, "system", {**fam.MAINTAINER_PROVEN["system"], "proof_job": "job-0001"})
    entry = script.with_proven(_entry(), ["system"])
    assert "system" in entry["families"]
    assert entry["hand_proven"]["system"]["proof_job"] == "job-0001"
    assert "system.script.apply" in entry["hand_proven"]["system"]["routes"]


SYSTEM_PROOF_JOB = "1f42b6fa4c164534a4007914663bb7a8"  # live sealed-approval no-op script apply on the 1.8.9 build


def test_proven_system_uses_the_recorded_live_proof_job():
    assert fam.MAINTAINER_PROVEN["system"]["proof_job"] == SYSTEM_PROOF_JOB
    entry = _script().with_proven(_entry(), ["system"])
    assert entry["families"] == ["pcb", "system"]
    assert entry["hand_proven"]["system"]["proof_job"] == SYSTEM_PROOF_JOB


def test_families_without_a_proof_job_field_keep_their_entry_shape():
    entry = _script().with_proven(_entry(), ["draftsman"])
    assert "proof_job" not in entry["hand_proven"]["draftsman"]


def _doc_route_rows() -> dict[str, tuple[str, str]]:
    lines = DOC.read_text(encoding="utf-8").splitlines()
    start = next(i for i, line in enumerate(lines) if line.strip() == "| Route | Family | Self test |")
    rows: dict[str, tuple[str, str]] = {}
    for line in lines[start + 2:]:
        if not line.strip().startswith("|"):
            break
        cells = [cell.strip() for cell in line.strip().strip("|").split("|")]
        route = cells[0].strip("`")
        assert route not in rows, f"route {route} listed twice"
        rows[route] = (cells[1], " | ".join(cells[2:]))
    return rows


def test_docs_route_table_matches_the_code():
    rows = _doc_route_rows()
    assert set(rows) == {route.route for route in fam.ROUTES}
    for route in fam.ROUTES:
        family, text = rows[route.route]
        assert family == route.family, route.route
        if route.run is None:
            assert text.startswith("none yet"), f"{route.route}: no runner in code, the doc must say none yet"
        else:
            assert "none yet" not in text, f"{route.route}: the code has a runner, the doc says none yet"
        assert text.startswith("expected-blocked") == bool(route.blocked), route.route
