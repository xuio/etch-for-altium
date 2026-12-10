"""HARNESS-RECREATE: re-creating a harness document path that was already created (and then deleted) in the same Altium
process fails natively with "same key" and then poisons every later create until a restart (live par2,
HARNESS-STALE-LIVE1). etch records each harness path it creates, on disk under the instance's state root and keyed by the
Altium process (so a Worker reload keeps it and a new process starts empty), and refuses such a re-create before any
native call with 409 ALTIUM_DOCUMENT_LIST_STALE, reason path_created_this_session."""
from __future__ import annotations

from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
SCAFFOLD = (ROOT / "native/managed-plugin/src/Etch.Plugin/ProjectScaffoldActions.cs").read_text(encoding="utf-8")
W = "C:\\Etch\\instances\\par2\\work\\sl3\\"


def _registry(recorded: list[str], target: str, pid: int = 22660, ticks: int = 638000000000000000,
              files: list[str] | None = None) -> dict:
    return run_json("created-documents", {"recorded": recorded, "target": target, "process_id": pid,
                                          "process_started_ticks": ticks, "files": files or []})


def test_a_path_created_in_this_process_is_refused_case_and_form_insensitive():
    recorded = [W + "G.WirDoc"]
    assert _registry(recorded, W + "G.WirDoc")["created"] is True
    assert _registry(recorded, W.lower().replace("\\", "/") + "g.wirdoc")["created"] is True
    assert _registry(recorded, W + "sub\\..\\.\\G.WirDoc")["created"] is True
    assert _registry(recorded, "C:\\Etch\\instances\\par2\\work\\\\sl3\\G.WirDoc")["created"] is True
    assert _registry(recorded, W + "K.WirDoc")["created"] is False
    assert _registry([], W + "G.WirDoc")["created"] is False


def test_only_harness_kinds_are_guarded_and_the_key_is_normalised():
    assert _registry([], W + "G.WirDoc")["harness"] is True
    assert _registry([], W + "L.LdrDoc")["harness"] is True
    assert _registry([], W + "Top.SchDoc")["harness"] is False
    assert _registry([], "c:/Etch/x/./y/../G.WirDoc")["key"] == "c:\\Etch\\x\\G.WirDoc"


def test_the_registry_file_is_keyed_by_the_altium_process():
    first = _registry([], W + "G.WirDoc", pid=22660, ticks=1)["file_name"]
    assert first == "x2-22660-1.txt"
    assert _registry([], W + "G.WirDoc", pid=24940, ticks=1)["file_name"] != first
    assert _registry([], W + "G.WirDoc", pid=22660, ticks=2)["file_name"] != first  # a reused pid is a new process
    obsolete = _registry([], W + "G.WirDoc", files=["x2-1-1.txt", "x2-22660-638000000000000000.txt", "notes.md"])["obsolete"]
    assert obsolete == ["x2-1-1.txt"]


def _create_native() -> str:
    return SCAFFOLD[SCAFFOLD.index("internal static void CreateNativeDocument("):SCAFFOLD.index("internal static string TemplateRoot =>")]


def test_native_create_checks_and_records_the_path_before_open_new_document():
    helper = _create_native()
    exists = helper.index("NATIVE_DOCUMENT_TARGET_EXISTS")
    guard = helper.index("RequireNotCreatedThisProcess(path);")
    stale = helper.index("RequireNoStaleListedDocument(client, path);")
    record = helper.index("RecordCreatedDocument(path);")
    assert exists < guard < stale < record < helper.index("client.StartServer(server)") < helper.index("IClientHelper.OpenNewDocument(")
    body = SCAFFOLD[SCAFFOLD.index("internal static void RequireNotCreatedThisProcess("):]
    body = body[:body.index("\n    }\n")]
    assert 'new ApiException(409, "ALTIUM_DOCUMENT_LIST_STALE"' in body
    assert 'reason = "path_created_this_session"' in body and "hint =" in body
    assert "OpenNewDocument" not in body
    registry = SCAFFOLD[SCAFFOLD.index("internal static string CreatedDocumentsFile"):]
    registry = registry[:registry.index(";")]
    assert "InstanceConfiguration.Root" in registry and "Environment.ProcessId" in registry
