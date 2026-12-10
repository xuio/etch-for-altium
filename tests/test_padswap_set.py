"""PADSWAP-SET: design.pin_swap_option.set sets native pad swap IDs per pad (plan/apply, readback, named refusal)."""

from pathlib import Path

from etch_for_altium import etch_errors
from etch_for_altium.etch_mcp_capabilities import ACTIONS

ROOT = Path(__file__).resolve().parents[1]
OPTIMIZER = (ROOT / "native/managed-plugin/src/Etch.Plugin/SwapOptimizerActions.cs").read_text(encoding="utf-8")


def _body() -> str:
    body = OPTIMIZER[OPTIMIZER.index("internal static object PinSwapOption("):]
    return body[:body.index("internal static object Run(")]


def test_pad_swap_ids_and_plan_only_are_declared_params():
    body = _body()
    only = body[body.index("JsonFields.Only("):body.index(";", body.index("JsonFields.Only("))]
    assert '"pad_swap_ids"' in only and '"plan_only"' in only
    params = ACTIONS["design.pin_swap_option.set"]["params"]
    assert params["pad_swap_ids"] == "value" and params["plan_only"] == "value"


def test_pad_swap_ids_use_the_native_pad_setters_inside_one_preprocess():
    body = _body()
    assert "pad.SetState_SwapID_Pad(" in body and "pad.SetState_SwapID_Part(" in body
    apply = body[body.index("server.PreProcess();"):body.index("server.PostProcess();")]
    assert "SetState_SwapID_Pad(" in apply and "SetState_EnablePinSwapping(" in apply


def test_missing_pad_is_refused_before_any_mutation():
    body = _body()
    refusal = body.index('"PCB_PAD_SWAP_PAD_NOT_FOUND"')
    assert refusal < body.index("server.PreProcess();")
    assert body.index('"PCB_PAD_SWAP_PAD_AMBIGUOUS"') < body.index("server.PreProcess();")
    # plan_only returns the plan before any native write
    assert body.index("if (planOnly)") < body.index("server.PreProcess();")


def test_pad_swap_readback_is_checked_after_save():
    body = _body()
    save = body.index("DoSafeFileSave(")
    assert body.index('"PCB_PAD_SWAP_READBACK_FAILED"') > save
    assert '{ "pad_swap_changes", ' in body


def test_new_codes_are_registered():
    for code in ("PCB_PAD_SWAP_PAD_NOT_FOUND", "PCB_PAD_SWAP_PAD_AMBIGUOUS", "PCB_PAD_SWAP_READBACK_FAILED",
                 "PCB_PAD_SWAP_IDS_INVALID"):
        assert etch_errors.resolve(code) is not None, code
