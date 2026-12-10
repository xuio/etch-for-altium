"""Source assertions for the local snippet actions (design.snippet.*, SnippetActions.cs)."""
from pathlib import Path
import json
import re

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "SnippetActions.cs").read_text()

ACTIONS = {
    # action: (handler, effect, mutation, maturity, params)
    "design.snippet.inspect": ("List", "read", "false", "available", ["snippet_dir"]),
    "design.snippet.create.plan": ("CreatePlan", "read", "false", "available",
                                   ["path", "designators", "snippet_dir", "name", "include_copper"]),
    "design.snippet.create.apply": ("CreateApply", "write-design", "true", "available",
                                    ["path", "designators", "snippet_dir", "name", "include_copper", "expected_sha256"]),
    # Place is not live-proven yet: experimental until a live proof on a host.
    "design.snippet.place.plan": ("PlacePlan", "read", "false", "available",
                                  ["path", "snippet", "at_mm", "designators"]),
    "design.snippet.place.apply": ("PlaceApply", "write-design", "true", "available",
                                   ["path", "snippet", "at_mm", "designators", "show_designators", "expected_sha256", "fault_after"]),
}


def _body(name: str) -> str:
    """Text of one static method (from its signature to the next top-level member)."""
    start = re.search(rf"static \w+(?:<[^>]+>)? {name}\(", SOURCE).start()
    end = SOURCE.find("\n    }\n", start)
    return SOURCE[start:end]


def test_plan_table_registered_everywhere():
    managed = (PLUGIN / "ManagedActions.cs").read_text()
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    actions = json.dumps(json.loads((ROOT / "generated/actions.json").read_text()))
    from etch_for_altium.etch_mcp_capabilities import ACTIONS as CAPS  # noqa: PLC0415
    for action, (handler, effect, mutation, maturity, params) in ACTIONS.items():
        assert f'"{action}" => SnippetActions.{handler}(client, parameters)' in managed, action
        assert f'new("{action}", "project", "{maturity}", {mutation},' in catalog, action
        assert action in actions, action
        assert CAPS[action]["effect"] == effect, action
        assert sorted(CAPS[action]["params"]) == sorted(params), action
        only = 'JsonFields.Only(parameters, "' + action + ' params", ' + ", ".join(f'"{p}"' for p in params) + ")"
        assert only in SOURCE, action
    assert 'Include="..\\Etch.Plugin\\SnippetActions.cs"' in (PLUGIN.parent / "Etch.Worker/Etch.Worker.csproj").read_text()


def test_refusal_codes():
    for code in ["SNIPPET_EXISTS", "UNSAVED_DOCUMENT_CHANGES", "SNIPPET_CREATE_PLAN_BLOCKED", "SNIPPET_VIEW_UNAVAILABLE",
                 "SNIPPET_CREATE_UNSUPPORTED", "SNIPPET_CREATE_FAILED", "SNIPPET_SOURCE_MUTATED", "SNIPPET_PLACE_PLAN_BLOCKED",
                 "SNIPPET_PLACE_READBACK_MISMATCH", "SNIPPET_PLACE_ROLLED_BACK", "ROLLBACK_FAILED", "SNIPPET_SOURCE_KIND",
                 "SNIPPET_NAME_INVALID", "SNIPPET_DESIGNATORS_REQUIRED", "SNIPPET_INCLUDE_COPPER_PCB_ONLY", "SNIPPET_TARGET_KIND",
                 "SNIPPET_KIND_MISMATCH", "SNIPPET_AT_REQUIRED", "SNIPPET_DESIGNATOR_MODE", "SNIPPET_FOLDER_NOT_FOUND",
                 "DOCUMENT_CLOSE_FAILED", "READ_ONLY_INSPECTION_MUTATED_FILE"]:
        assert f'"{code}"' in SOURCE, code
    # PCB create is refused by Altium's writer: the plan warns, the apply fails closed (no file left).
    assert 'var warnings = request.Kind == "pcb" ? new[] { PcbCreateWarning } : [];' in _body("CreatePlan")
    assert '"SNIPPET_CREATE_FAILED" : "SNIPPET_CREATE_UNSUPPORTED"' in _body("CreateApply")
    # designators=reset is schematic-only; a place onto the other document kind is refused.
    request = _body("PlaceRequest")
    assert 'designators == "reset" && kind == "pcb"' in request and "Kind(snippet) != kind" in request


def test_no_workspace_or_interactive_routes():
    for banned in ["SaveSnippetToServer", "CreateServerSnippet", "ReleaseSnippet", "WorkspaceManager", "VaultGUID",
                   "InteractivePlaceReuseBlockSnippet", "IServerDocumentHelper.PlaceSnippet", "RunProcess"]:
        assert banned not in SOURCE, banned
    assert "IServerDocumentHelper.CreateSnippetFile(" in SOURCE


def test_lifecycle_snippet_closed_in_finally_unless_open_before():
    # Plans and readbacks closed the snippet only on a normal return; a throw left it open
    # (lifecycle guard UNEXPECTED_DOCUMENT_OPENED). Now: open, try the computation, close in finally.
    compute = _body("ComputePlace")
    was_open = compute.index("var snippetWasOpen = IClientHelper.GetDocumentByPath(client, request.Snippet) is not null;")
    opened = compute.index("_ = Open(client, request.Kind, request.Snippet);")
    body = compute.index("try { return ComputePlaceOpen(client, request); }")
    close = compute.index("finally")
    assert was_open < opened < body < close
    assert "if (!snippetWasOpen)\n                CloseUnmodified(client, request.Snippet);" in compute[close:]
    # The inner computation never opens or closes the snippet itself.
    inner = _body("ComputePlaceOpen")
    assert "Open(client, request.Kind, request.Snippet)" not in inner and "Close(" not in inner
    # Apply: a snippet the caller had open stays open; one etch opened is closed unmodified.
    apply = _body("PlaceApply")
    assert apply.index("var snippetWasOpen = ") < apply.index("var plan = ComputePlace(client, request);")
    assert "if (!snippetWasOpen)\n                CloseUnmodified(client, request.Snippet);" in apply
    assert "finally { Close(client, request.Snippet); }" not in SOURCE
    unmodified = _body("CloseUnmodified")
    assert unmodified.index("SetModified(false)") < unmodified.index("Close(client, path)")


def test_place_apply_hash_bound_with_byte_exact_rollback():
    apply = _body("PlaceApply")
    assert apply.index("RequireHash(request.Path, expected);") < apply.index("var backup = Backup(request.Path);")
    assert "File.Copy(backup, request.Path, true);" in apply
    # Restore check uses the one case-insensitive hash normalization (FileSha256.Matches; HASH-CASE-SWEEP).
    assert "File.Copy(backup, request.Path, true);\n                if (!FileSha256.Matches(expected, Hash(request.Path)))\n" \
        "                    throw new IOException(\"restored hash mismatch\");" in apply
    assert 'return new { status = "noop", path = request.Path, output_sha256 = expected, change_count = 0 };' in apply


def test_rollback_removes_in_memory_copies_before_restore():
    # The server keeps a project document loaded after its client close: byte restore alone left the copies of failed
    # applies in memory and the next apply saved them (three "U?" owners for one U1, live on par6).
    apply = _body("PlaceApply")
    assert "CopySch(request, added, faultAfter)" in apply and "CopyPcb(request, added, faultAfter)" in apply
    assert apply.index("unplaced = Unplace(request, added, countBefore);") < apply.index("File.Copy(backup, request.Path, true);")
    assert "copies_removed = unplaced" in apply
    unplace = _body("Unplace")
    assert "RemoveSchObject(copy)" in unplace and "RemovePCBObject(copy)" in unplace
    assert "SchTopLevel(target).Count() != countBefore" in unplace
    assert "added.Add(copy);" in _body("CopySch") and "added.Add(copy);" in _body("CopyPcb")


def test_create_focus_skipped_when_current_else_one_guarded_retry():
    create = _body("CreateApply")
    assert "focus = FocusView(client, document, view, request.Source);" in create
    assert "IClientHelper.SetCurrentView" not in create
    focus = _body("FocusView")
    assert 'return "current";' in focus and "when (attempt == 0 && error is not ApiException)" in focus
    assert 'return attempt == 0 ? "set" : "retried";' in focus


def test_create_focus_shows_document_through_foreground_lease():
    # After an instance restart SetCurrentView on a freshly opened, never shown document raised an
    # access violation in X2 on every try (3/3 live, retry included); the plugin's own route is ShowDocument.
    focus = _body("FocusView")
    assert "ForegroundLease.ShowDocument(client, document);" in focus
    assert "SetCurrentView" not in focus
    assert focus.index("ForegroundLease.ShowDocument") < focus.index("document.Focus();")


def test_fault_after_is_test_only_and_fails_inside_the_copy_loops():
    # Live rollback proof needs a failure after a partial copy; the injected error must reach the rollback catch.
    apply = _body("PlaceApply")
    assert '"fault_after");' in apply and 'JsonFields.Int(parameters, "fault_after", 0)' in apply
    assert apply.index("CopyPcb(request, added, faultAfter)") < apply.index("catch (Exception error)")
    for name in ("CopySch", "CopyPcb"):
        body = _body(name)
        assert body.index("copied++;") < body.index("FaultAfter(copied, faultAfter);")
    fault = _body("FaultAfter")
    assert "faultAfter > 0 && copied == faultAfter" in fault and "SNIPPET_PLACE_FAULT_INJECTED" in fault
    actions = json.loads((ROOT / "generated/actions.json").read_text())["actions"]
    entry = next(item for item in actions if item["action"] == "design.snippet.place.apply")
    assert entry["params"]["fault_after"] == "test-only"
