"""project.scaffold template resolution: a relative template name resolves against etch's own template root
(C:\\Etch\\templates), never against the Altium process working folder (C:\\WINDOWS\\system32 on the instance, which made
apply roll back). Plan refuses a template outside the allowed roots or missing, so apply never discovers it."""
from __future__ import annotations

import re
from pathlib import Path

from etch_for_altium import etch_errors

ROOT = Path(__file__).resolve().parents[1]
SCAFFOLD = (ROOT / "native/managed-plugin/src/Etch.Plugin/ProjectScaffoldActions.cs").read_text()


def _method(name: str) -> str:
    start = SCAFFOLD.index(f" {name}(")
    following = re.search(r"\n    (?:internal|private|public) ", SCAFFOLD[start:])
    return SCAFFOLD[start:start + following.start()] if following else SCAFFOLD[start:]


def test_relative_template_name_resolves_under_the_template_root_not_the_process_folder():
    assert 'internal static string TemplateRoot => EtchPaths.Sub("templates");' in SCAFFOLD
    resolve = _method("ResolveTemplate")
    # The path rules live in Etch.ProviderData.TemplatePathCore (runtime tests: test_template_root_guard.py): a relative
    # name joins the template root, may not climb out of it, and a drive- or root-relative path is refused.
    assert "TemplatePathCore.Resolve(value, TemplateRoot" in resolve
    core = (ROOT / "native/managed-plugin/src/Etch.ProviderData/TemplatePathCore.cs").read_text()
    assert "OutputFolderCore.FullPath(root, path)" in core and "may not leave the template root" in core
    # The raw value never reaches Path.GetFullPath/RequireAllowedPath on its own (that resolved against system32).
    assert "OptionalTemplate" not in SCAFFOLD
    assert "RequireAllowedPath(value)" not in SCAFFOLD


def test_absolute_template_inside_an_allowed_root_is_kept_as_given():
    resolve = _method("ResolveTemplate")
    # Outside the built-in read-only template root the allowed roots still decide.
    assert "ServerConfig.Load().RequireAllowedPath(candidate)" in resolve


def test_absolute_template_outside_the_allowed_roots_is_refused_at_plan_with_its_own_code():
    resolve = _method("ResolveTemplate")
    assert 'when (error.Code == "PATH_NOT_ALLOWED")' in resolve
    assert 'new ApiException(400, "SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS"' in SCAFFOLD
    planned = _method("PlannedTemplate")
    assert "ResolveTemplate(document)" in planned
    assert '"SCAFFOLD_TEMPLATE_NOT_FOUND"' in planned and "File.Exists(template)" in planned
    plan = _method("Plan")
    # Every document kind resolves its template at plan time and reports the resolved path.
    assert plan.count("template_path = PlannedTemplate(document)") == 3


def test_apply_resolves_every_template_before_it_creates_the_destination():
    apply = _method("Apply")
    pre = apply.index("ResolveTemplate(document)")
    assert pre < apply.index("Directory.CreateDirectory(destination);")
    assert pre < apply.index("try")


def test_new_codes_are_registered_with_a_correct_the_value_reason():
    for code in ("SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS", "SCAFFOLD_TEMPLATE_NOT_FOUND"):
        assert code in etch_errors.CODES, code
        retryable, _kind, _reason = etch_errors.CODES[code]
        assert retryable is False
    doc = (ROOT / "docs/ERROR-CODES.md").read_text()
    assert "SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS" in doc and "SCAFFOLD_TEMPLATE_NOT_FOUND" in doc
