"""HARNESS-DUPKEY: a native (non-etch) exception keeps its type through the reloadable-worker boundary, and Altium's
"An item with the same key has already been added" from OpenNewDocument (a stale entry in Altium's own open-document
list, cleared only by an instance restart) is a 409 with a restart hint instead of a bare 500."""
from __future__ import annotations

from pathlib import Path

from etch_for_altium import etch_errors

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
HOST = (PLUGIN / "ReloadableWorkerHost.cs").read_text(encoding="utf-8")
SCAFFOLD = (PLUGIN / "ProjectScaffoldActions.cs").read_text(encoding="utf-8")


def _decode() -> str:
    start = HOST.index("private static object Decode(object? raw, string action)")
    return HOST[start:HOST.index("private static ActionCapability[] ParseCapabilities(", start)]


def _create_native() -> str:
    return SCAFFOLD[SCAFFOLD.index("internal static void CreateNativeDocument("):SCAFFOLD.index("internal static string TemplateRoot =>")]


def test_decode_keeps_the_worker_exception_type_for_native_exceptions():
    decode = _decode()
    assert 'error.TryGetProperty("exception_type"' in decode
    assert "WithExceptionType(details" in decode
    helper = HOST[HOST.index("private static object? WithExceptionType("):]
    helper = helper[:helper.index("\n    }\n") + 6]
    # etch's own ApiException is already typed by its code; only foreign exceptions get the extra field
    assert '"Etch.Plugin.ApiException"' in helper
    assert 'merged.TryAdd("exception_type", exceptionType)' in helper
    assert "detailsValue.Clone()" in decode and "throw new ApiException(status, code, message, details);" in decode


def test_open_new_document_same_key_is_a_409_with_a_restart_hint():
    helper = _create_native()
    call = helper.index("IClientHelper.OpenNewDocument(client, kind,")
    catch = helper.index("catch (ArgumentException error) when (error.Message.Contains(\"same key\"")
    assert call < catch < helper.index("DoSafeChangeFileNameAndSave(path")
    mapped = helper[catch:helper.index("});", helper.index("throw new ApiException(409", catch))]
    assert '"ALTIUM_DOCUMENT_LIST_STALE"' in mapped
    assert "restart" in mapped and "exception_type = error.GetType().FullName" in mapped
    # a null result is still a create failure, not a stale list
    assert '?? throw new ApiException(422, "NATIVE_DOCUMENT_CREATE_FAILED"' in helper


def test_stale_document_list_code_is_registered_without_a_retry():
    entry = etch_errors.resolve("ALTIUM_DOCUMENT_LIST_STALE")
    assert entry is not None
    retryable, kind, reason = entry
    assert retryable is False and kind is None and "restart" in reason
    assert "`ALTIUM_DOCUMENT_LIST_STALE`" in (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")


def test_stale_document_list_hint_says_restart_not_hash():
    text = etch_errors.hint({"code": "ALTIUM_DOCUMENT_LIST_STALE", "message": "x"}, name="harness.document.create")
    assert text is not None and "restart" in text and "hash" not in text
    assert "hash" in etch_errors.hint({"code": "NATIVE_STATE_STALE"})   # real hash refusals keep their hint
