"""SWAPOPT-ITERATIVE: design.swap_optimizer.run answers Altium's "Confirm Iterative Optimizer?" modal.

Declared exactly as captured on par7 (incident fingerprint sha256:02dce137...bac45, TMessageForm, &No/&Yes);
pressed by UI Automation Invoke with the accessibility names No/Yes (PADSWAP-SET4).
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
                     r'iterativeAnswer, ActionDialogPolicy\.ControlActivation\.UiaInvoke,', body)
    assert 'var iterativeAnswer = iterative ? "Yes" : "No";' in body


def test_iterative_and_results_are_pressed_by_uia_invoke_with_accessibility_names():
    # PADSWAP-SET3 live red (job 1bb164f0, ACTION_DIALOG_REMAINED_OPEN "&No"): the Win32 caption matched but
    # TXPBitBtn ignored BM_CLICK. UiaInvoke (as Confirm Delete Variant, same TMessageForm "&No"/"&Yes"
    # structure, live-proven with "Yes") compares the accessibility name, so the declared text has no "&".
    body = run_body()
    answer = re.search(r'var iterativeAnswer = iterative \? "([^"]*)" : "([^"]*)";', body)
    assert answer and answer.groups() == ("Yes", "No")
    assert re.search(r'Allow\(ResultsAckAlias, "TMessageForm", "Results From Net/Pin Optimization", "TXPBitBtn", "OK", '
                     r'ActionDialogPolicy\.ControlActivation\.UiaInvoke\)', body)
    variant = (ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "VariantDeleteActions.cs").read_text(encoding="utf-8")
    assert '"Confirm Delete Variant", "TXPBitBtn", "Yes", ActionDialogPolicy.ControlActivation.UiaInvoke' in variant
    policy = (ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "ActionDialogPolicy.cs").read_text(encoding="utf-8")
    assert "name == controlText" in policy  # UiaInvoke route: exact accessibility name, no loosened match
    start = body.index('ActionDialogPolicy.Start("design.swap_optimizer.run"')
    assert start < body.index("DispatchGovernedCandidate")
    # Only the three declared dialogs; any other modal fails closed.
    policy = body[start:body.index("TimeSpan.FromMinutes(10)", start)]
    assert policy.count("new ActionDialogPolicy.Allow(") == 3


def test_failed_attempt_still_records_that_the_confirm_was_asked():
    # PADSWAP-SET3 Flag 3: Complete() throws on failure, so events alone left asked=false.
    body = run_body()
    assert 'Prepare: new("iterative-confirm-matched", _ => { Interlocked.Exchange(ref iterativeMatched, 1);' in body
    mark = body.index("iterativeAsked |= Volatile.Read(ref iterativeMatched) == 1;")
    assert body.index("Restore(client, project, projectPath, pcbPath, snapshots);") < mark < body.index('journal["iterative_confirm"]')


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
