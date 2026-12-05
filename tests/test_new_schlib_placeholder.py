"""`etch new x.SchLib` on Altium 26: the default symbol AD26 leaves in a new SchLib counts as initialized,
and the first apply that creates a symbol replaces it."""
from __future__ import annotations

import json
from copy import deepcopy
from pathlib import Path

from providerdata_cli import run_json
from test_etch_daily_cli import _sha, env, host, run  # noqa: F401  (fixtures)

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin/src/Etch.Plugin"

# What AD26 26.10.1.5 leaves in an emptied SchLib (live readback, projected the way library state does).
PLACEHOLDER = {"description": "", "part_count": 1, "display_mode_count": 1, "show_hidden_pins": False,
               "implementations": [],
               "primitives": [{"kind": "parameter", "unique_id": "sch-000000", "name": "Comment", "value": "*"},
                              {"kind": "designator", "unique_id": "sch-000001", "name": "Designator", "value": "*"}]}
PIN = {"kind": "pin", "unique_id": "sch-000002", "name": "A", "designator": "1"}


def _initialized(*components):
    return {"initialized": [{"name": name, "spec": spec} for name, spec in components]}


def _variant(**changes):
    spec = deepcopy(PLACEHOLDER)
    spec.update(changes)
    return spec


def test_initialize_accepts_only_altiums_default_symbol():
    cases = [
        _initialized(),                                              # an empty library (older Altium)
        _initialized(("Component_1", PLACEHOLDER)),                  # AD26 26.10.1.5 (was READBACK_MISMATCH)
        _initialized(("Component_1", {**PLACEHOLDER, "primitives": []})),
        _initialized(("LM358", PLACEHOLDER)),                        # a real name is user content
        _initialized(("Component_1", _variant(primitives=PLACEHOLDER["primitives"] + [PIN]))),
        _initialized(("Component_1", _variant(description="op amp"))),
        _initialized(("Component_1", _variant(part_count=2))),
        _initialized(("Component_1", _variant(implementations=[{"model_name": "SOIC8"}]))),
        _initialized(("Component_1", _variant(primitives=[{"kind": "parameter", "name": "Value", "value": "1k"}]))),
        _initialized(("Component_1", None)),                         # unsupported primitives: no spec
        _initialized(("Component_1", PLACEHOLDER), ("Component_2", PLACEHOLDER)),
    ]
    assert run_json("schlib-placeholder-check", cases) == [
        {"initialized": True, "placeholder": None},
        {"initialized": True, "placeholder": "Component_1"},
        {"initialized": True, "placeholder": "Component_1"},
    ] + [{"initialized": False, "placeholder": None}] * 8


def test_apply_replaces_the_placeholder_only_in_a_new_library_that_gains_a_symbol():
    have = {"address": "schlib.symbol.component-1", "kind": "symbol", "name": "Component_1", "spec": PLACEHOLDER}

    def case(**overrides):
        replace = {"have": have, "native_count": 1, "desired_creates": True}
        replace.update(overrides)
        return {"replace": replace}

    cases = [case(),
             case(desired_creates=False),                          # AD26 would only add it back
             case(native_count=2),                                 # the library already holds real symbols
             case(before={"ownership": "managed", "spec": PLACEHOLDER}),   # once managed, the normal rules apply
             case(have={**have, "spec": _variant(description="mine")}),
             case(have={**have, "kind": "footprint"})]
    assert run_json("schlib-placeholder-check", cases) == [True, False, False, False, False, False]


def test_native_initialize_and_plan_use_the_placeholder_rule():
    initialize = (NATIVE / "LibraryMutationActions.cs").read_text()
    assert "SchLibPlaceholderCore.Initialized(symbols)" in initialize
    assert "placeholder_component = placeholder" in initialize
    assert "InspectSchLib(path, null, true, 0, int.MaxValue)" in initialize
    state = (NATIVE / "LibraryStateActions.cs").read_text()
    assert "SchLibPlaceholderCore.ReplaceOnApply(have, before, actual.Count, desiredCreatesSymbol)" in state
    # the native writer may delete without allow_delete only when every delete is the placeholder
    assert '"allow_delete", allowDelete || placeholderOnly' in state
    assert "deletes.Length > 0 && deletes.All(" in state
    # creates are seeded from an existing symbol, so the placeholder may only go after them
    mutation = (NATIVE / "SchLibMutationActions.cs").read_text()
    assert 'request.Operations.OrderBy(operation => operation.Action == "delete" ? 1 : 0)' in mutation


def test_etch_new_reports_the_placeholder(host, env, capsys):
    def handler(params):
        host.files[params["path"].lower()] = b"native-schlib"
        return {"status": "initialized", "path": params["path"], "library_kind": "SchLib", "template": None,
                "removed_component_count": 0, "placeholder_component": "Component_1", "sha256": _sha(b"native-schlib")}
    host.handlers["library.initialize"] = handler
    root = env["tmp"] / "repo"
    (root / ".git").mkdir(parents=True)
    assert run(host, env, "new", str(root / "a.SchLib")) == 0, capsys.readouterr().err
    assert json.loads(capsys.readouterr().out)["placeholder_component"] == "Component_1"
