"""HARNESS-STALE-PREVENT: a document Altium still lists after its file was deleted from disk poisons every later native
create in that session (409 ALTIUM_DOCUMENT_LIST_STALE since HARNESS-DUPKEY). etch never deletes a file Altium still
lists (it closes the document through Altium first) and refuses a native create early, before OpenNewDocument, when a
listed document is missing on disk."""
from __future__ import annotations

from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SCAFFOLD = (PLUGIN / "ProjectScaffoldActions.cs").read_text(encoding="utf-8")
HARNESS = (PLUGIN / "HarnessDocumentActions.cs").read_text(encoding="utf-8")
W = "C:\\Etch\\instances\\par5\\work\\dk1\\"


def _stale(listed: list[str], target: str, existing: list[str]) -> list[str]:
    return run_json("stale-documents", {"listed": listed, "target": target, "existing": existing})["stale"]


def test_listed_but_missing_target_or_harness_document_is_stale():
    listed = [W + "A.WirDoc", W + "B.WirDoc", W + "Top.SchDoc", "Messages", ""]
    # B.WirDoc deleted from disk while listed (live trigger): creates of B and of C are both refused
    assert _stale(listed, W + "B.WirDoc", [W + "A.WirDoc"]) == [W + "B.WirDoc"]
    assert _stale(listed, W + "C.WirDoc", [W + "A.WirDoc"]) == [W + "B.WirDoc"]
    # the target listed under another case / separator is the same document
    assert _stale([W.lower().replace("\\", "/") + "c.ldrdoc"], W + "C.LdrDoc", []) == [W.lower().replace("\\", "/") + "c.ldrdoc"]


def test_present_files_and_unrelated_missing_documents_are_not_stale():
    listed = [W + "A.WirDoc", W + "Top.SchDoc", "Messages"]
    assert _stale(listed, W + "C.WirDoc", [W + "A.WirDoc"]) == []
    assert _stale([], W + "C.WirDoc", []) == []


def _create_native() -> str:
    return SCAFFOLD[SCAFFOLD.index("internal static void CreateNativeDocument("):SCAFFOLD.index("internal static string TemplateRoot =>")]


def test_native_create_preflights_the_document_list_before_open_new_document():
    helper = _create_native()
    preflight = helper.index("RequireNoStaleListedDocument(client, path);")
    assert preflight < helper.index("client.StartServer(server)") < helper.index("IClientHelper.OpenNewDocument(")
    guard = SCAFFOLD[SCAFFOLD.index("internal static void RequireNoStaleListedDocument("):]
    guard = guard[:guard.index("\n    }\n")]
    assert "StaleDocumentCore.ListedButMissing(ListedDocumentPaths(client), path, File.Exists)" in guard
    assert 'new ApiException(409, "ALTIUM_DOCUMENT_LIST_STALE"' in guard and "stale_documents" in guard
    assert "OpenNewDocument" not in guard


def test_harness_create_rollback_closes_through_altium_before_delete():
    rollback = HARNESS[HARNESS.index("catch\n            {"):]
    rollback = rollback[:rollback.index("throw;")]
    assert "File.Delete(" not in rollback
    assert "ProjectScaffoldActions.DeleteCreatedDocument(client, path)" in rollback
    helper = SCAFFOLD[SCAFFOLD.index("internal static bool DeleteCreatedDocument("):]
    helper = helper[:helper.index("\n    }\n")]
    close = helper.index("IClientHelper.CloseDocument(client, open)")
    listed = helper.index("StaleDocumentCore.IsListed(ListedDocumentPaths(client), path)")
    assert close < listed < helper.index("File.Delete(path)")
