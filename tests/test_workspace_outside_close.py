"""OUTSIDE-ROOT-NO-CLOSE: projects outside the granted work roots are listed by workspace.inspect as opaque handles
(outside:<n>-<salted hash>, never a path or file name) and workspace.close_project closes one by that handle without
saving it and without naming its path in the result, an error or the lifecycle receipt."""

from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

from test_output_folders import CLI, needs_cli

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
WORKSPACE = SRC / "Etch.Plugin/WorkspaceActions.cs"
LIFECYCLE = SRC / "Etch.Plugin/DocumentLifecycle.cs"
HANDLE = re.compile(r"^outside:\d{1,4}-[0-9a-f]{16}$")
PRIVATE = r"D:\CAD\Owner\Secret\Board.PrjPcb"


def _cli(*args: str) -> dict:
    return json.loads(subprocess.run(["dotnet", str(CLI), *args], capture_output=True, text=True, check=True).stdout)


def _handle(path: str, salt: str = "00" * 32, ordinal: int = 1) -> str:
    return _cli("outside-project-handle", "--path", path, "--salt-hex", salt, "--ordinal", str(ordinal))["handle"]


@needs_cli
def test_handle_is_opaque_and_salted():
    handle = _handle(PRIVATE)
    assert HANDLE.match(handle), handle
    lowered = handle.lower()
    assert not any(part.lower() in lowered for part in ("cad", "owner", "secret", "board", "prjpcb"))
    assert _handle(PRIVATE.upper()) == handle  # Windows paths compare case-insensitively
    assert _handle(PRIVATE, salt="11" * 32) != handle
    assert _handle(r"D:\CAD\Owner\Other.PrjPcb") != handle
    assert _handle(PRIVATE, ordinal=2).split("-")[1] == handle.split("-")[1]


@needs_cli
def test_handle_parse_accepts_only_the_handle_shape():
    good = _handle(PRIVATE)
    parsed = _cli("outside-project-handle-parse", "--handle", good, "--handle", PRIVATE, "--handle", "outside:1-XYZ",
                  "--handle", "outside:1-" + "a" * 15, "--handle", "")["parsed"]
    assert parsed[good] == good.split("-")[1]
    assert parsed[PRIVATE] is None and parsed["outside:1-XYZ"] is None and parsed["outside:1-" + "a" * 15] is None
    assert parsed[""] is None


def _body(start: str, end: str) -> str:
    source = WORKSPACE.read_text()
    first = source.index(start)
    return source[first:source.index(end, first)]


def test_inspect_lists_outside_projects_as_handles_only():
    body = _body("internal static object Inspect()", "private sealed record CompileSourceGuard")
    assert "outside_work_root_projects = outsideHandles" in body
    assert re.search(r"outsideHandles\.Add\(new \{ handle = OutsideProjectHandle\.Of\(outsideWorkRoot, project\.DM_ProjectFullPath\(\), OutsideHandleSalt\) \}\)", body)
    assert "DM_ProjectFileName" not in body.split("outsideHandles.Add", 1)[1].split("continue;", 1)[0]


def test_close_project_by_handle_never_saves_or_names_the_path():
    body = _body("internal static object CloseProject(IClient? client, JsonElement parameters)", "internal static object CloseProject(JsonElement parameters)")
    assert '"project_path", "project_handle"' in body
    assert "CloseOutsideProject(client, handle)" in body
    outside = _body("private static object CloseOutsideProject(", "/// <summary>Internal callers")
    assert "OutsideProjectHandle.TryParse(" in outside
    assert "!EtchPaths.IsInWorkRoot(" in outside
    assert "workspace.DM_CloseProject(" in outside
    assert "released_resource_hashes" in outside
    # The open project document is released too (it is not a logical document).
    assert "if (projectDocument is not null)\n            members.Add(target);" in outside
    assert "Save" not in outside.replace("UNSAVED_DOCUMENT_CHANGES", "")
    # No path (project, member or file name) leaves the handle route.
    for leak in ("project_path =", "document_paths", "modified,", "DM_ProjectFileName", "ApiException(422, \"PROJECT_CLOSE_FAILED\", path"):
        assert leak not in outside, leak


def test_lifecycle_accepts_released_resource_hashes():
    source = LIFECYCLE.read_text()
    assert 'actual?["released_resource_hashes"]' in source
    assert "resourceActuals.ReleasedHashes.Contains(initial.ResourceHash)" in source
    # The worker computes the same hash the host lifecycle does (content SHA-256, else the transient-document hash).
    host = source[source.index("private static string ResourceHash(string path, string kind)"):]
    host = host[:host.index("private static bool IsFileBackedPath")]
    assert 'Encoding.UTF8.GetBytes("transient-document\\n" + kind.ToLowerInvariant())' in host
    handle = (SRC / "Etch.ProviderData/OutsideProjectHandle.cs").read_text()
    assert 'Encoding.UTF8.GetBytes("transient-document\\n" + kind.ToLowerInvariant())' in handle
    assert '"sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()' in handle
    assert "OutsideProjectHandle.ReleaseHash(member," in WORKSPACE.read_text()


def test_capability_declares_project_handle():
    caps = (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    assert """'workspace.close_project': _d('write-host', {"project_path": "design-doc", "project_handle": "handle"}),""" in caps


@needs_cli
def test_receipt_path_hides_documents_outside_the_work_roots():
    # RECEIPT-OUTSIDE-PATHS: lifecycle receipts (advisory.leases) keep paths inside the work roots and write only a
    # salted hash for anything else (owner files may be open next to the job).
    root = r"C:\Etch\work"
    inside = root + r"\proj\Board.PcbDoc"
    got = _cli("outside-receipt-path", "--root", root, "--salt-hex", "00" * 32,
               "--path", inside, "--path", PRIVATE, "--path", r"C:\Etch\workshop\X.SchDoc", "--path", "")["paths"]
    assert got[inside] == inside
    assert got[PRIVATE] == "outside:" + _handle(PRIVATE).split("-")[1]
    for value in (got[PRIVATE], got[r"C:\Etch\workshop\X.SchDoc"], got[""]):
        assert re.match(r"^outside:[0-9a-f]{16}$", value), value


def test_receipt_advisory_leases_write_receipt_paths():
    source = LIFECYCLE.read_text()
    assert '{ "path", value.State.Path }' not in source
    assert '{ "path", OutsideProjectHandle.ReceiptPath(value.State.Path, null, ReceiptSalt) }' in source
    assert "RandomNumberGenerator.GetBytes(32)" in source


def test_close_by_handle_is_documented_as_outside_the_work_root_only():
    """BATCH-FIX9 (B): project_handle closes only a project outside the work root; a project inside it has no handle
    and is closed by its path. Docs and the PROJECT_HANDLE_NOT_FOUND hint say so."""
    workspace = (ROOT / "native/managed-plugin/src/Etch.Plugin/WorkspaceActions.cs").read_text(encoding="utf-8")
    hint = workspace[workspace.index('"PROJECT_HANDLE_NOT_FOUND"'):]
    hint = hint[:hint.index("\n")]
    assert "inside the work root" in hint and "project (its path)" in hint
    api = (ROOT / "docs/MANAGED-API.md").read_text(encoding="utf-8")
    entry = api[api.index("- `workspace.close_project`: closes"):]
    entry = entry[:entry.index("\n- ")]
    assert "only for a project outside the work root" in " ".join(entry.split())
