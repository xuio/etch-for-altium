"""QFAULT4: prevention of the stale-board fault at its trigger (QFAULTDIAG2: closing a PcbDoc while another PcbDoc is
loaded leaves that other board stale). A PcbDoc the job opened stays loaded while any other PcbDoc is loaded and is
closed by the first later job that ends with no other PcbDoc loaded; a modified document is never closed or reopened.
The QFAULT3 retry stays as the safety net."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
X, Y, Z = r"C:\w\X.PcbDoc", r"C:\w\Y.PcbDoc", r"C:\w\Z.PcbDoc"


def _plan(tmp_path: Path, closing: list[str], loaded: list[tuple[str, bool]], deferred: list[str] | None = None) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    values = {"closing": closing, "deferred": deferred or [], "loaded": [{"path": p, "modified": m} for p, m in loaded]}
    path.write_text(json.dumps(values), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "lifecycle-pcb-close-plan", "--input", str(path)], text=True))


def test_other_unmodified_pcbdoc_loaded_defers_the_close(tmp_path: Path) -> None:
    plan = _plan(tmp_path, [Y], [(X, False), (Y, False)])
    assert plan["close"] == [] and plan["defer"] == [Y] and plan["staying"] == [X]


def test_other_modified_pcbdoc_loaded_defers_and_never_touches_it(tmp_path: Path) -> None:
    plan = _plan(tmp_path, [Y], [(X, True), (Y, False)])
    assert plan["defer"] == [Y] and plan["staying"] == [X]
    assert X not in plan["close"] and plan["drop_modified"] == []


def test_no_other_pcbdoc_closes_now(tmp_path: Path) -> None:
    plan = _plan(tmp_path, [Y], [(Y, False), (r"C:\w\a.SchDoc", False), (r"C:\w\a.PrjPcb", False)])
    assert plan["close"] == [Y] and plan["defer"] == [] and plan["staying"] == []
    # two job-opened PcbDocs and nothing else: both close (the other one is closing too)
    plan = _plan(tmp_path, [Y, Z], [(Y, False), (Z, False)])
    assert sorted(plan["close"]) == [Y, Z] and plan["defer"] == []


def test_deferred_close_runs_once_no_other_pcbdoc_is_loaded(tmp_path: Path) -> None:
    plan = _plan(tmp_path, [], [(X, False), (Y.lower(), False)], deferred=[Y])
    assert plan["close"] == [] and plan["keep_deferred"] == [Y] and plan["staying"] == [X]
    plan = _plan(tmp_path, [], [(Y, False)], deferred=[Y])
    assert plan["close"] == [Y] and plan["keep_deferred"] == []
    plan = _plan(tmp_path, [Z], [(Y, False), (Z, False)], deferred=[Y])
    assert sorted(plan["close"]) == [Y, Z]


def test_deferred_pcbdoc_modified_since_is_dropped_reported_and_blocks_others(tmp_path: Path) -> None:
    plan = _plan(tmp_path, [Z], [(Y, True), (Z, False)], deferred=[Y])
    assert plan["drop_modified"] == [Y] and Y not in plan["close"] and plan["defer"] == [Z] and plan["staying"] == [Y]
    plan = _plan(tmp_path, [], [], deferred=[Y])
    assert plan["drop_gone"] == [Y] and plan["close"] == []


def test_lifecycle_routes_every_job_opened_pcbdoc_close_through_the_plan() -> None:
    lifecycle = (SRC / "Etch.Plugin/DocumentLifecycle.cs").read_text(encoding="utf-8")
    loop = lifecycle[lifecycle.index("var pendingPcbCloses = new List<"):lifecycle.index("WarmDocuments.Keep(_client, warm);")]
    assert loop.index("DocumentLifecycleCore.IsPcbDoc(state.Path)") < loop.index("if (!Close(state.Path))")
    assert loop.index("if (state.Modified)") < loop.index("DocumentLifecycleCore.IsPcbDoc(state.Path)")  # modified: never closed
    after = lifecycle[lifecycle.index("WarmDocuments.Keep(_client, warm);"):lifecycle.index("var final = NativeDocuments(_client);")]
    assert "DocumentLifecycleCore.PlanPcbCloses(" in after and "DocumentLifecycleCore.PcbCloseDeferredOwnership" in after
    assert "_job.Warnings" in after and "DocumentLifecycleCore.PcbCloseDeferredCode" in after
    census = lifecycle[lifecycle.index("var remainingOwned ="):lifecycle.index("foreach (var value in remainingOwned)")]
    assert "!_deferredPcbCloses.Contains(value.Path)" in census
    advisory = lifecycle[lifecycle.index("var failed = "):]
    assert "DocumentLifecycleCore.PcbCloseDeferredCode" in advisory[:advisory.index(";")]  # advisory, never fails the job
    core = (SRC / "Etch.ProviderData/DocumentLifecycleCore.cs").read_text(encoding="utf-8")
    assert '"job-deferred-pcb-close"' in core and "or PcbCloseDeferredOwnership))" in core
    schema = (ROOT / "schemas/document-lifecycle-report.schema.json").read_text(encoding="utf-8")
    assert '"job-deferred-pcb-close"' in schema


def test_qfault3_retry_stays_as_the_safety_net() -> None:
    query = (SRC / "Etch.Plugin/QueryActions.cs").read_text(encoding="utf-8")
    assert "catch (PcbBoardLookup.StaleBoardFault fault)" in query and "PcbBoardLookup.ProjectReopen(client, fault)" in query
