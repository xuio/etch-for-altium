"""SIGNIN-PRE3B: every action that loads PrjMbd child projects natively runs the shared preflight helper
(MultiBoardPreflight: child-missing + OWNER H244 sign-in gate) BEFORE its first native call (static order test)."""

from __future__ import annotations

import re
from pathlib import Path

import pytest

PLUGIN = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"


def _method(file: str, signature: str) -> str:
    text = (PLUGIN / file).read_text(encoding="utf-8")
    start = text.index(signature)
    nxt = re.compile(r"^    (?:internal|private|public) static ", re.M).search(text, start + len(signature))
    return text[start : nxt.start() if nxt else len(text)]


# (file, method signature, preflight call, the first native step it must precede)
CASES = [
    ("MultiBoardSystemActions.cs", "internal static object Erc(", 'MultiBoardPreflight.ForProjectParameter("multiboard.erc.check"', "WorkspaceActions.ResolveProject("),
    ("MultiBoardSystemActions.cs", "internal static object Erc(", "MultiBoardPreflight.ForProject(", "MultiBoardProjectActions.SystemDocument("),
    ("MultiBoardSystemActions.cs", "internal static object Erc(", "MultiBoardPreflight.ForProject(", '"WorkspaceManager:RunERC"'),
    ("MultiBoardSystemActions.cs", "private static SystemStateData SystemState(", "MultiBoardPreflight.ForProjectParameter(action", "WorkspaceActions.ResolveProject("),
    ("MultiBoardSystemActions.cs", "private static SystemStateData SystemState(", "MultiBoardPreflight.ForProject(action", "MultiBoardProjectActions.SystemDocument("),
    ("MultiBoardProjectActions.cs", "internal static object ImportChildren(", 'MultiBoardPreflight.ForProjectParameter("multiboard.import_children"', "WorkspaceActions.ResolveProject("),
    ("MultiBoardProjectActions.cs", "internal static object ImportChildren(", 'MultiBoardPreflight.ForProject("multiboard.import_children"', "SystemDocument("),
    ("MultiBoardActions.cs", "internal static object Inspect(", 'MultiBoardPreflight.ForDocument("multiboard.inspect"', "Open(client, path)"),
    ("MultiBoardActions.cs", "internal static object Apply(", 'MultiBoardPreflight.ForDocument("multiboard.apply"', "Open"),
    ("MultiBoardAssemblyActions.cs", "internal static object Initialize(", 'MultiBoardPreflight.ForDocument("multiboard.assembly.initialize"', "InitializeCore("),
    ("MultiBoardAssemblyActions.cs", "internal static object MatingCandidates(", 'MultiBoardPreflight.ForDocument("multiboard.assembly.mating_candidates"', "client"),
    ("MultiBoardAssemblyActions.cs", "internal static object Inspect(", 'MultiBoardPreflight.ForDocument("multiboard.assembly.inspect"', "client"),
    ("MultiBoardAssemblyActions.cs", "internal static object Validate(", 'MultiBoardPreflight.ForDocument("multiboard.assembly.validate"', "client"),
    ("MultiBoardAssemblyActions.cs", "internal static object Apply(", 'MultiBoardPreflight.ForDocumentParameter("multiboard.assembly.apply"', "client"),
    ("MbaExportActions.cs", "internal static object Export(", 'MultiBoardPreflight.ForDocument("multiboard.assembly.export"', "client"),
]


@pytest.mark.parametrize("file,signature,call,native", CASES, ids=[f"{c[1].split('(')[0].split()[-1]}:{c[3][:24]}" for c in CASES])
def test_preflight_runs_before_the_first_native_step(file: str, signature: str, call: str, native: str) -> None:
    body = _method(file, signature)
    head = body[len(signature):]
    # the native marker is searched after the signature line (the parameter list names `client`)
    head = head[head.index("{") :]
    assert call in head, f"{file}:{signature} does not call {call}"
    assert native in head, f"{file}:{signature} has no {native}"
    assert head.index(call) < head.index(native, head.index("{")), f"{call} must precede {native} in {signature}"


@pytest.mark.parametrize("action", ["multiboard.reconcile", "multiboard.author"])
def test_overlay_multiboard_actions_are_preflighted_at_dispatch(action: str) -> None:
    text = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    line = next(l for l in text.splitlines() if l.strip().startswith(f'"{action}" =>'))
    assert f'MultiBoardPreflight.Guarded("{action}", parameters' in line
    assert line.index("MultiBoardPreflight.Guarded") < line.index("ReOverlay.Action")


def test_project_create_is_not_preflighted() -> None:
    assert "MultiBoardPreflight." not in _method("MultiBoardProjectActions.cs", "internal static object Create(")


def test_preflight_codes_match_the_dialog_sign_in_code() -> None:
    core = (PLUGIN / "MultiBoardPreflightCore.cs").read_text(encoding="utf-8")
    dialog = (PLUGIN / "DialogStructuralIdentity.cs").read_text(encoding="utf-8")
    code = re.search(r'const string SignInCode = "([A-Z_]+)"', dialog).group(1)
    assert f'internal const string SignInCode = "{code}"' in core or "SignInCode = DialogStructuralIdentity.SignInCode" in core


def test_catalog_states_both_refusals_for_every_preflighted_action() -> None:
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    for action in ["multiboard.erc.check", "multiboard.inspect", "multiboard.system.plan", "multiboard.system.apply", "multiboard.import_children"]:
        row = next(l for l in catalog.splitlines() if f'new("{action}",' in l)
        assert "MULTIBOARD_CHILD_PROJECT_MISSING" in row and "ALTIUM_SIGN_IN_REQUIRED" in row, action
