"""LOADMOD1 (DIRTYFIXLIVE13 + DF6SMOKE1): a job that opens a CLOSED project member itself records that open
(OpenedModifiedDocuments.Open), so Altium's load-time modified flag is a job-opened load flag, not operator changes:
a read-only job closes it unsaved (SCH-REFRESH-TITLE rule), a write job does not refuse UNSAVED_DOCUMENT_CHANGES for it.
A document the user had open and modified keeps the refusal. Part B: a hash-mismatch held-release ledger entry is
dropped when close_project closes its project and after a successful saving write to that sheet."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
CORE = ROOT / "native/managed-plugin/src/Etch.ProviderData/LifecycleRecovery.cs"
RAW_SCH = re.compile(r'IClientHelper\.GetDocumentByPath\(client, ([\w.]+)\) \?\? IClientHelper\.OpenDocument\(client, "SCH", \1\)')


def _src(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def _method(text: str, signature: str) -> str:
    start = text.index(signature)
    end = re.compile(r"\n    (internal|private|public) ").search(text, start + len(signature))
    return text[start:end.start() if end else len(text)]


def test_schematic_inspect_records_its_open():
    body = _method(_src("SchematicActions.cs"), "static object Inspect(")
    assert 'OpenedModifiedDocuments.Open(client, "SCH", path)' in body
    assert not RAW_SCH.search(body)


def test_schematic_pin_frame_probe_records_its_open():
    text = _src("SchematicActions.cs")
    head = text[: text.index("static object Inspect(")]
    assert not RAW_SCH.search(head)


def test_sheets_inspect_has_no_raw_sch_open():
    body = _method(_src("SchematicDocumentActions.cs"), "static object SheetsInspect(")
    assert "IClientHelper.OpenDocument(client, \"SCH\"" not in body


def test_component_links_open_is_recorded():
    text = _src("SchematicComponentLinkActions.cs")
    opener = text[text.index("private static IServerDocument Open("):]
    opener = opener[: opener.index("\n")]
    assert 'OpenedModifiedDocuments.Open(client, "SCH", path)' in opener


def test_component_links_apply_ignores_its_own_load_flag_only():
    body = _method(_src("SchematicComponentLinkActions.cs"), "static object Apply(")
    assert "preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path)" in body
    # the rollback's prior state is captured before the internal plan opens the sheet
    assert body.index("PriorDocumentState.Capture(client, path)") < body.index("Plan(client,")


def test_opened_by_this_job_is_scoped_to_the_record():
    text = _src("ReadOnlyDocumentGuard.cs")
    assert re.search(r"internal static bool OpenedByThisJob\(string path\) =>\s*depth > 0 && entries is not null && entries\.ContainsKey\(Path\.GetFullPath\(path\)\)", text)


def test_no_unrecorded_sch_open_of_an_unopened_document_left():
    hits = [f"{path.name}:{text[:m.start()].count(chr(10)) + 1}" for path in sorted(PLUGIN.glob("*.cs"))
            for text in [path.read_text(encoding="utf-8")] for m in RAW_SCH.finditer(text)
            if "deliberately unrecorded (LOADMOD1)" not in text[m.start():text.find(chr(10), m.start())]]
    assert hits == []


def test_every_preexisting_modified_refusal_exempts_job_opened_documents():
    # LibraryStateActions: library observe (SchLib/PcbLib via OpenDocumentByPath), no project member load flag
    for path in sorted(p for p in PLUGIN.glob("*.cs") if p.name != "LibraryStateActions.cs"):
        text = path.read_text(encoding="utf-8")
        for m in re.finditer(r"preexisting is not null && preexisting\.GetModified\(\)(.{0,60})", text):
            assert m.group(1).startswith(" && !OpenedModifiedDocuments.OpenedByThisJob("), f"{path.name}: {m.group(0)}"


def test_core_drop_rules():
    core = CORE.read_text(encoding="utf-8")
    assert 'public const string DroppedProjectClosed = "dropped-project-closed";' in core
    assert 'public const string DroppedSavedByWrite = "dropped-saved-by-write";' in core
    rule = _method(core, "public static bool MismatchDropOnWrite(")
    for token in ("succeeded", "mutating == true", "shaNow", "shaAtPreflight", "modifiedNow != true"):
        assert token in rule


def test_walk_collects_hash_mismatch_entries():
    body = _method(_src("WorkspaceActions.cs"), "static HeldReleaseWalk ConsumeHeldReleases(")
    assert 'if (reason == "hash-mismatch")' in body and "mismatched.Add(" in body
    assert body.count("{ Mismatched = mismatched }") >= 2


def test_close_project_drops_mismatch_entries_after_close():
    text = _src("WorkspaceActions.cs")
    close = text.index("workspace.DM_CloseProject(path);")
    drop = text.index("LifecycleRecovery.MismatchDropOnClose(", close)
    reply = text.index("held_release = heldRelease.Reply()", close)
    assert drop < reply
    assert "LifecycleRecovery.DroppedProjectClosed" in text[drop:reply]
    assert "HeldReleaseLedger.Shared.Remove(stale.Path" in text[drop:reply]


def test_saving_write_drops_mismatch_entries():
    text = _src("DocumentLifecycle.cs")
    finish = _method(text, "internal void Finish(")
    assert "DropSavedMismatches(actionOutcome);" in finish
    helper = _method(text, "private void DropSavedMismatches(")
    for token in ("LifecycleRecovery.MismatchDropOnWrite(", "LifecycleRecovery.DroppedSavedByWrite",
                  "HeldReleaseLedger.Shared.Remove(", "_job.HeldRelease = _heldWalk.Reply()"):
        assert token in helper
    assert "HeldWalk = heldRelease" in _method(text, "internal static DocumentLifecycleSession Begin(")
