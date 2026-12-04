"""Export-on-save (in-Altium document sync): setting default, panel write, debounce/coalescing, OFF path,
deferral behind busy hosts (ProviderData ExportOnSaveCore + SyncDebounceQueue, run offline), plus the source
rules that keep the save path off dialogs and blocking sleeps."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
needs_cli = pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
SERVER = json.dumps({"prefixes": ["http://127.0.0.1:8766/"], "bearerToken": "t" * 40, "allowedRoots": ["C:\\Etch"],
                     "idleRecycleEnabled": True})


def replay(tmp_path, events, server_json=SERVER, set_value=None):
    script = {"server_json": server_json, "events": events}
    if set_value is not None:
        script["set"] = set_value
    path = tmp_path / "script.json"
    path.write_text(json.dumps(script), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "export-on-save-replay", "--input", str(path)], capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def started(body):
    return [(row["t"], pull["path"]) for row in body["log"] if row["op"] == "tick" for pull in row["started"]]


@needs_cli
@pytest.mark.parametrize("server_json,expected", [
    (SERVER, (True, "default")),
    (None, (True, "default")),
    (json.dumps({"exportOnSave": False}), (False, "server.json")),
    (json.dumps({"exportOnSave": True}), (True, "server.json")),
    (json.dumps({"exportOnSave": "no"}), (True, "default-invalid-value")),
    ("{not json", (True, "default-unreadable")),
    ('{"exportOnSave": false, "exportOnSave": true}', (True, "default-unreadable")),   # duplicate key never throws
    (json.dumps({"exportOnSave": "false"}), (True, "default-invalid-value")),
])
def test_setting_defaults_on(tmp_path, server_json, expected):
    body = replay(tmp_path, [], server_json=server_json)
    assert (body["enabled"], body["source"]) == expected


@needs_cli
def test_panel_write_changes_only_the_key(tmp_path):
    body = replay(tmp_path, [], set_value=False)
    written = json.loads(body["written"])
    assert body["enabled"] is False and body["source"] == "server.json"
    assert {key: value for key, value in written.items() if key != "exportOnSave"} == json.loads(SERVER)
    assert list(written)[:-1] == list(json.loads(SERVER)) and "C:\\\\Etch" in body["written"]
    again = replay(tmp_path, [], server_json=body["written"], set_value=True)
    assert again["enabled"] is True and list(json.loads(again["written"])) == list(written)


@needs_cli
def test_save_burst_gives_one_debounced_pull(tmp_path):
    events = [{"t": 0, "op": "save", "path": "A.PcbLib", "hash": "h1"},
              {"t": 200, "op": "save", "path": "A.PcbLib", "hash": "h2"},
              {"t": 400, "op": "save", "path": "A.PcbLib", "hash": "h3"},
              {"t": 1000, "op": "tick"},          # 600 ms after the last save: still debouncing
              {"t": 1150, "op": "tick"},          # 750 ms after the last save
              {"t": 1200, "op": "tick"}]
    body = replay(tmp_path, events)
    assert [row["route"] for row in body["log"][:3]] == ["pull-debounced"] * 3
    assert started(body) == [(1150, "A.PcbLib")]
    pull = body["log"][4]["started"][0]
    assert pull == {"path": "A.PcbLib", "key": "h3", "automatic": True, "coalesced": 2}
    assert body["log"][-1]["pending"] == 0


@needs_cli
def test_off_only_marks_stale(tmp_path):
    events = [{"t": 0, "op": "save", "path": "A.PcbLib", "hash": "h1"},
              {"t": 0, "op": "save", "path": "B.PcbDoc", "hash": "h2"},
              {"t": 5000, "op": "tick"}]
    body = replay(tmp_path, events, set_value=False)
    assert [row["route"] for row in body["log"][:2]] == ["mark-stale", "mark-stale"]
    assert started(body) == [] and body["log"][-1]["pending"] == 0
    command = replay(tmp_path, [{"t": 0, "op": "command", "path": "A.PcbLib", "hash": "h1"}, {"t": 0, "op": "tick"}], set_value=False)
    assert command["log"][0]["route"] == "pull-now" and started(command) == [(0, "A.PcbLib")]


@needs_cli
def test_self_write_is_suppressed_in_both_modes(tmp_path):
    for value in (True, False):
        body = replay(tmp_path, [{"t": 0, "op": "save", "path": "A.PcbLib", "hash": "h", "self_write": True},
                                 {"t": 2000, "op": "tick"}], set_value=value)
        assert body["log"][0]["route"] == "self-write-suppressed" and started(body) == []


@needs_cli
def test_save_pull_waits_for_busy_host_and_running_pull(tmp_path):
    events = [{"t": 0, "op": "save", "path": "A.PcbLib", "hash": "h1"},
              {"t": 800, "op": "tick", "busy": "job running or queued"},       # a job holds the host: defer
              {"t": 900, "op": "tick"},                     # idle: start
              {"t": 1000, "op": "save", "path": "A.PcbLib", "hash": "h2"},
              {"t": 1900, "op": "tick"},                    # A's first pull still running: wait
              {"t": 2000, "op": "finish", "path": "A.PcbLib"},
              {"t": 2050, "op": "tick"}]
    body = replay(tmp_path, events)
    assert body["log"][1]["started"] == [] and body["log"][1]["pending"] == 1
    assert started(body) == [(900, "A.PcbLib"), (2050, "A.PcbLib")]
    # An explicit sync is not deferred by a busy host (the dispatcher queues it behind the job).
    command = replay(tmp_path, [{"t": 0, "op": "command", "path": "A.PcbLib", "hash": "h"}, {"t": 0, "op": "tick", "busy": "job running or queued"}])
    assert started(command) == [(0, "A.PcbLib")]


@needs_cli
def test_command_during_debounce_keeps_its_urgency(tmp_path):
    events = [{"t": 0, "op": "command", "path": "A.PcbLib", "hash": "h1"},
              {"t": 0, "op": "save", "path": "A.PcbLib", "hash": "h2"},
              {"t": 0, "op": "tick", "busy": "job running or queued"}]
    pull = replay(tmp_path, events)["log"][-1]["started"]
    assert pull == [{"path": "A.PcbLib", "key": "h2", "automatic": False, "coalesced": 1}]


def _code(name: str) -> str:
    """Source without // comments (rules below are about code, not prose)."""
    return "\n".join(line.split("//", 1)[0] for line in (PLUGIN / name).read_text(encoding="utf-8").splitlines())


def test_sync_routes_every_save_through_the_setting():
    sync = _code("EtchLibrarySync.cs")
    assert "ExportOnSaveCore.Route(EtchSelfWriteGuard.IsSelfWrite(full)" in sync
    assert "ExportOnSaveCore.MarkStale" in sync and "ExportOnSaveCore.PullDebounced" in sync
    assert "export_on_save = new" in sync and "error = value.Error" in sync
    assert "Thread.Sleep" not in sync and "await Task.Delay(250)" in sync
    assert "DialogIsIdle" in sync[sync.index("private static string? HostBusyReason"):]
    # Every Altium read for a due pull (modified check) runs on the UI thread: HTTP entry points only queue.
    assert "DrainDebounce();" not in sync[sync.index("internal static void SyncPath"):sync.index("internal static void ShowPanel")]
    assert "DrainDebounce" not in sync[sync.index("private static async Task AwaitReceiptAsync"):sync.index("private static SyncTarget BuildTarget")]
    assert "Status.Keys.FirstOrDefault()" not in sync


def test_panel_toggle_writes_the_setting_without_dialogs():
    panel = _code("EtchStatusPanel.cs")
    assert '"Export on save"' in panel and "EtchLibrarySync.SetExportOnSaveAsync(" in panel
    for banned in ("MessageBox", "ShowDialog", "Utils.Show"):
        assert banned not in panel and banned not in _code("EtchLibrarySync.cs"), banned


def test_doctor_row_reports_the_setting():
    from etch_for_altium.etch_ops import export_on_save_check

    class Bridge:
        def __init__(self, value):
            self.value = value

        def sync_status(self):
            if isinstance(self.value, Exception):
                raise self.value
            return self.value

    on = export_on_save_check(Bridge({"export_on_save": {"enabled": True, "source": "default", "key": "exportOnSave"}}))
    assert on[:2] == ("ok", "export-on-save") and on[2].startswith("on:") and "exportOnSave, default" in on[2]
    off = export_on_save_check(Bridge({"export_on_save": {"enabled": False, "source": "server.json", "key": "exportOnSave"}}))
    assert off[2].startswith("off:") and "server.json" in off[2]
    assert export_on_save_check(Bridge({"documents": []}))[0] == "ok"
    assert export_on_save_check(Bridge(OSError("down")))[0] == "warn"


@needs_cli
def test_unreadable_server_json_refuses_the_panel_write(tmp_path):
    body = replay(tmp_path, [], server_json='{"exportOnSave": false, "exportOnSave": true}', set_value=False)
    assert body["written"] is None and "not readable JSON" in body["write_error"] and body["fallback"] is True


@needs_cli
def test_switching_off_drops_a_pending_save_pull_but_keeps_an_explicit_sync(tmp_path):
    events = [{"t": 0, "op": "save", "path": "A.SchDoc", "hash": "h1"},
              {"t": 0, "op": "command", "path": "B.SchDoc", "hash": "h2"},
              {"t": 100, "op": "setting", "enabled": False},
              {"t": 200, "op": "save", "path": "A.SchDoc", "hash": "h3"},
              {"t": 200, "op": "save", "path": "B.SchDoc", "hash": "h4"},
              {"t": 2000, "op": "tick"}]
    body = replay(tmp_path, events)
    assert body["log"][3]["dropped_pending"] is True and body["log"][4]["dropped_pending"] is False
    assert started(body) == [(2000, "B.SchDoc")]


@needs_cli
def test_unsaved_edits_drop_the_save_pull_and_waits_name_their_reason(tmp_path):
    events = [{"t": 0, "op": "save", "path": "A.PcbDoc", "hash": "h1"},
              {"t": 300, "op": "tick"},
              {"t": 800, "op": "tick", "busy": "operator typing"},
              {"t": 900, "op": "tick", "modified": ["a.pcbdoc"]}]
    log = replay(tmp_path, events)["log"]
    assert log[1]["waiting_reason"] == "debounce" and log[2]["waiting_reason"] == "operator typing"
    assert log[3]["started"] == [] and log[3]["dropped"] == [{"path": "A.PcbDoc", "reason": "unsaved edits"}] and log[3]["pending"] == 0


def test_status_text_prints_setting_error_and_note():
    from etch_for_altium.etch_cli import _status_lines
    lines = _status_lines({"documents": [
        {"path": "C:\\w\\a.PcbLib", "kind": "pcblib", "state": "failed", "error": "boom", "updated_utc": "t"},
        {"path": "C:\\w\\b.SchDoc", "kind": "schdoc", "state": "stale", "note": "unsaved edits", "updated_utc": "t"}],
        "export_on_save": {"enabled": True, "source": "default", "key": "exportOnSave", "pending": 1, "waiting_reason": "debounce"}})
    text = "\n".join(lines)
    assert "export on save: on (default; server.json exportOnSave), 1 pending, waiting: debounce" in text
    assert "error: boom" in text and "note: unsaved edits" in text


def test_doctor_warns_on_an_unusable_value():
    from etch_for_altium.etch_ops import export_on_save_check

    class Bridge:
        def sync_status(self):
            return {"export_on_save": {"enabled": True, "source": "default-invalid-value", "key": "exportOnSave"}}
    row = export_on_save_check(Bridge())
    assert row[0] == "warn" and "JSON boolean" in row[3]


def test_open_pcblib_is_read_in_place_and_menu_resources_exist():
    state = _code("LibraryStateActions.cs")
    body = state[state.index("private static Observation ObserveBundle"):state.index("internal static IServerDocument? OpenDocumentByPath")]
    assert "if (pcb && preexisting is null)" in body and "PCBLIB_OPEN_NOT_READABLE" in body
    assert "if (pcb && preexisting is null)\n                LibraryActions.ReleasePcbLibraryAfterObserve" in body
    assert "StringComparison.OrdinalIgnoreCase" in state[state.index("internal static IServerDocument? OpenDocumentByPath"):][:1200]
    # AD26 refused Link items inside this extension's menu Insertion ("Invalid class type Link for Insertion",
    # a blocking Configuration Error at startup), so the resource file stays empty: the commands are added
    # through Altium's Customize dialog (docs/IN-ALTIUM-SYNC.md). Never ship menu resources untested on a host.
    assert "Insertion" not in (ROOT / "native/managed-plugin/manifest/Etch.Plugin.rcs").read_text(encoding="utf-8")
    ins = (ROOT / "native/managed-plugin/manifest/Etch.Plugin.ins").read_text(encoding="utf-8")
    assert "EditorName        = 'Etch.Plugin'" in ins


def test_panel_events_never_throw_into_altium():
    panel = _code("EtchStatusPanel.cs")
    assert '_refresh.Tick += (_, _) => Guarded(' in panel and "SetExportOnSaveAsync" in panel
    assert "SyncFromUi(" in panel and "_settingError = null" in panel[panel.index("internal void RefreshStatus"):]
