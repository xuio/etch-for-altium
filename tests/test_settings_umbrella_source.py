"""Source-level checks of the settings.* umbrella and its reviewed catalogue (no host)."""

from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
CATALOGUE = (PLUGIN / "SettingsCatalogue.cs").read_text(encoding="utf-8")
UMBRELLA = (PLUGIN / "SettingsUmbrella.cs").read_text(encoding="utf-8")
ACTIONS = ("settings.inspect", "settings.plan", "settings.apply", "settings.restore", "settings.export", "settings.import")


def _table(name: str) -> dict[str, str]:
    block = CATALOGUE[CATALOGUE.index(name + " ="):]
    block = block[:block.index("};")]
    return dict(re.findall(r'\["([^"]+)"\] = "(R[0-2])"', block))


def _set(name: str) -> set[str]:
    block = CATALOGUE[CATALOGUE.index(name + " ="):]
    return set(re.findall(r'"([^"]+)"', block[block.index("{"):block.index("};")]))


def test_reviewed_tables_hold_only_risk_classes_and_no_denied_or_account_names():
    advanced = _table("AdvancedRisk")
    assert len(advanced) >= 295 and len(_table("PcbRisk")) >= 97 and len(_table("SchRisk")) >= 58
    denied = _set("ReviewedDenied")
    assert denied and not denied & set(advanced)
    pattern = re.compile(r"licen|account|sign.?in|log.?in|altium.?365|credential|password|token|proxy|ssl|certificat|unified.?login", re.I)
    assert not [key for key in advanced if pattern.search(key)]


def test_restart_keys_are_reviewed_advanced_keys():
    assert _set("RestartKeys") <= set(_table("AdvancedRisk"))


def test_derived_key_lists_follow_their_tables_in_the_same_file():
    # Static initialisation across partial files has no defined order.
    assert CATALOGUE.index("AdvancedKeys =") > CATALOGUE.index("SchRisk =")


def test_umbrella_never_reads_string_values_and_routes_project_settings():
    assert "ReadString" not in UMBRELLA
    for action in ("project.options.apply", "project.parameters.apply", "pcb.grids.apply", "schematic.document.set-sheet"):
        assert action in UMBRELLA
    for code in ("SETTINGS_KEY_DENIED", "SETTINGS_KEY_UNREVIEWED", "SETTINGS_DELEGATED", "SETTINGS_APPROVAL_REQUIRED",
                 "SETTINGS_RESTART_REQUIRED", "SETTINGS_DOCUMENT_HASH", "SETTINGS_BACKUP_MISMATCH"):
        assert code in UMBRELLA


def test_umbrella_actions_are_catalogued_with_their_effects():
    actions = {row["action"]: row for row in json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))["actions"]} \
        if isinstance(json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8")), dict) else \
        {row["action"]: row for row in json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))}
    assert set(ACTIONS) <= set(actions)
    assert [name for name in ACTIONS if actions[name]["mutating"]] == ["settings.apply", "settings.restore"]
    assert {"altium.settings.get", "altium.settings.apply"} <= set(actions)
