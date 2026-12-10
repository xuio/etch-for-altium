"""Plugin reliability fixes. The SDK-free rules (PluginReliabilityCore, FileSha256, AtomicDiagnosticFile) are
checked on values through ProviderDataCli `plugin-reliability`; the Altium-bound wiring, which needs a live Altium,
gets static checks here and a live check in the clean install test."""
from __future__ import annotations

import hashlib
import json
import os
import re
import subprocess
from pathlib import Path

import pytest

from providerdata_cli import ensure_cli

SRC = Path(__file__).resolve().parents[1] / "native/managed-plugin/src"
PLUGIN = SRC / "Etch.Plugin"


def run(tmp_path: Path, **document) -> dict:
    cli = ensure_cli()
    path = tmp_path / "reliability-input.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    result = subprocess.run(["dotnet", str(cli), "plugin-reliability", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def source(name: str) -> str:
    return (SRC / name).read_text(encoding="utf-8")


# 1. ObserveApplyReadback: a memory ceiling propagates instead of falling back to a (larger) full observe.
@pytest.mark.parametrize("code,falls_back", [
    ("MEMORY_BUDGET_EXCEEDED_DURING_STATE_READBACK", False),
    ("MEMORY_BUDGET_EXCEEDED", False),
    ("UNSAVED_DOCUMENT_CHANGES", False),
    ("PCBLIB_COMPONENT_NOT_FOUND", True),
    (None, True),
])
def test_apply_readback_fallback_policy(tmp_path, code, falls_back):
    assert run(tmp_path, op="readback-fallback", code=code)["falls_back"] is falls_back


def test_apply_reads_back_the_whole_staged_library_and_guards_untouched_resources():
    # Seen live: the native save rewrites every footprint, so the readback must not reuse the prior
    # observation for untouched resources; it observes the staged file fully and refuses before publish.
    text = source("Etch.Plugin/LibraryStateActions.cs")
    assert "ObserveApplyReadback" not in text
    converge = text[text.index('var nativeResult = LibraryMutationActions.Apply('):text.index('File.Move(staging, path, true);')]
    assert "ObserveBundle(client, staging, executionAssetDirectory" in converge and "allowCache: false" in converge
    assert "LibraryApplyGuards.UntouchedChanges(" in converge and '"LIBRARY_COLLATERAL_CHANGE"' in converge


# 2. The worker's exclusive lease releases every invocation field, and never those of a newer invocation.
def test_worker_exclusive_lease_releases_all_invocation_state():
    text = source("Etch.Worker/WorkerAutomationModule.cs")
    dispose = text[text.index("private sealed class ExclusiveLease"):]
    assert "ClearInvocationState();" in dispose and "Volatile.Read(ref _invocationActive) == 0" in dispose
    assert "_client = null;" not in dispose
    clear = text[text.index("private static void ClearInvocationState()"):text.index("internal static bool WasDocumentOpenAtInvocation")]
    for field in ("_client", "_dispatcher", "_documentLeaseRegistrar", "_nativeDependencyRetentionRegistrar", "_openAtInvocation"):
        assert f"{field} = null;" in clear


# 3. OutJob inspect reports the resolved BOM template path.
def test_bom_template_resolution(tmp_path):
    project = str(tmp_path / "board" / "board.PrjPcb")
    assert run(tmp_path, op="bom-template", project=project, template="bom.xlsx")["resolved"] == str(tmp_path / "board" / "bom.xlsx")
    assert run(tmp_path, op="bom-template", project=project, template="/abs/bom.xlsx")["resolved"] == "/abs/bom.xlsx"
    assert run(tmp_path, op="bom-template", project=project, template=" ")["resolved"] is None


def test_outjob_row_reports_the_resolved_template():
    text = source("Etch.Plugin/OutJobActions.cs")
    assert "bom_template_resolved = bomTemplateResolved," in text
    assert "bom_template_resolved = bomTemplate," not in text


# 4. FullPcbDisplayScope.Dispose never throws (it would replace the action's own error); a failure is parked.
def test_display_scope_dispose_never_throws():
    text = source("Etch.Plugin/RenderActions.cs")
    scope = text[text.index("private sealed class FullPcbDisplayScope"):]
    dispose = scope[scope.index("public void Dispose()"):scope.index("public void CaptureView(")]
    without_lambdas = re.sub(r"Step\(\(\) =>\s*\{.*?\n            \}\);", "", dispose, flags=re.S)
    assert not re.search(r"\bthrow\b", without_lambdas)
    assert "pendingDisplayRestoreFailure ??=" in dispose
    execute = source("Etch.Plugin/ManagedActions.cs")
    assert "RenderActions.ThrowIfDisplayRestoreFailed();" in execute and "RenderActions.ResetDisplayRestoreFailure();" in execute


# 5. Worker capabilities are parsed once per loaded worker generation, not on every job.
def test_capabilities_parsed_once_per_generation():
    text = source("Etch.Plugin/ReloadableWorkerHost.cs")
    body = text[text.index("internal static ActionCapability[] Capabilities()"):text.index("internal static ActionCapability? FindCapability")]
    assert "ParseCapabilities" not in body and "_active.CapabilityList" in body
    assert text.count("ParseCapabilities(") == 2  # the definition and the single call at worker load


# 6. Diagnostics: atomic temp-then-move, no-follow.
def test_diagnostic_write_is_atomic_and_overwrites(tmp_path):
    folder = tmp_path / "Plugin"
    assert run(tmp_path, op="diagnostic-write", folder=str(folder), name="d.txt", content="first")["written"] is True
    assert run(tmp_path, op="diagnostic-write", folder=str(folder), name="d.txt", content="second")["written"] is True
    assert (folder / "d.txt").read_text() == "second"
    assert sorted(p.name for p in folder.iterdir()) == ["d.txt"]  # no temp file left behind


@pytest.mark.skipif(os.name == "nt", reason="symlinks need privileges on Windows")
def test_diagnostic_write_refuses_links(tmp_path):
    outside = tmp_path / "outside.txt"
    outside.write_text("keep")
    folder = tmp_path / "Plugin"
    folder.mkdir()
    (folder / "d.txt").symlink_to(outside)
    assert run(tmp_path, op="diagnostic-write", folder=str(folder), name="d.txt", content="x")["written"] is False
    assert outside.read_text() == "keep"
    real = tmp_path / "real"
    real.mkdir()
    linked = tmp_path / "linked"
    linked.symlink_to(real, target_is_directory=True)
    assert run(tmp_path, op="diagnostic-write", folder=str(linked), name="d.txt", content="x")["written"] is False
    assert list(real.iterdir()) == []


def test_diagnostic_writers_use_the_atomic_helper():
    for name in ("Etch.Plugin/AutomationModule.cs", "Etch.Worker/WorkerAutomationModule.cs", "Etch.Plugin/JobErrorLog.cs"):
        text = source(name)
        assert "AtomicDiagnosticFile.Write(" in text and "File.WriteAllText" not in text, name


# 7. Catches that hid wrong results.
def test_track_length_is_null_when_a_primitive_was_unreadable(tmp_path):
    assert run(tmp_path, op="track-length", mm=12.3456789, unreadable=0) == {"mm": 12.345679, "reason": None}
    result = run(tmp_path, op="track-length", mm=12.3, unreadable=2)
    assert result["mm"] is None and result["reason"].startswith("unreadable-primitives: 2 ")


def test_result_hiding_catches_now_count():
    assert "catch (COMException) { }" not in source("Etch.Plugin/ConnectivityActions.cs")
    census = source("Etch.Plugin/PcbCensusActions.cs")
    assert "catch (COMException) { ownerUnreadable = true; }" in census and "owner_unreadable = OwnerUnreadable" in census
    cross = source("Etch.Plugin/CrossProbeActions.cs")
    assert "catch (Exception) { skipped++; }" in cross and '["pcb_index_skipped_objects"] = pcbSkipped' in cross


# 8. One byte-hash implementation; the bare and "sha256:" formats stay as they were.
def test_file_sha256_matches_hashlib(tmp_path):
    path = tmp_path / "blob.bin"
    path.write_bytes(bytes(range(256)) * 17)
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    assert run(tmp_path, op="file-sha256", path=str(path)) == {"hex": digest, "prefixed": "sha256:" + digest}


def test_no_private_byte_hash_copies_remain():
    copies = []
    for path in SRC.glob("Etch.*/*.cs"):
        for match in re.finditer(r"static string HashFile\(string path\)(.*)", path.read_text(encoding="utf-8")):
            if "FileSha256." not in match.group(1):
                copies.append(path.name)
    # StepSemanticIdentity.HashFile is a different hash on purpose: the semantic identity of decoded STEP text.
    assert copies == ["StepSemanticIdentity.cs"]


# Every hash-bound check takes an expected hash in both printed forms (bare hex or "sha256:" + hex).
@pytest.mark.parametrize("expected,matches", [
    ("a" * 64, True), ("sha256:" + "a" * 64, True), ("SHA256:" + "A" * 64, True), (" sha256:" + "a" * 64 + " ", True),
    ("b" * 64, False), ("sha256:" + "a" * 63, False), ("", False), ("sha256:", False)])
def test_expected_hashes_match_in_both_printed_forms(tmp_path, expected, matches):
    assert run(tmp_path, op="sha256-matches", expected=expected, actual="a" * 64)["matches"] is matches


def test_outjob_outputs_apply_and_library_schema_use_the_one_hash_normalization():
    outputs = source("Etch.Plugin/OutJobOutputsActions.cs")
    for name in ("expectedProject, projectBefore", "expectedOutJob, outjobBefore", "expectedPlan, planSha"):
        assert f"Etch.ProviderData.FileSha256.Matches({name})" in outputs
    assert "StringComparison.OrdinalIgnoreCase))\n            throw new ApiException(409" not in outputs
    assert "FileSha256.Matches(expected, actual)" in source("Etch.Plugin/LibrarySchemaActions.cs")
    assert "FileSha256.Bare(value)" in source("Etch.Plugin/SymbolPlacementActions.cs")
