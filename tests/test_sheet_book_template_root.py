"""schematic.sheet_book template resolution: the sheet book's blank SchDoc template (plan `template_path` and the
CreateBlankSchDoc copy at apply) goes through the same resolver as project.scaffold, not a copy of it. A relative name
resolves under etch's template root (C:\\Etch\\templates), never the Altium process working folder; it may not leave
that root; drive- or root-relative paths are refused; a path outside the allowed roots is refused at plan."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SCAFFOLD = (PLUGIN / "ProjectScaffoldActions.cs").read_text()
BOOK = (PLUGIN / "SheetDrawingBookActions.cs").read_text()


def _method(source: str, signature: str) -> str:
    start = source.index(signature)
    following = re.search(r"\n    (?:internal|private|public) ", source[start + 1:])
    return source[start:start + 1 + following.start()] if following else source[start:]


def test_scaffold_has_one_string_resolver_and_the_document_form_delegates_to_it():
    resolver = _method(SCAFFOLD, "internal static string? ResolveTemplate(string? value)")
    assert "Path.Combine(root, value" in resolver and "StartsWith(root + Path.DirectorySeparatorChar" in resolver
    assert "Path.IsPathRooted(value)" in resolver and "ServerConfig.Load().RequireAllowedPath(candidate)" in resolver
    document_form = _method(SCAFFOLD, "internal static string? ResolveTemplate(JsonElement document)")
    assert 'ResolveTemplate(JsonFields.String(document, "template"))' in document_form
    # One resolver, no copy: the path rules exist once across both action files.
    assert SCAFFOLD.count("Path.IsPathFullyQualified(") == 1
    assert "Path.IsPathFullyQualified(" not in BOOK and "TemplateRoot" not in BOOK


def test_create_blank_schdoc_resolves_its_template_instead_of_taking_it_raw():
    create = _method(SCAFFOLD, "internal static void CreateBlankSchDoc(")
    assert "ResolveTemplate(templatePath)" in create
    assert "RequireAllowedPath(templatePath)" not in create
    # The template is resolved before anything is leased, created or copied.
    resolved = create.index("ResolveTemplate(templatePath)")
    assert resolved < create.index("LeaseDocumentPaths") < create.index("File.Copy(template, output, false)")


def test_sheet_book_plan_resolves_template_path_through_the_scaffold_resolver():
    plan = _method(BOOK, "internal static object Plan(")
    assert "ProjectScaffoldActions.ResolveTemplate(template)" in plan
    assert "Allowed(template)" not in plan
    # The resolved full path is what the plan stores, hashes and apply later copies.
    assert 'book["template_path"] = templatePath;' in plan
    resolved = plan.index("ProjectScaffoldActions.ResolveTemplate(template)")
    assert resolved < plan.index("HashFile(templatePath)") < plan.index("TemplateBlockers(templatePath)")


def test_changelog_names_the_sheet_book_fix():
    changelog = (ROOT / "CHANGELOG.md").read_text()
    unreleased = changelog[changelog.index("## Unreleased"):changelog.index("\n## ", changelog.index("## Unreleased") + 5)]
    assert "schematic.sheet_book" in unreleased and "C:\\Etch\\templates" in unreleased
