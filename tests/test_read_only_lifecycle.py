"""Read actions leave Altium's modified flags as they found them, and a missing input file is a 404.

Every catalogue action with Mutating=false (except the workspace open/show/close family, which changes the open
document set on purpose) runs inside ReadOnlyJobFlags: a flag the read set on a declared, already-open document is
cleared only when the file on disk and the in-memory design fingerprint are both unchanged; nothing is saved.
"""

import re
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
WORKER = PLUGIN.parent / "Etch.Worker/Etch.Worker.csproj"


def _text(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    depth = 0
    for index in range(text.index("{", start), len(text)):
        depth += {"{": 1, "}": -1}.get(text[index], 0)
        if depth == 0:
            return text[start:index + 1]
    raise AssertionError(f"unterminated body: {signature}")


def _catalogue() -> list[tuple[str, bool]]:
    rows = re.findall(r'new\("([a-z0-9_.]+)", "[^"]*", "[^"]*", (true|false),', _text("CapabilityCatalog.cs"))
    return [(name, flag == "true") for name, flag in rows]


RESTORE_ACTIONS = {"pcb.connectivity.inspect", "pcb.drc", "pcb.components.validate_placement", "pcb.routing.context",
                   "pcb.routing.quality", "design.state.inspect",
                   "pcb.readouts.inspect"}


def test_restore_is_limited_to_the_allowlisted_read_actions():
    text = _text("ReadOnlyJobFlags.cs")
    covers = text[text.index("internal static bool Covers("):text.index("internal static ReadOnlyJobFlags? Begin(")]
    assert "ReadOnlyFlagsCore.RestoreAllowed(action)" in covers
    core = (PLUGIN.parent / "Etch.ProviderData/ReadOnlyFlagsCore.cs").read_text(encoding="utf-8")
    listed = set(re.findall(r'^\s+"([a-z0-9_.]+)",?$', core[core.index("RestoreActions"):core.index("RestoreAllowed")], re.M))
    assert listed == RESTORE_ACTIONS
    names = {name for name, _ in _catalogue()}
    assert RESTORE_ACTIONS <= names
    # The guard's restore follows the same allowlist (the outermost action), not the guard's free-text label.
    assert "ReadOnlyFlagsCore.RestoreAllowed(CurrentAction)" in _body(text, "internal static bool TryRestore(")



def test_routing_context_refresh_flag_is_restored_and_a_refusal_is_reported():
    """BATCH-FIX9: pcb.routing.context on a fresh copy failed READ_ONLY_INSPECTION_MUTATED_FILE (job 5a7707a9): its
    ConnectivelyValidateNets set the flag, disk unchanged, and the guard's restore refused (action not allowlisted)."""
    context = _body(_text("PcbRoutingPathActions.cs"), "internal static object Context(")
    assert "ConnectivityActions.RefreshConnectivity(" in context and '"pcb.routing.context"' in context
    verify = _body(_text("ReadOnlyDocumentGuard.cs"), "internal JsonNode Verify()")
    assert "out var restoreRefusal" in verify
    assert 'evidence["modified_flag_restore_refused"] = restoreRefusal' in verify

def test_execute_wraps_the_outermost_dispatch_and_attaches_the_report():
    execute = _body(_text("ManagedActions.cs"), "internal static object Execute(")
    begin = execute.index("ReadOnlyJobFlags.Begin(client, action, parameters)")
    dispatch = execute.index("PlanHandles.Run(action, parameters, (inner, innerParameters) =>")
    finish = execute.index("readOnlyFlags?.Finish()")
    assert begin < dispatch < finish
    assert "outermost ? ReadOnlyJobFlags.Begin" in execute
    # Finish runs in the finally block: a failed read still restores what it may.
    assert execute.index("finally", dispatch) < finish
    assert "ReadOnlyJobFlags.Attach(result, readOnlyReport, guardRestored)" in execute
    # A COM error in Finish cannot replace the action's result or error.
    assert "try { readOnlyReport = readOnlyFlags?.Finish(); }" in execute


def test_flag_is_cleared_only_with_unchanged_file_and_fingerprint_and_never_saved():
    text = _text("ReadOnlyJobFlags.cs")
    assert "ReadOnlyFlagsCore.Refusal(" in text  # behaviour: test_read_flags_core.py
    finish = _body(text, "internal JsonObject? Finish()")
    assert finish.index("Refusal(") < finish.index("SetModified(false)")
    assert "DoSafeFileSave" not in text and "SetModified(true)" not in text
    restore = _body(text, "internal static bool TryRestore(IServerDocument document, string path, string hashBefore, string hashAfter, string? fingerprintBefore, out")
    assert restore.index("Refusal(") < restore.index("SetModified(false)")
    begin = _body(text, "internal static ReadOnlyJobFlags? Begin(")
    assert "document.GetModified()" in begin  # only documents that were clean when the read began
    fingerprint = _body(text, "internal static string? Fingerprint(") + _body(text, "internal static string? PcbFingerprintText(")
    assert '"eViolationObject"' in fingerprint and '"eConnectionObject"' in fingerprint
    assert "ReadOnlyFlagsCore.WithoutDerivedExtent(PcbBoardFinishActions.Fingerprint(board, value))" in fingerprint
    # Same-size edits: text strings, designator/comment, rule descriptors; SchDoc strings and parameter values.
    assert "PcbContent(value)" in fingerprint and "SchContent(path)" in fingerprint
    pcb = _body(text, "private static string PcbContent(")
    for getter in ("text.GetState_Text()", "GetState_Comment(component)", "rule.GetState_DescriptorString()", "rule.GetState_Scope1Expression()"):
        assert getter in pcb
    assert "parameter.GetState_Name()" in text and "SchIterator_Create(component)" in text


def test_guarded_inspections_restore_a_flag_only_change():
    verify = _body(_text("ReadOnlyDocumentGuard.cs"), "internal JsonNode Verify()")
    restore = verify.index("ReadOnlyJobFlags.TryRestore(document, path, HashBefore, after, fingerprintBefore, out var restoreRefusal)")
    assert verify.index("!InitiallyModified && modifiedAfter") < restore < verify.index("ReadOnlyGuardCore.Evaluate(")


def test_missing_input_file_is_a_404_not_a_native_failure():
    text = _text("ManagedActions.cs")
    missing = _body(text, "internal static ApiException? MissingFile(")
    assert 'new ApiException(404, "FILE_NOT_FOUND", current.Message, new { path }, error)' in missing  # original kept as inner
    assert "ReadOnlyFlagsCore.MissingIsDeclared(read, path, ReadOnlyFlagsCore.DeclaredPaths(parameters))" in missing
    assert "Mutating: false" in missing
    assert "when (outermost && MissingFile(error, action, parameters) is { } missing)" in _body(text, "internal static object Execute(")
    for source in (PLUGIN / "MainThreadDispatcher.cs", PLUGIN.parent / "Etch.Worker/WorkerApiModels.cs"):
        assert "Exception? inner = null) : Exception(message, inner)" in source.read_text(encoding="utf-8")


def test_worker_compiles_the_new_source():
    assert 'Include="..\\Etch.Plugin\\ReadOnlyJobFlags.cs"' in WORKER.read_text(encoding="utf-8")


def test_missing_input_file_is_a_404_inside_bulk_items_and_design_state_scopes():
    # Nested calls (bulk.execute items) and per-scope failures of design.state.inspect used to say
    # ALTIUM_OPERATION_FAILED for a declared missing file; they share the outermost call's 404 mapping now.
    bulk = _text("ManagedActions.cs")
    assert "MissingFile(ex, action, itemParams) is { } missingFile" in bulk
    assert "new ApiError(missingFile.Code, missingFile.Message, missingFile.Details)" in bulk
    state = _text("DesignStateActions.cs")
    assert 'ManagedActions.MissingFile(ex, "design.state.inspect", parameters) is { } missingFile' in state
    assert "(missingFile.Code, missingFile.Message)" in state


def test_success_reply_names_a_restored_refresh_only_flag():
    """BATCH-FIX10 (A): a cleared refresh-only flag is visible in the success reply (read_only_restored), not inferred."""
    verify = _body(_text("ReadOnlyDocumentGuard.cs"), "internal JsonNode Verify()")
    restore = verify.index("ReadOnlyJobFlags.TryRestore(document, path, HashBefore, after, fingerprintBefore, out var restoreRefusal)")
    assert restore < verify.index("ReadOnlyJobFlags.NoteGuardRestored(path)") < verify.index("ReadOnlyGuardCore.Evaluate(")
    flags = _text("ReadOnlyJobFlags.cs")
    assert 'internal const string RestoredKey = "read_only_restored";' in flags
    attach = _body(flags, "internal static object Attach(")
    assert "ReadOnlyFlagsCore.RestoredPaths(guardRestored, report)" in attach
    assert "node[RestoredKey]" in attach
    execute = _body(_text("ManagedActions.cs"), "internal static object Execute(")
    # Reset when the outermost action starts, collected once it ends (nested calls add to the same list).
    reset = execute.index("ReadOnlyJobFlags.ResetGuardRestored()")
    take = execute.index("guardRestored = ReadOnlyJobFlags.TakeGuardRestored()")
    assert reset < execute.index("PlanHandles.Run(") < execute.index("finally") < take
    core = (PLUGIN.parent / "Etch.ProviderData/ReadOnlyFlagsCore.cs").read_text(encoding="utf-8")
    body = _body(core, "public static IReadOnlyList<string> RestoredPaths(")
    assert '"restored"' in body and "StringComparer.OrdinalIgnoreCase" in body
