"""cam.verify.dialog_probe `command`: a fixed allow-list of CAMtastic export commands (O06-DIALOG2).

The probe opens a CAM copy, runs ONE allow-listed CAMtastic command, fingerprints every new process-owned dialog
(class, title, controls) and dismisses it with WM_CLOSE (the Cancel equivalent) inside the same job; OK/Save is never
pressed. The default stays FileSaveBitmap. Any other command is refused before a document is opened."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ACTIONS = ROOT / "native/managed-plugin/src/Etch.Plugin/CamVerificationActions.cs"
DRIVER = ROOT / "native/managed-plugin/src/Etch.Plugin/CamBitmapDialogDriver.cs"
CENSUS = {"GerberWrite", "DrillSave", "FileExportODB", "FileExportIPCD356A", "FileExportNetList"}


def _probe_body() -> str:
    text = ACTIONS.read_text(encoding="utf-8")
    start = text.index("internal static object ProbeDialog(")
    return text[start:text.index("private static string RequiredPath(")]


def test_command_is_a_declared_param_with_bitmap_default():
    body = _probe_body()
    only = body[body.index("JsonFields.Only("):]
    assert '"command"' in only[:only.index(";")]
    assert re.search(r'JsonFields\.String\(parameters, "command"\) \?\? "FileSaveBitmap"', body)


def test_allow_list_is_exactly_bitmap_plus_the_five_granted_commands():
    body = _probe_body()
    match = re.search(r'command is not \(([^)]*)\)', body)
    assert match, "allow-list must be a literal pattern next to the refusal"
    names = set(re.findall(r'"([A-Za-z0-9]+)"', match.group(1)))
    assert names == CENSUS | {"FileSaveBitmap"}


def test_unknown_command_refused_before_any_document_is_opened():
    body = _probe_body()
    refuse = body.index('"CAM_DIALOG_COMMAND_NOT_ALLOWED"')
    assert refuse < body.index("RequiredPath(parameters)") < body.index("OpenFresh(client, path)")
    assert "ApiException(400, \"CAM_DIALOG_COMMAND_NOT_ALLOWED\"" in body


def test_census_runs_one_command_and_reports_the_census_shape():
    body = _probe_body()
    census = body[body.index("CensusAndDismiss("):]
    assert 'Run(client, "CAMTASTIC:" + command, "")' in census
    for field in ("command", "dialogs", "dialog_count", "sign_in_observed", "remained_open", "dismissal"):
        assert re.search(rf'\b{field}\b\s*=', census), field
    # The bitmap route is unchanged and only reached for the default command.
    assert body.index('"CAMTASTIC:FileSaveBitmap"') > body.index('command == "FileSaveBitmap"')


def test_census_driver_only_ever_posts_wm_close():
    text = DRIVER.read_text(encoding="utf-8")
    census = text[text.index("private async Task<CamDialogCensusResult> Census("):]
    census = census[:census.index("\n    }\n")]
    assert "PostMessage(" in census and "WmClose" in census
    for forbidden in ("BM_CLICK", "0x00F5", "WM_COMMAND", "0x0111", "SendInput", "SetForegroundWindow", "IDOK"):
        assert forbidden not in text, forbidden


def test_generated_schema_and_capability_declare_command():
    schema = json.loads((ROOT / "generated/action-schemas.json").read_text(encoding="utf-8"))
    entry = schema["params"]["cam.verify.dialog_probe"]
    assert "command" in entry["properties"]
    from etch_for_altium import etch_mcp_capabilities as caps
    text = Path(caps.__file__).read_text(encoding="utf-8")
    line = next(row for row in text.splitlines() if "'cam.verify.dialog_probe'" in row)
    assert '"command"' in line
