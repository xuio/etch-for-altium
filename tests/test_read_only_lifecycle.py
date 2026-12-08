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


def _covers(action: str, mutating: bool) -> bool:
    """Python mirror of ReadOnlyJobFlags.Covers."""
    return not mutating and not action.startswith("workspace.") and action != "design.show"


def test_covers_rule_matches_the_csharp_source():
    text = _text("ReadOnlyJobFlags.cs")
    covers = text[text.index("internal static bool Covers("):text.index("internal static ReadOnlyJobFlags? Begin(")]
    assert "Mutating: false" in covers
    assert 'StartsWith("workspace.", StringComparison.Ordinal)' in covers and 'action != "design.show"' in covers


def test_every_read_action_is_covered_except_workspace_lifecycle_actions():
    catalogue = _catalogue()
    assert len(catalogue) > 300
    reads = [name for name, mutating in catalogue if not mutating]
    exempt = [name for name in reads if not _covers(name, False)]
    assert all(name.startswith("workspace.") or name == "design.show" for name in exempt)
    covered = [name for name in reads if _covers(name, False)]
    for name in ("pcb.connectivity.inspect", "multiboard.inspect", "design.variant.query", "design.draftsman.query"):
        assert name in covered
    assert not any(_covers(name, True) for name, mutating in catalogue if mutating)


def test_execute_wraps_the_outermost_dispatch_and_attaches_the_report():
    execute = _body(_text("ManagedActions.cs"), "internal static object Execute(")
    begin = execute.index("ReadOnlyJobFlags.Begin(client, action, parameters)")
    dispatch = execute.index("Dispatch(client, action, parameters)")
    finish = execute.index("readOnlyFlags?.Finish()")
    assert begin < dispatch < finish
    assert "outermost ? ReadOnlyJobFlags.Begin" in execute
    # Finish runs in the finally block: a failed read still restores what it may.
    assert execute.index("finally", dispatch) < finish
    assert "ReadOnlyJobFlags.Attach(result, readOnlyReport)" in execute


def test_flag_is_cleared_only_with_unchanged_file_and_fingerprint_and_never_saved():
    text = _text("ReadOnlyJobFlags.cs")
    refusal = _body(text, "internal static string? Refusal(")
    for reason in ("file-unreadable", "file-hash-changed", "in-memory-unverifiable", "in-memory-changed"):
        assert f'"{reason}"' in refusal
    finish = _body(text, "internal JsonObject? Finish()")
    assert finish.index("Refusal(") < finish.index("SetModified(false)")
    assert "DoSafeFileSave" not in text and "SetModified(true)" not in text
    restore = _body(text, "internal static bool TryRestore(")
    assert restore.index("Refusal(") < restore.index("SetModified(false)")
    begin = _body(text, "internal static ReadOnlyJobFlags? Begin(")
    assert "document.GetModified()" in begin  # only documents that were clean when the read began
    fingerprint = _body(text, "internal static string? Fingerprint(")
    assert '"eViolationObject"' in fingerprint and '"eConnectionObject"' in fingerprint


def test_guarded_inspections_restore_a_flag_only_change():
    verify = _body(_text("ReadOnlyDocumentGuard.cs"), "internal JsonNode Verify()")
    restore = verify.index("ReadOnlyJobFlags.TryRestore(document, path, HashBefore, after, fingerprintBefore)")
    assert verify.index("!InitiallyModified && modifiedAfter") < restore < verify.index("ReadOnlyGuardCore.Evaluate(")


def test_missing_input_file_is_a_404_not_a_native_failure():
    text = _text("ManagedActions.cs")
    missing = _body(text, "internal static ApiException? MissingFile(")
    assert 'new ApiException(404, "FILE_NOT_FOUND"' in missing
    assert "FileNotFoundException" in missing and "DirectoryNotFoundException" in missing and "InnerException" in missing
    assert "when (outermost && MissingFile(error) is { } missing)" in _body(text, "internal static object Execute(")


def test_worker_compiles_the_new_source():
    assert 'Include="..\\Etch.Plugin\\ReadOnlyJobFlags.cs"' in WORKER.read_text(encoding="utf-8")
