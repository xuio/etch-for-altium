"""OPEN-CLOSE-RECON and SCH-REFRESH-TITLE: the job lifecycle's close rules.

- workspace.close_project names the member documents it closed (resource_actuals.document_paths), so the lifecycle
  sees an intentional release instead of OPERATOR_DOCUMENT_UNEXPECTEDLY_CLOSED, and refuses before closing anything
  when a member is modified.
- A job document that Altium marked modified by the open call itself is closed WITHOUT saving only when
  DocumentLifecycleCore.OpenedModifiedRefusal allows it; every other modified job document still fails the job with
  MODIFIED_JOB_DOCUMENT_NOT_CLOSED.
"""
from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

from monorepo_files import require

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
A, B = "sha256:" + "a" * 64, "sha256:" + "b" * 64
F, G = "48:sha256:" + "f" * 64, "49:sha256:" + "e" * 64


def body(source: str, signature: str) -> str:
    start = source.index(signature)
    depth = 0
    for index in range(source.index("{", start), len(source)):
        depth += {"{": 1, "}": -1}.get(source[index], 0)
        if depth == 0:
            return source[start:index + 1]
    raise AssertionError(signature)


def verdict(tmp_path: Path, **values) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "lifecycle-opened-modified", "--input", str(path)], text=True))


@pytest.mark.parametrize(("values", "refusal"), [
    ({"open_at_job_start": False, "action_mutating": False, "hash_at_open": A, "hash_now": A, "fingerprint_at_open": F, "fingerprint_now": F}, None),
    ({"open_at_job_start": False, "action_mutating": False, "hash_at_open": A, "hash_now": A.upper().replace("SHA256", "sha256"), "fingerprint_at_open": F, "fingerprint_now": F}, None),
    ({"open_at_job_start": True, "action_mutating": False, "hash_at_open": A, "hash_now": A}, "open-at-job-start"),
    ({"open_at_job_start": False, "action_mutating": True, "hash_at_open": A, "hash_now": A}, "mutating-action"),
    ({"open_at_job_start": False, "action_mutating": None, "hash_at_open": A, "hash_now": A}, "action-not-in-catalogue"),
    ({"open_at_job_start": False, "action_mutating": False, "hash_at_open": None, "hash_now": A}, "not-recorded-at-open"),
    ({"open_at_job_start": False, "action_mutating": False, "hash_at_open": A, "hash_now": B}, "file-hash-changed"),
    ({"open_at_job_start": False, "action_mutating": False, "hash_at_open": A, "hash_now": None}, "file-hash-changed"),
    # Review M1: an in-memory change during the job (operator input through the message pump) refuses the discard.
    ({"open_at_job_start": False, "action_mutating": False, "hash_at_open": A, "hash_now": A, "fingerprint_at_open": F, "fingerprint_now": G}, "in-memory-changed"),
    ({"open_at_job_start": False, "action_mutating": False, "hash_at_open": A, "hash_now": A, "fingerprint_at_open": None, "fingerprint_now": F}, "in-memory-unverifiable"),
    ({"open_at_job_start": False, "action_mutating": False, "hash_at_open": A, "hash_now": A, "fingerprint_at_open": F, "fingerprint_now": None}, "in-memory-unverifiable"),
])
def test_opened_modified_rule_is_fail_closed(tmp_path: Path, values: dict, refusal: str | None) -> None:
    result = verdict(tmp_path, **values)
    assert result["refusal"] == refusal
    assert result["close_without_saving"] is (refusal is None)
    assert result["ownership"] == ("job-owned-closed-opened-modified-unsaved" if refusal is None else None)


def job_end(tmp_path: Path, **values) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "job-end.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "lifecycle-job-end", "--input", str(path)], text=True))


def test_recorded_open_routes_by_the_flag_at_job_end(tmp_path: Path) -> None:
    # A document the job opened unmodified (modified_at_open=false) whose flag Altium raised after the
    # action returned goes to the opened-modified rule: same hash and fingerprint -> discard; changed fingerprint -> refusal.
    same = {"owned": True, "recorded_open": True, "file_backed": True, "action_mutating": False, "hash_at_open": A, "hash_now": A, "fingerprint_at_open": F}
    late = job_end(tmp_path, modified_now=True, fingerprint_now=F, **same)
    assert late == {"handoff_candidate": False, "opened_modified_rule": True, "close_without_saving": True, "refusal": None}
    changed = job_end(tmp_path, modified_now=True, fingerprint_now=G, **same)
    assert (changed["close_without_saving"], changed["refusal"]) == (False, "in-memory-changed")
    # Still unmodified at job end: kept like any owned document (queued-job handoff), never the discard rule.
    clean = job_end(tmp_path, modified_now=False, fingerprint_now=F, **same)
    assert (clean["handoff_candidate"], clean["opened_modified_rule"]) == (True, False)
    # Not a recorded open but modified: neither the rule nor (as before) a refusal from it.
    assert job_end(tmp_path, owned=True, recorded_open=False, file_backed=True, modified_now=True)["opened_modified_rule"] is False


def test_lifecycle_discards_only_after_the_rule_and_never_saves() -> None:
    source = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    finish = source[source.index("foreach (var state in beforeClose.Values.Where(value => !_initial.ContainsKey(value.Key))"):]
    # The rule runs first; a refusal falls through to the unchanged MODIFIED_JOB_DOCUMENT_NOT_CLOSED branch.
    rule = finish.index("DocumentLifecycleCore.OpenedModifiedRefusal(false, ReloadableWorkerHost.FindCapability(_job.Action)?.Mutating")
    assert "recorded.Sha256BeforeOpen, DocumentLifecycleCore.TryFileSha256(state.Path), recorded.FingerprintAtOpen, OpenedModifiedDocuments.InMemoryFingerprint(state.Path))" in finish
    discard = finish.index("refusal is null && DiscardOpenedModified(state.Path)")
    guard = finish.index('Finding(owned ? "MODIFIED_JOB_DOCUMENT_NOT_CLOSED" : "UNEXPECTED_MODIFIED_DOCUMENT", state.Path)')
    assert rule < discard < guard
    helper = body(source, "private bool DiscardOpenedModified(string path)")
    assert "SetModified(false)" in helper and "CloseDocument" in helper
    # Review L2: a failed close restores the flag.
    assert helper.index("CloseDocument") < helper.index("still.SetModified(true)")
    assert "ExactSha256" not in source  # review L1: no throwing hash inside Finish
    assert not re.search(r"Save|DoFileSave|DoSafeFileSave", helper)
    assert '{ "opened_modified_unsaved_closed_count", openedModifiedDiscarded }' in source
    assert '{ "opened_modified_refusals", openedModifiedRefusals }' in source  # advisory only, not in the hashed payload
    # Only paths the worker recorded at its own open count; the initial (operator) documents never reach this branch.
    assert 'actual?[OpenedModifiedDocuments.ResultKey] is JsonArray opened' in source


def test_worker_records_opened_modified_at_the_open_site_only() -> None:
    guard = (PLUGIN / "ReadOnlyDocumentGuard.cs").read_text(encoding="utf-8")
    opener = body(guard, "internal static IServerDocument? Open(IClient client, string kind, string path)")
    # Already-open documents are returned untouched; the hash is taken before the open; nothing resets a flag.
    assert opener.index("GetDocumentByPath(client, path) is { } existing") < opener.index("TryFileSha256(path)") < opener.index("IClientHelper.OpenDocument(client, kind, path)") < opener.index("InMemoryFingerprint(path)")
    assert "SetModified" not in guard
    # Altium can set the flag only after the action returned (live: an etch-written sheet opened unmodified and was
    # modified at the job end), so every document the job's own open loaded is recorded, with the flag state at open.
    assert "if (document is not null && before is not null)\n" in opener
    assert "Record(path, before, InMemoryFingerprint(path), document.GetModified());" in opener
    assert '["modified_at_open"] = item.Value.ModifiedAtOpen' in guard
    # An unmodified recorded open keeps the queued-job handoff; only a modified one goes to the rule.
    lifecycle = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert "DocumentLifecycleCore.HandoffCandidate(owned, openedModified, state.Modified, IsFileBackedPath(state.Path))" in lifecycle
    assert "DocumentLifecycleCore.ToOpenedModifiedRule(openedModified, state.Modified)" in lifecycle
    actions = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    # Track wraps the whole plan-handle run; every (resolved) inner call is re-checked, then dispatched inside it.
    tracked = actions[actions.index("result = OpenedModifiedDocuments.Track(() => PlanHandles.Run(action, parameters, (inner, innerParameters) =>"):]
    tracked = tracked[:tracked.index("}));") + 4]
    assert tracked.index("OutputFolders.RefuseDesignOutputs(inner, innerParameters);") < tracked.index("return Dispatch(client, inner, innerParameters);")
    observe = body((PLUGIN / "SchematicStateActions.cs").read_text(encoding="utf-8"), "private static Observation ObserveSheet(IClient client, string path)")
    assert 'OpenedModifiedDocuments.Open(client, "SCH", path)' in observe
    capture = body((PLUGIN / "RenderActions.cs").read_text(encoding="utf-8"), "internal static IReadOnlyList<SchDocCapture> CaptureSchDocSheets(")
    assert 'OpenedModifiedDocuments.Open(client, "SCH", sheet.Path)' in capture


def test_close_project_reports_its_closed_members_and_refuses_modified_ones() -> None:
    source = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")
    action = body(source, "internal static object CloseProject(IClient? client, JsonElement parameters)")
    assert action.index('"UNSAVED_DOCUMENT_CHANGES"') < action.index("workspace.DM_CloseProject(path)")
    assert "document_paths = closed" in action
    assert "internal static object CloseProject(JsonElement parameters) => CloseProject(null, parameters);" in source
    assert '"workspace.close_project" => WorkspaceActions.CloseProject(client, parameters),' in (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    lifecycle = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert '"workspace.close_document" or "workspace.close_documents" or "workspace.close_project") && (_declared.Contains(initial.Path) || resourceActuals.DocumentPaths.Contains(initial.Path) || resourceActuals.ReleasedHashes.Contains(initial.ResourceHash))' in lifecycle


def test_public_build_has_no_test_diagnostics() -> None:
    public = (PLUGIN / "TestHostApprovalPublic.cs").read_text(encoding="utf-8")
    stub = body(public, "internal static class TestHostDiagnostics")
    assert "Capabilities => [];" in stub and "=> null;" in stub and "test." not in stub
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    assert "ReOverlay.Present ? All.Concat(TestHostDiagnostics.Capabilities).ToArray()" in catalog
    assert '"test.host.' not in catalog


def test_overlay_test_diagnostics_are_gated_like_the_approval_channel() -> None:
    overlay = require(ROOT.parent / "etch-re-overlay/plugin/TestHostApproval.cs").read_text(encoding="utf-8")
    assert overlay.startswith("#if ETCH_TEST_HOST_APPROVALS")
    diagnostics = body(overlay, "internal static class TestHostDiagnostics")
    # Same gate as the approval channel (the host flag is read in exactly one place, TestHostApproval.Gate).
    assert "private static void Gate(JsonElement parameters) => TestHostApproval.Gate(parameters);" in diagnostics
    for method in ("private static object ShowModal(JsonElement parameters)", "private static object OpenAndMarkModified(DXP.IClient client, JsonElement parameters)"):
        part = body(diagnostics, method)
        assert part.index("Gate(parameters") < (part.index("MessageBoxW(") if "MessageBoxW(" in part else part.index("OpenDocument("))
    # The only save is the export-on-save proof action: Altium's own document save, gated, after the job, canary SchDoc.
    deferred = body(diagnostics, "private static object ScheduleDeferredSave(DXP.IClient client, JsonElement parameters)")
    assert deferred.index("Gate(parameters") < deferred.index("DoSafeFileSave(") and '.EndsWith(".SchDoc"' in deferred
    assert "Save" not in diagnostics.replace(deferred, "").replace("DeferredSave", "").replace("deferred_save", "")


def run_cli(tmp_path: Path, command: str, payload: dict | None = None, *extra: str) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    args = ["dotnet", str(CLI), command, *extra]
    if payload is not None:
        path = tmp_path / "input.json"
        path.write_text(json.dumps(payload), encoding="utf-8")
        args += ["--input", str(path)]
    return json.loads(subprocess.check_output(args, text=True))


def test_unreadable_file_hash_is_null_and_refuses(tmp_path: Path) -> None:
    # Review L1: a missing or unreadable file never throws inside Finish; it refuses with file-hash-changed.
    missing = run_cli(tmp_path, "lifecycle-try-hash", None, "--path", str(tmp_path / "gone.SchDoc"))
    assert missing == {"sha256": None, "refusal": "file-hash-changed"}
    locked = tmp_path / "locked.SchDoc"
    locked.write_bytes(b"x")
    locked.chmod(0)
    try:
        result = run_cli(tmp_path, "lifecycle-try-hash", None, "--path", str(locked))
    finally:
        locked.chmod(0o600)
    import os
    if os.geteuid() != 0:
        assert result == {"sha256": None, "refusal": "file-hash-changed"}
    readable = run_cli(tmp_path, "lifecycle-try-hash", None, "--path", str(locked))
    assert readable["sha256"].startswith("sha256:") and readable["refusal"] == "file-hash-changed"  # differs from the fake recorded hash


def test_close_project_refuses_a_modified_project_document(tmp_path: Path) -> None:
    # Review M2: the .PrjPcb is not a logical document; its own modified flag refuses the close.
    project = "C:\\w\\p.PrjPcb"
    members = [{"path": "C:\\w\\a.SchDoc", "modified": False}, {"path": "C:\\w\\b.PcbDoc", "modified": False}]
    assert run_cli(tmp_path, "project-close-modified", {"project_path": project, "project_modified": True, "members": members}) == {"modified": [project], "may_close": False}
    assert run_cli(tmp_path, "project-close-modified", {"project_path": project, "project_modified": False, "members": members}) == {"modified": [], "may_close": True}
    members[1]["modified"] = True
    assert run_cli(tmp_path, "project-close-modified", {"project_path": project, "project_modified": True, "members": members})["modified"] == ["C:\\w\\b.PcbDoc", project]
    action = body((PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8"), "internal static object CloseProject(IClient? client, JsonElement parameters)")
    assert "IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true" in action
    assert action.index("DocumentLifecycleCore.ProjectCloseModified(path, projectModified, memberStates)") < action.index("workspace.DM_CloseProject(path)")


def test_test_only_actions_are_admitted_but_never_promoted(tmp_path: Path) -> None:
    # Review H1: the upgrade gate's expected action/family sets come from promoted maturities only.
    rows = [{"action": "a.real", "maturity": "available"}, {"action": "a.hw", "maturity": "available-hardware"},
            {"action": "test.host.modal", "maturity": "available-test-only"}, {"action": "a.canary", "maturity": "canary-required"}]
    result = run_cli(tmp_path, "capability-promoted", {"actions": rows})
    assert result["promoted"] == ["a.real", "a.hw"]
    assert result["admitted"] == ["a.real", "a.hw", "test.host.modal"]
    gate = (PLUGIN / "UpgradeGateActions.cs").read_text(encoding="utf-8")
    assert gate.count("CapabilityMaturityCore.Promoted(value.Maturity)") == 2 and 'StartsWith("available"' not in gate
    overlay = ROOT.parent / "etch-re-overlay/plugin/TestHostApproval.cs"
    if overlay.exists():
        assert overlay.read_text(encoding="utf-8").count("CapabilityMaturityCore.TestOnly") == 3


def test_attach_never_trusts_an_action_supplied_record() -> None:
    # Review L3: resource_actuals.opened_modified_documents is overwritten from the worker record or removed.
    guard = (PLUGIN / "ReadOnlyDocumentGuard.cs").read_text(encoding="utf-8")
    attach = body(guard, "internal static object Attach(object result, IReadOnlyDictionary<string, Entry>? recorded)")
    assert "actuals.Remove(ResultKey);" in attach and "actuals[ResultKey] = new JsonArray(recorded!" in attach
    assert "if (!hasRecord)\n                return result!;" in attach
    # Typed results cannot inject it: the key and its constant appear in no other plugin source.
    for path in PLUGIN.glob("*.cs"):
        if path.name not in ("ReadOnlyDocumentGuard.cs", "DocumentLifecycle.cs"):
            text = path.read_text(encoding="utf-8")
            assert "opened_modified_documents" not in text and "OpenedModifiedDocuments.ResultKey" not in text, path.name
    assert "opened_modified_documents" not in (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")


@pytest.mark.parametrize(("values", "refusal"), [
    ({"loaded_before_job": False, "modified": True, "hash_before_load": A, "hash_now": A}, None),
    ({"loaded_before_job": False, "modified": False, "hash_before_load": A, "hash_now": A}, "not-modified"),
    ({"loaded_before_job": True, "modified": True, "hash_before_load": A, "hash_now": A}, "loaded-before-job"),
    ({"loaded_before_job": False, "modified": True, "hash_before_load": None, "hash_now": A}, "hash-unavailable"),
    ({"loaded_before_job": False, "modified": True, "hash_before_load": A, "hash_now": B}, "file-hash-changed"),
    ({"loaded_before_job": False, "modified": True, "hash_before_load": A, "hash_now": None}, "file-hash-changed"),
])
def test_project_load_transient_rule_is_fail_closed(tmp_path: Path, values: dict, refusal: str | None) -> None:
    # B8: an older .PrjPcb comes up modified from Altium's own load. Only that flag (project not loaded before the
    # job's load call, file unchanged on disk) may be cleared without saving; a project the operator already had
    # loaded keeps its flag, so close_project still refuses real unsaved changes.
    assert run_cli(tmp_path, "project-load-transient", values) == {"clear_without_saving": refusal is None, "refusal": refusal}


@pytest.mark.parametrize(("values", "refusal"), [
    ({"hash_at_load": A, "hash_now": A, "fingerprint_at_load": F, "fingerprint_now": F}, None),
    ({"hash_at_load": A, "hash_now": B, "fingerprint_at_load": F, "fingerprint_now": F}, "file-hash-changed"),
    ({"hash_at_load": None, "hash_now": A, "fingerprint_at_load": F, "fingerprint_now": F}, "hash-unavailable"),
    ({"hash_at_load": A, "hash_now": A, "fingerprint_at_load": None, "fingerprint_now": F}, "in-memory-unverifiable"),
    ({"hash_at_load": A, "hash_now": A, "fingerprint_at_load": F, "fingerprint_now": None}, "in-memory-unverifiable"),
    ({"hash_at_load": A, "hash_now": A, "fingerprint_at_load": F, "fingerprint_now": G}, "in-memory-changed"),
    ({"hash_at_load": A, "hash_now": A, "fingerprint_at_load": "doc=1;par=2;var=3;opt=4", "fingerprint_now": "doc=1;par=9;var=3;opt=4"}, "in-memory-changed:par:2>9"),
    ({"hash_at_load": A, "hash_now": A, "fingerprint_at_load": "docn=3;doc=" + "a" * 16, "fingerprint_now": "docn=4;doc=" + "b" * 16}, "in-memory-changed:doc,docn:3>4"),
    ({"hash_at_load": A, "hash_now": A, "fingerprint_at_load": "doc=1;par=2;var=3;opt=4", "fingerprint_now": "doc=1;par=2;var=3;opt=4"}, None),
])
def test_job_brought_up_project_closes_unsaved_only_when_unchanged(tmp_path: Path, values: dict, refusal: str | None) -> None:
    # ECO apply: the action reopens a registered project's .PrjPcb and Altium flags it from its message queue. The
    # lifecycle closes it unsaved only when the file and the in-memory project (documents, parameters, variants,
    # options) are unchanged since the job resolved it; an action's or operator's unsaved project edit still fails.
    assert run_cli(tmp_path, "project-opened-modified", values) == {"close_without_saving": refusal is None, "refusal": refusal}


def test_project_loads_clear_only_their_own_transient_flag_and_never_save() -> None:
    source = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")
    helper = body(source, "internal static object? Clear(IClient? client, IProject project, string path, bool loadedBeforeJob")
    assert "DocumentLifecycleCore.ProjectLoadTransientRefusal(loadedBeforeJob, true, hashBeforeLoad" in helper
    assert "SetModified(false)" in helper and "Save" not in helper
    open_project = body(source, "internal static object OpenProject(IClient client, JsonElement parameters)")
    # The hash is taken before the open, and only when the project was not already loaded.
    assert open_project.index("wasOpen ? null : DocumentLifecycleCore.TryFileSha256(path)") < open_project.index("workspace.DM_OpenProject(path, true)")
    assert "ProjectLoadTransient.Clear(client, opened, path, wasOpen, hashBeforeOpen, stage)" in open_project
    for stage in ('"open"', '"load-documents"', '"compile"', '"idle"'):
        assert f"ProjectTransient({stage})" in open_project
    # Altium sets the flag from its message queue after the calls return (live: stage "idle").
    assert open_project.index("Application.DoEvents()") < open_project.index('ProjectTransient("idle")')
    assert "project_load_transient = loadTransient" in open_project
    resolve = body(source, "internal static IProject ResolveProject(JsonElement parameters)")
    # A registered project is recorded only when its document is not open; a fresh load records the pre-load hash.
    assert "IClientHelper.GetDocumentByPath(client, requested) is null" in resolve
    assert resolve.index("TryFileSha256(requested);") < resolve.index("DM_LoadProjectHidden")
    assert "ProjectLoadTransient.Record(loaded, requested, hashBeforeLoad)" in resolve
    compile_action = body(source, "internal static object Compile(IClient client, JsonElement parameters, bool includeDiagnostics)")
    assert compile_action.index("hashBeforeLoad = DocumentLifecycleCore.TryFileSha256(requestedPath)") < compile_action.index("IWorkspaceHelper.DM_LoadProjectHidden(workspace, requestedPath)")
    assert "ProjectLoadTransient.Record(project, requestedPath, hashBeforeLoad)" in compile_action
    lifecycle = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert 'state.Path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)' in lifecycle
    assert "DocumentLifecycleCore.ProjectOpenedModifiedRefusal(recorded.Sha256BeforeOpen" in lifecycle


def test_sheet_from_symbol_closes_only_sheets_it_opened() -> None:
    # Live 2026-12-08: the hidden project load left the parent and an existing child open and modified, so the job
    # lifecycle failed a successful plan/apply. Every sheet the call opens goes through JobSheets, which closes it again;
    # a modified one is cleared only under the fail-closed opened-modified rule, never for a sheet open before the call.
    source = (PLUGIN / "ReusableBlockHierarchy.cs").read_text(encoding="utf-8")
    opener = body(source, "internal IServerDocument Open(string path)")
    assert opener.index("GetDocumentByPath(client, path) is { } existing") < opener.index("TryFileSha256(path)") < opener.index("IClientHelper.OpenDocument(client, \"SCH\", path)") < opener.index("InMemoryFingerprint(path)")
    closer = body(source, "internal void CloseAll()")
    assert closer.index("OpenedModifiedRefusal(false, false, hash, DocumentLifecycleCore.TryFileSha256(path), fingerprint, OpenedModifiedDocuments.InMemoryFingerprint(path))") < closer.index("document.SetModified(false)")
    assert "kept-modified" in closer and "DoSafeFileSave" not in closer
    # Reads of the parent and of child sheets never open a document outside the tracker.
    for signature in ("private static object SheetFromSymbolCore(", "private static (string Name, int IoType)[] ReadPorts(",
                      "private static object SyncCore(", "private static SyncRead ReadSync("):
        assert "GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument" not in body(source, signature)
    for signature in ("private static object SyncCore(", "private static SyncRead ReadSync("):
        assert "IClientHelper.OpenDocument" not in body(source, signature)
    # sheet_from_symbol (plan/apply), from_sheet and block.sync (plan/apply) each close what they opened.
    assert source.count("finally { sheets.CloseAll(); }") == 3


def test_finish_records_the_memory_census_without_a_forced_collect() -> None:
    # SWAPPERF6: a forced collect + RCW sweep after the closes freed idle memory but did not keep repeated
    # annotation_swap.inspect runs flat (floor +0.34 GB/run, next peak not lower), so Finish only records the census.
    source = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    finish = body(source, "internal void Finish(object? result, string actionOutcome)")
    assert "ReleaseComAndCollect" not in finish and "lifecycle_finish_collect" not in finish
    census = finish.index('"private_memory_after_close_bytes"')
    assert finish.index("var openedByJob = ") < finish.index("if (openedByJob > 0)") < census
    assert finish.index("foreach (var value in remainingOwned)") < census < finish.index("DocumentLifecycleCore.Stamp(report);")
    assert '"managed_heap_bytes", GC.GetTotalMemory(false)' in finish
    assert 'report["advisory"]!.AsObject()["memory_census"] = memoryCensus;' in finish


def test_pcbdoc_open_before_rules_import_is_open_after_no_lifecycle_error() -> None:
    # RULESIMP1LIVE: an operator-open PcbDoc was closed by pcb.rules.import, so DocumentLifecycle reported
    # OPERATOR_DOCUMENT_UNEXPECTEDLY_CLOSED. The open state is recorded before the job and given back at the end.
    rules = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
    settle = body(rules, "internal void Settle(IClient client)")
    # Nothing open before the job: the job's own document is still closed (unchanged behaviour).
    # RULESFOCUS1: the branches are an if/else chain (no early return) so the focus restore runs after each.
    assert settle.index("if (!WasOpen)") < settle.index("Close(client, Path);") < settle.index("else if (WasShown)")
    # Open before: reopened, and shown again when it was shown; a failed reopen is an error, never silent.
    # CLOSEAUDIT2: reopened as its own kind (PCB for a PcbDoc), no longer a fixed "PCB".
    assert 'WorkspaceActions.OpenShownDocument(client, Kind, Path, hideOthers: false)' in settle
    assert 'IClientHelper.OpenDocument(client, Kind, Path) is null' in settle and "throw new IOException" in settle
    capture = body(rules, "internal static PriorDocumentState Capture(IClient client, string path, string? kind = null)")
    assert "document is not null" in capture and "GetIsShown()" in capture

    source = (PLUGIN / "PcbRuleImportActions.cs").read_text(encoding="utf-8")
    action = body(source, "internal static object Import(IClient client, JsonElement parameters)")
    # Captured before anything in the job opens or shows the board.
    capture_at = action.index("PcbRuleActions.PriorDocumentState.Capture(client, path)")
    assert capture_at < action.index("PcbRuleSystem.RequireClassicAt(") < action.index("ShowForEditor(client, path)")
    success, rollback = action.split("catch (Exception error)", 1)
    # The verify cycle (close + reopen) stays; the final unconditional close is gone.
    tail = success[success.index("var output = PcbRuleActions.Hash(path);"):]
    assert "prior.Settle(client);" in tail and "PcbRuleActions.Close(client, path)" not in tail
    # Restore path: the file still has to be closed for the byte restore; both branches settle afterwards.
    assert rollback.index("PcbRuleActions.Close(client, path);") < rollback.index("File.Copy(backup, path, true);")
    assert rollback.count("prior.Settle(client);") == 2


def test_other_save_reopen_callers_give_an_operator_open_board_back() -> None:
    for name, signature in (("EnclosureActions.cs", '"pcb.enclosure.apply"'), ("McadActions.cs", '"pcb.mcad.apply"')):
        source = (PLUGIN / name).read_text(encoding="utf-8")
        start = source.index("var prior = PcbRuleActions.PriorDocumentState.Capture(client,")
        # Recorded before OpenPath opens the board for the job.
        assert start < source.index(f"OpenPath(client, parameters, {signature})", start)
        _, rollback = source[start:].split("catch (Exception error)", 1)
        rollback = rollback[:rollback.index("catch (Exception rollback)")]
        assert rollback.index("File.Copy(backup, path, true);") < rollback.index("prior.Settle(client);")
        assert "if (prior.WasOpen) prior.Settle(client);" in source[start:]
    # PcbRuleSystem already closes only what its check opened; rules.export closes only when it opened.
    assert "if (opened)\n            PcbRuleActions.Close(client, path);" in (PLUGIN / "PcbRuleSystem.cs").read_text(encoding="utf-8")
    assert "if (opened) PcbRuleActions.Close(client, path);" in (PLUGIN / "PcbRuleExportActions.cs").read_text(encoding="utf-8")
