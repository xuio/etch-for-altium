"""change_set.apply ends its write: after the reopen readback it clears Altium's reopen flag (file hash unchanged) and
closes documents it opened, keeping documents that were open before; multiboard.inspect closes the dependency documents
its MbsDoc open pulled in (unmodified) or leases them to the job lifecycle."""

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


def test_change_set_apply_ends_each_document_after_the_readback():
    text = (PLUGIN / "ChangeSetActions.cs").read_text(encoding="utf-8")
    apply = _body(text, "internal static object Apply(")
    assert apply.index("CHANGE_SET_REOPEN_HASH_MISMATCH") < apply.index("EndDocument(client, resource, committedHashes[resource.path])")
    assert "documents = documentStates" in apply
    end = _body(text, "private static object EndDocument(")
    # The flag is cleared only while the file on disk is the committed one; nothing is saved here.
    assert end.index("HashFile(resource.path).Equals(committedHash") < end.index("SetModified(false)")
    assert "DoSafeFileSave" not in end
    assert "ChangeSetEndCore.State(resource.open," in end and "Close(client, resource.path)" in end
    assert "document is not null));" in _body(text, "private static Resource[] ReadResources(")


def test_multiboard_inspect_closes_what_it_opened():
    text = (PLUGIN / "MultiBoardActions.cs").read_text(encoding="utf-8")
    inspect = _body(text, "internal static object Inspect(")
    assert inspect.index("WorkActions.OpenDocumentPaths(client)") < inspect.index("Open(client, path)")
    assert 'node["dependencies"] = CloseOpenedDependencies(client, path, openBefore);' in inspect
    close = _body(text, "private static JsonObject CloseOpenedDependencies(")
    assert "!openBefore.Contains(value)" in close and "!document.GetModified()" in close
    assert "AutomationModule.LeaseDocumentPaths" in close
