"""SWAPOPT-ITERATIVE: design.swap_optimizer.run answers Altium's "Confirm Iterative Optimizer?" modal.

Declared exactly as captured on par7 (incident fingerprint sha256:02dce137...bac45, TMessageForm, &No/&Yes).
The answer is chosen by `iterative` (bool, default false): false -> No (single pass), true -> Yes.
The receipt and the journal record which answer was given. Any other modal stays refused."""
from __future__ import annotations

import json
import re
from pathlib import Path

from etch_for_altium import etch_mcp_capabilities

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "SwapOptimizerActions.cs"
IDENTITIES = ROOT / "config" / "dialog-structural-identities.json"
ITERATIVE_ALIAS = "sha256:02dce137f9e3bca7574c17ea4cde7018a7975148da13c5200375e8f3d23bac45"
ITERATIVE_STRUCTURE = "sha256:fa0cdc28b2704a15097d9e6760f7ef521c0af950197978ee8ce0bcad0ef13369"


def run_body() -> str:
    text = SOURCE.read_text(encoding="utf-8")
    start = text.index("internal static object Run(IClient client, JsonElement parameters)")
    end = text.index("private static void Restore(", start)
    return text[start:end]


def test_iterative_confirm_profile_is_exactly_the_captured_one():
    profiles = json.loads(IDENTITIES.read_text(encoding="utf-8"))["profiles"]
    match = [p for p in profiles if ITERATIVE_ALIAS in p["aliases"]]
    assert len(match) == 1
    profile = match[0]
    assert profile["aliases"] == [ITERATIVE_ALIAS]
    assert profile["class_name"] == "TMessageForm"
    assert profile["normalized_title"] == "Confirm Iterative Optimizer?"
    assert profile["sha256"] == ITERATIVE_STRUCTURE
    assert sorted(profile["skeleton"]) == sorted([
        '["TXPBitBtn","","TXPExtPanel","\\u0026No"]',
        '["TXPBitBtn","","TXPExtPanel","\\u0026Yes"]',
        '["TXPExtPanel","","",""]',
        '["stable-name","TXPBitBtn","WinXPButtons.TXPBitBtn"]',
        '["stable-name","TXPExtPanel","XPPanels.TXPExtPanel"]',
    ])


def test_iterative_parameter_chooses_the_declared_answer():
    text = SOURCE.read_text(encoding="utf-8")
    assert f'IterativeConfirmAlias = "{ITERATIVE_ALIAS}"' in text
    body = run_body()
    assert re.search(r'JsonFields\.Only\(parameters, "design\.swap_optimizer\.run params",[^;]*"iterative"', body)
    assert 'JsonFields.Bool(parameters, "iterative", false)' in body
    assert re.search(r'Allow\(IterativeConfirmAlias, "TMessageForm", "Confirm Iterative Optimizer\?", "TXPBitBtn", '
                     r'iterativeAnswer\)', body)
    assert 'var iterativeAnswer = iterative ? "&Yes" : "&No";' in body


def test_iterative_answers_are_the_raw_captured_captions():
    # PADSWAP-SET2 live red (job aef59e75, ACTION_DIALOG_CONTROL_UNAVAILABLE): the modal's buttons are
    # "&No"/"&Yes" (skeleton \u0026No) and the policy compares the raw caption. Declare it raw; never strip "&".
    body = run_body()
    answer = re.search(r'var iterativeAnswer = iterative \? "([^"]*)" : "([^"]*)";', body)
    assert answer and answer.groups() == ("&Yes", "&No")
    policy = (ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "ActionDialogPolicy.cs").read_text(encoding="utf-8")
    assert "control.Text == value.ControlText" in policy  # Match(): several declarations on one structure
    assert "value.Text == controlText" in policy  # named-control route
    start = body.index('ActionDialogPolicy.Start("design.swap_optimizer.run"')
    assert start < body.index("DispatchGovernedCandidate")
    # Only the three declared dialogs; any other modal fails closed.
    policy = body[start:body.index("TimeSpan.FromMinutes(10)", start)]
    assert policy.count("new ActionDialogPolicy.Allow(") == 3


def test_receipt_and_journal_record_the_answer_given():
    body = run_body()
    assert 'journal["iterative_confirm"]' in body
    assert '{ "iterative_confirm", ' in body
    assert "iterative_confirm = " in body
    assert "value.DeclaredIdentityAlias == IterativeConfirmAlias" in body


def test_iterative_is_a_declared_value_parameter():
    assert etch_mcp_capabilities.ACTIONS["design.swap_optimizer.run"]["params"]["iterative"] == "value"
    line = next(l for l in (ROOT / "generated" / "action-schemas.json").read_text(encoding="utf-8").splitlines()
                if l.lstrip().startswith('"design.swap_optimizer.run":'))
    assert '"iterative":{"type":"boolean","default":false}' in line
