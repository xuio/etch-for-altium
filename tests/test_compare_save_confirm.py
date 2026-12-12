"""RECOVER1F: project.documents.compare answers Altium's save "Confirm" inside DoCompare with No.

Live (par8, RECOVER1E): DoCompare raises a TMessageForm "Confirm" (&No/&Yes) about 1 s in, with no open
document modified. Main granted (H88) a declared policy for exactly that content fingerprint, scoped to
project.documents.compare, answer No (the compare is read-only). Any other dialog still fails the call."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"
SOURCE = PLUGIN / "DocumentCompareActions.cs"
IDENTITIES = ROOT / "config" / "dialog-structural-identities.json"
ALIAS = "sha256:9c89d78d164305fe592fc79ef41139a5c96196bb4de79b4bf6d12b09eb485ea5"
STRUCTURE = "sha256:60f9e9ff0dbddd1e414370028fd7d251eb0925c2f2a0473951653186931fc8bb"


def test_profile_is_exactly_the_captured_confirm():
    profiles = json.loads(IDENTITIES.read_text(encoding="utf-8"))["profiles"]
    hits = [p for p in profiles if ALIAS in p["aliases"]]
    assert len(hits) == 1
    profile = hits[0]
    assert profile["aliases"] == [ALIAS]
    assert profile["class_name"] == "TMessageForm" and profile["normalized_title"] == "Confirm"
    assert profile["title_pattern"] is None and profile["sha256"] == STRUCTURE
    rows = profile["skeleton"]
    assert sum("\\u0026No" in row for row in rows) == 1 and sum("\\u0026Yes" in row for row in rows) == 1


def test_compare_declares_only_the_confirm_and_answers_no():
    text = SOURCE.read_text(encoding="utf-8")
    assert f'SaveConfirmAlias = "{ALIAS}"' in text
    starts = re.findall(r'ActionDialogPolicy\.Start\("([^"]+)"', text)
    assert starts == ["project.documents.compare"]
    allows = re.findall(r"new ActionDialogPolicy\.Allow\(([^)]*)\)", text)
    assert allows == ['SaveConfirmAlias, "TMessageForm", "Confirm", "TXPBitBtn", "No", ActionDialogPolicy.ControlActivation.UiaInvoke']
    assert '"Yes"' not in text and "&Yes" not in text
    # The policy covers the DoCompare call itself and is completed (late dialogs, failures) before the verdict.
    block = text[text.index('ActionDialogPolicy.Start("project.documents.compare"'):text.index("var compareMs")]
    assert "new ProjectHelper().DoCompare(" in block and "dialogs.Complete(" in block


def test_no_other_action_names_the_compare_confirm():
    users = [p.name for p in PLUGIN.glob("*.cs") if ALIAS in p.read_text(encoding="utf-8")]
    assert users == ["DocumentCompareActions.cs"]
