"""change_set.apply ends every resource outside the rollback try (a failing end never undoes a committed write) and,
after a rollback, reopens what the user had open; multiboard.inspect closes the documents its MbsDoc open pulled in,
also when the read fails. Decisions: ChangeSetEndCore (behaviour in test_read_flags_core.py)."""

from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    depth = 0
    for index in range(text.index("{", start), len(text)):
        depth += {"{": 1, "}": -1}.get(text[index], 0)
        if depth == 0:
            return text[start:index + 1]
    raise AssertionError(signature)


def test_end_step_runs_after_the_rollback_try_and_after_a_rollback():
    apply = _body((PLUGIN / "ChangeSetActions.cs").read_text(encoding="utf-8"), "internal static object Apply(")
    catch = apply.index("catch (Exception applyError)")
    success_end = apply.index("EndResource(client, resource, committedHashes[resource.path], rolledBack: false)")
    rollback_end = apply.index("EndResource(client, resource, resource.sha256, rolledBack: true)")
    assert catch < rollback_end < success_end  # success end is after the whole try/catch
    assert apply.index("File.Copy(backup, resource.path, true)") < rollback_end
    assert apply.count("documents = rolledBackStates") == 2  # both rollback errors report end states
    assert "ChangeSetEndCore.KeepOpenThroughVerify(resource.open, resource.kind)" in apply
    assert "ChangeSetEndCore.NativeReadback(resource.kind)" in apply


def test_end_resource_never_throws_and_reports_its_state():
    text = (PLUGIN / "ChangeSetActions.cs").read_text(encoding="utf-8")
    end = _body(text, "private static object EndResource(")
    assert "ChangeSetEndCore.Decide(resource.open, resource.kind, rolledBack)" in end
    assert "catch (Exception error)" in end and "throw" not in end
    # The reported state names the failing step: reopen, close, or end (hash / flag); not reopen-failed by default.
    assert "var step = ChangeSetEndCore.EndFailed;" in end and "EndReport(resource, step, flagCleared, error.Message)" in end
    assert end.index("step = ChangeSetEndCore.ReopenFailed;") < end.index("IClientHelper.OpenDocument(")
    assert end.index("step = ChangeSetEndCore.CloseFailed;") < end.index("Close(client, resource.path)")
    # Flag clears only when the file still has the expected hash (FileSha256.Matches: case-insensitive, prefix-aware).
    assert end.index("FileSha256.Matches(expectedHash, HashFile(resource.path))") < end.index("SetModified(false)")
    assert "DoSafeFileSave" not in end
    assert 'throw new ApiException(400, "DUPLICATE_RESOURCE_PATH", path)' in _body(text, "private static Resource[] ReadResources(")


def test_multiboard_inspect_closes_what_it_opened_also_on_failure():
    text = (PLUGIN / "MultiBoardActions.cs").read_text(encoding="utf-8")
    inspect = _body(text, "internal static object Inspect(")
    assert inspect.index("WorkActions.OpenDocumentPaths(client)") < inspect.index("try") < inspect.index("Open(client, path)")
    final = inspect[inspect.index("finally"):]
    assert "CloseOpenedDependencies(client, path, openBefore)" in final and "catch (Exception) { }" in final
    close = _body(text, "private static JsonObject CloseOpenedDependencies(")
    assert "!openBefore.Contains(value)" in close and "!document.GetModified()" in close
    assert "catch (ApiException)" not in close and close.count("catch (Exception") == 2


def test_schematic_fingerprint_reads_ports_by_name_and_notes_as_text_frames():
    text = (PLUGIN / "ReadOnlyJobFlags.cs").read_text(encoding="utf-8")
    assert 'AltiumCast.Sch<SCH.ISch_Port>(value, "ePort")' in text and "port.GetState_Name()" in text
    kinds = (PLUGIN / "SchTextIdentity.cs").read_text(encoding="utf-8")
    assert "AltiumCast.Sch<SCH.ISch_TextFrame>(value, SchTextIdentity.FrameKinds)" in text
    assert 'FrameKinds = ["eTextFrame", "eNote"]' in kinds and '"ePort", "ePowerObject"' not in text
