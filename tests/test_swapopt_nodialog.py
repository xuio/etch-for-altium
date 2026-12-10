"""SWAPOPT-MODAL: design.swap_optimizer.run must never open Altium's native pin-swap configuration modal.

discovery_only makes no native call at all; a real run refuses before any native call when no eligible
component carries swap information; TConfigureAllPinSwap is declared (Cancel, then fail) as a safety net."""
from __future__ import annotations

import json
import re
from pathlib import Path

from etch_for_altium import etch_errors

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "SwapOptimizerActions.cs"
IDENTITIES = ROOT / "config" / "dialog-structural-identities.json"
CONFIGURE_ALIAS = "sha256:dcf6f275efac8c27684471d71b39b5bb99862787f92681e26f4975058397eb21"


def run_body() -> str:
    text = SOURCE.read_text(encoding="utf-8")
    start = text.index("internal static object Run(IClient client, JsonElement parameters)")
    end = text.index("private static void Restore(", start)
    return text[start:end]


def test_discovery_only_makes_no_native_call():
    body = run_body()
    assert "PinSwapper:ConfigurePinSwapper" not in body
    discovery = body.index("if (discoveryOnly)")
    assert discovery < body.index("DispatchGovernedCandidate")
    assert discovery < body.index("ForegroundLease.ShowDocument")
    assert discovery < body.index("Directory.CreateDirectory(backupRoot)")
    assert discovery > body.index("WorkspaceActions.CompileLeased(project, client)")


def test_run_refuses_without_swap_information_before_any_native_call():
    body = run_body()
    refusal = body.index('"SWAP_OPTIMIZER_NO_SWAP_INFO"')
    assert refusal < body.index("DispatchGovernedCandidate")
    assert refusal < body.index("Directory.CreateDirectory(backupRoot)")
    assert "SWAP_OPTIMIZER_DISCOVERY_MUTATED_FILE" in body


def test_configure_modal_is_declared_cancel_then_fail():
    profiles = json.loads(IDENTITIES.read_text(encoding="utf-8"))["profiles"]
    match = [p for p in profiles if CONFIGURE_ALIAS in p["aliases"]]
    assert len(match) == 1
    profile = match[0]
    assert profile["class_name"] == "TConfigureAllPinSwap"
    assert profile["normalized_title"] == "Configure Swapping Information In Components"
    assert profile["sha256"] == CONFIGURE_ALIAS
    assert '["TXPBitBtn","","TXPExtPanel","Cancel"]' in profile["skeleton"]
    text = SOURCE.read_text(encoding="utf-8")
    assert f'ConfigureSwapAlias = "{CONFIGURE_ALIAS}"' in text
    assert re.search(r'Allow\(ConfigureSwapAlias, "TConfigureAllPinSwap", "Configure Swapping Information In Components", '
                     r'"TXPBitBtn", "Cancel"\)', text)
    body = run_body()
    assert body.index('ActionDialogPolicy.Start("design.swap_optimizer.run"') < body.index("DispatchGovernedCandidate")
    assert '"SWAP_OPTIMIZER_CONFIGURATION_DIALOG"' in body


def test_new_codes_are_registered_explicitly():
    for code in ("SWAP_OPTIMIZER_NO_SWAP_INFO", "SWAP_OPTIMIZER_CONFIGURATION_DIALOG", "SWAP_OPTIMIZER_DISCOVERY_MUTATED_FILE"):
        assert code in etch_errors.CODES, code
        assert f"`{code}`" in (ROOT / "docs" / "ERROR-CODES.md").read_text(encoding="utf-8")
