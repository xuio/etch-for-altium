"""Recheck integration decisions: F9 sheet zones and the D9 region-frame refusal (pure cores via ProviderDataCli
render-frame), plus source pins for the N10 net composite and the Active Bar hint."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from test_copper_inspect import CLI

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"


def frame(tmp_path: Path, document: dict) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "frame.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "render-frame", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def zone(tmp_path, x, y, **grid):
    spec = {"width_mils": 15500, "height_mils": 11100, "columns": 8, "rows": 4, "margin_mils": 200, **grid}
    return frame(tmp_path, {"zone": {"x_mils": x, "y_mils": y, **spec}})


def test_zone_columns_from_left_rows_from_top(tmp_path):
    assert zone(tmp_path, 300, 11000 - 150)["zone"] == "A1"          # top-left inside the border
    assert zone(tmp_path, 15250, 300)["zone"] == "D8"                # bottom-right
    assert zone(tmp_path, 5700, 6000)["zone"] == "B3"                # (5700-200)/1887.5 -> col 3; (10900-6000)/2675 -> row B


def test_zone_outside_grid_and_bad_grid_have_reasons(tmp_path):
    out = zone(tmp_path, 100, 5000)
    assert out["zone"] is None and "border" in out["zone_reason"]
    out = zone(tmp_path, 5000, 5000, columns=0)
    assert out["zone"] is None and "unusable" in out["zone_reason"]


def test_region_frame_suspect_only_when_absolute_reading_hits_board(tmp_path):
    board = {"origin_nm": [792_000_000, 714_000_000], "board_bounds_nm": [780_000_000, 690_000_000, 830_000_000, 740_000_000]}
    absolute_numbers = {"region_nm": [790_000_000, 700_000_000, 800_000_000, 710_000_000], **board}
    relative_numbers = {"region_nm": [-24_000_000, 11_000_000, -11_000_000, 23_000_000], **board}
    off_board = {"region_nm": [5_000_000_000, 5_000_000_000, 5_100_000_000, 5_100_000_000], **board}
    assert frame(tmp_path, {"region_frame": absolute_numbers})["looks_absolute"] is True
    assert frame(tmp_path, {"region_frame": relative_numbers})["looks_absolute"] is False
    assert frame(tmp_path, {"region_frame": off_board})["looks_absolute"] is False


def test_source_pins():
    composite = (POC / "RenderNetComposite.cs").read_text(encoding="utf-8")
    assert "net-composite" in composite and "mm_to_px" in composite and "ePolyObject" in composite
    highlight = (POC / "RenderHighlight.cs").read_text(encoding="utf-8")
    assert "RENDER_REGION_FRAME_SUSPECT" in highlight and 'coordinate_frame = "absolute"' in highlight
    assert "NetComposites(board, matches" in highlight
    assert "View menu -> Toolbars, or right-click the toolbar area" in (POC / "RenderSchSheet.cs").read_text(encoding="utf-8")
    connectivity = (POC / "ConnectivityActions.cs").read_text(encoding="utf-8")
    assert "GetState_SheetZonesX" in connectivity and "IClientHelper.GetDocumentByPath(client, sheet) is null" in connectivity


def _overlay_rows(overlay, monkeypatch):
    from etch_for_altium import etch_ops

    class Bridge:
        def call(self, action, params):
            return {"result": {"re_overlay": overlay}}

    monkeypatch.setenv("ETCH_EXPECT_RE_OVERLAY", "0")
    rows = []
    etch_ops.re_overlay_check(Bridge(), lambda status, name, detail, hint="": rows.append(
        {"status": status, "check": name, "detail": detail, "hint": hint}))
    return rows


def test_public_build_adds_active_bar_advisory(monkeypatch):
    from etch_for_altium import etch_ops
    rows = _overlay_rows({"present": False, "unavailable_actions": [], "degraded_actions": []}, monkeypatch)
    assert [row["check"] for row in rows] == ["re_overlay", "render_canvas_active_bar"]
    advisory = rows[1]
    assert advisory["status"] == "warn" and "RENDER_CANVAS_OBSCURED" in advisory["detail"]
    assert "View menu" in advisory["hint"] and "Toolbars" in advisory["hint"]
    line = etch_ops.active_bar_advisory(rows)
    assert line.startswith("advisory: ") and advisory["hint"] in line


def test_overlay_build_has_no_active_bar_advisory(monkeypatch):
    from etch_for_altium import etch_ops
    rows = _overlay_rows({"present": True, "version": "1", "contract": "1"}, monkeypatch)
    assert [row["check"] for row in rows] == ["re_overlay"]
    assert etch_ops.active_bar_advisory(rows) is None


def test_setup_prints_the_advisory_once():
    source = (ROOT / "src/etch_for_altium/etch_setup.py").read_text(encoding="utf-8")
    assert source.count("if advisory := active_bar_advisory(") == 2   # install path and --skip-plugin path, once each


def test_sch_highlight_hides_and_always_restores_the_active_bar():
    """Owner D12: the SchDoc highlight hides the Active Bar through Altium's public toolbar toggle for the captures only,
    restores it in a finally block, refuses when the restore is unproven, and never moves the window itself."""
    bar = (POC / "RenderActiveBar.cs").read_text(encoding="utf-8")
    # Route: Altium's runtime View -> Toolbars -> Active Bar entry, read through the public GUI manager.
    assert '"PLClient:ViewToolsMenuToolbar_"' in bar and "Internal_GetProcessLauncherInfoByID" in bar
    assert "Internal_GetActionListFromTree" in bar and "GetServerCommand()" in bar and "GetParameters()" in bar
    assert "RunProcess(client, command, route.Parameters" in bar and "route.Item!.Execute()" in bar
    assert "ActionDialogPolicy.Start(" not in bar   # an empty allow-list is invalid
    assert '"UI.UseActiveBar"' in bar and "WriteBoolean" not in bar   # the fallback key is only read
    assert "ShowWindow(" not in bar and "SendMessage(" not in bar and "PostMessage(" not in bar
    assert "if (scope.before == 0)" in bar and "WaitFor(before)" in bar
    highlight = (POC / "RenderHighlight.cs").read_text(encoding="utf-8")
    sch = highlight[highlight.index("private static object RenderHighlightedSch("):highlight.index("private static JsonObject CaptureHighlightedSch(")]
    assert sch.index("ActiveBarScope.Hide(client)") < sch.index("CaptureHighlightedSch(") < sch.index("        finally\n")
    assert "activeBar.Restore();" in sch[sch.index("        finally\n"):]
    assert '"ACTIVE_BAR_RESTORE_UNPROVEN"' in sch and 'node["active_bar"]' in sch
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "RenderActiveBar.cs" in worker


def test_active_bar_toggle_dialogs_fall_to_the_fail_fast_global_monitor():
    """The toggle declares no dialog allow-list and presses nothing itself; a dialog it raised meets the global monitor,
    whose unknown-dialog path blocks (hard stop for the operator) without activating any control."""
    bar = (POC / "RenderActiveBar.cs").read_text(encoding="utf-8")
    for pressing in ("BM_CLICK", "WM_CLOSE", "InvokePattern", "ActionDialogPolicy", "Allow("):
        assert pressing not in bar
    monitor = (POC / "DialogPolicyMonitor.cs").read_text(encoding="utf-8")
    unknown = monitor[monitor.index('WriteIncident("blocked-unknown", "DIALOG_POLICY_UNKNOWN"'):]
    unknown = unknown[:unknown.index("return;")]
    assert 'Block("DIALOG_POLICY_UNKNOWN"' in unknown and "Invoke" not in unknown
