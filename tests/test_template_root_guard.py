"""Template paths at runtime (ProviderDataCli, Windows path semantics): the host's declared-path guard leaves the sheet
book's ``template_path`` to the action, whose resolver (Etch.ProviderData.TemplatePathCore, shared with
project.scaffold) resolves a relative name under etch's built-in READ-ONLY template root C:\\Etch\\templates, refuses
".." escapes, drive- or root-relative forms and full paths outside the allowed roots with
SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS, and accepts the template root for reads even though it is no allowed root."""
from __future__ import annotations

import json
import os
import subprocess
from pathlib import Path

import pytest

from providerdata_cli import ensure_cli, run_json

ROOT = Path(__file__).resolve().parents[1]
TEMPLATES = "C:\\Etch\\templates"
WORK = "C:\\Etch\\instances\\par2\\work\\"
BOOK = {"plan_path": WORK + "c\\book-plan.json", "target_path": WORK + "c\\bk\\Top.SchDoc",
        "project_path": WORK + "c\\bk\\V2.PrjPcb", "library_path": WORK + "c\\absent.SchLib"}


def _guard(tmp_path: Path, params: dict, action: str, walk: str = "lease") -> dict:
    source = tmp_path / "params.json"
    source.write_text(json.dumps(params))
    done = subprocess.run(["dotnet", str(ensure_cli()), "declared-path-guard", "--params", str(source),
                           "--root", WORK, "--action", action, "--walk", walk],
                          check=True, capture_output=True, text=True, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"})
    return json.loads(done.stdout)


def _resolve(*values: str) -> list[dict]:
    return run_json("template-resolve", {"template_root": TEMPLATES, "allowed_roots": [WORK], "values": list(values)})["results"]


@pytest.mark.parametrize("action", ["schematic.sheet_book.plan", "schematic.sheet_book.apply"])
@pytest.mark.parametrize("template", ["blank.SchDoc", "..\\x.SchDoc", "C:\\Windows\\x.SchDoc", "C:x.SchDoc"])
def test_guard_leaves_the_sheet_book_template_to_the_action(tmp_path, action, template):
    # Live SCAFFOLD-LIVE b1/b3: the guard resolved "blank.SchDoc" against C:\WINDOWS\system32 -> PATH_NOT_ALLOWED.
    result = _guard(tmp_path, {**BOOK, "template_path": template}, action)
    assert result == {"paths": [BOOK[key] for key in ("plan_path", "target_path", "project_path", "library_path")]}


def test_guard_still_checks_every_other_sheet_book_path(tmp_path):
    params = {**BOOK, "template_path": "blank.SchDoc", "target_path": "D:\\Elsewhere\\Top.SchDoc"}
    assert _guard(tmp_path, params, "schematic.sheet_book.plan") == {"error": "PATH_NOT_ALLOWED", "path": "D:\\Elsewhere\\Top.SchDoc"}


def test_guard_keeps_template_path_of_other_actions(tmp_path):
    # Only the sheet book's template goes through the template resolver; pcb.initialize keeps the raw allowed-roots check.
    params = {"output_path": WORK + "a\\A.PcbDoc", "template_path": "C:\\Windows\\x.PcbDoc"}
    assert _guard(tmp_path, params, "pcb.initialize") == {"error": "PATH_NOT_ALLOWED", "path": "C:\\Windows\\x.PcbDoc"}


@pytest.mark.parametrize("action", ["schematic.sheet_book.plan", "schematic.sheet_book.apply"])
@pytest.mark.parametrize("template", ["blank.SchDoc", "..\\x.SchDoc", "C:\\Windows\\x.SchDoc", "C:x.SchDoc"])
def test_lifecycle_snapshot_leaves_the_sheet_book_template_to_the_action(tmp_path, action, template):
    # Live SCAFFOLD-FIX fb1/fb3: with the lease guard fixed, the job lifecycle's start snapshot
    # (DocumentLifecycle.DeclaredDocumentPaths, every "*path*" key with a document extension) still resolved
    # template_path raw -> PATH_NOT_ALLOWED C:\WINDOWS\system32\blank.SchDoc.
    result = _guard(tmp_path, {**BOOK, "template_path": template}, action, "lifecycle")
    assert result == {"paths": [BOOK[key] for key in ("target_path", "project_path", "library_path")]}


def test_lifecycle_snapshot_still_checks_other_documents_and_other_actions(tmp_path):
    params = {**BOOK, "template_path": "blank.SchDoc", "target_path": "D:\\Elsewhere\\Top.SchDoc"}
    assert _guard(tmp_path, params, "schematic.sheet_book.plan", "lifecycle") == {
        "error": "PATH_NOT_ALLOWED", "path": "D:\\Elsewhere\\Top.SchDoc"}
    params = {"output_path": WORK + "a\\A.PcbDoc", "template_path": "C:\\Windows\\x.PcbDoc"}
    assert _guard(tmp_path, params, "pcb.initialize", "lifecycle") == {"error": "PATH_NOT_ALLOWED", "path": "C:\\Windows\\x.PcbDoc"}


def test_host_lifecycle_walk_passes_the_action():
    # Both host callers of the start-snapshot walk hand over the job's action, so LeftToAction applies.
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert "DeclaredPathKeys.LifecycleDocumentPaths(value, action, null" in source
    assert "DeclaredDocumentPaths(job.Params, job.Action)" in source
    dispatcher = (ROOT / "native/managed-plugin/src/Etch.Plugin/MainThreadDispatcher.cs").read_text(encoding="utf-8")
    assert "DocumentHandoff.Paths(job.Params, job.Action)" in dispatcher


def test_relative_name_resolves_under_the_read_only_template_root():
    assert _resolve("blank.SchDoc", "sub/blank.SchDoc", TEMPLATES + "\\blank.SchDoc") == [
        {"resolved": TEMPLATES + "\\blank.SchDoc", "template_root": True},
        {"resolved": TEMPLATES + "\\sub\\blank.SchDoc", "template_root": True},
        {"resolved": TEMPLATES + "\\blank.SchDoc", "template_root": True},
    ]


def test_full_path_inside_an_allowed_root_is_kept():
    assert _resolve(WORK + "c\\gen\\Sheet1.SchDoc") == [{"resolved": WORK + "c\\gen\\Sheet1.SchDoc", "template_root": False}]


@pytest.mark.parametrize("value, resolved", [
    ("..\\x.SchDoc", "C:\\Etch\\x.SchDoc"),
    ("C:\\Windows\\x.SchDoc", "C:\\Windows\\x.SchDoc"),
    ("C:\\Etch\\templates\\..\\x.SchDoc", "C:\\Etch\\x.SchDoc"),
    ("C:\\Etch\\templates2\\x.SchDoc", "C:\\Etch\\templates2\\x.SchDoc"),
    ("C:x.SchDoc", None),
    ("\\x.SchDoc", None),
    ("\\\\?\\C:\\Etch\\templates\\x.SchDoc", None),
])
def test_outside_forms_are_refused_with_the_scaffold_code(value, resolved):
    [result] = _resolve(value)
    assert result["code"] == "SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS" and result.get("resolved") == resolved, result


def test_empty_template_is_none():
    assert _resolve("", "  ") == [{"resolved": None}, {"resolved": None}]


def test_plugin_resolver_uses_the_core_and_skips_allowed_roots_only_for_the_template_root():
    scaffold = (ROOT / "native/managed-plugin/src/Etch.Plugin/ProjectScaffoldActions.cs").read_text()
    start = scaffold.index("internal static string? ResolveTemplate(string? value)")
    resolver = scaffold[start:scaffold.index("internal static string? ResolveTemplate(JsonElement document)")]
    assert "TemplatePathCore.Resolve(value, TemplateRoot" in resolver
    assert "RequireAllowedPath" in resolver and "Path.IsPathFullyQualified" not in resolver
