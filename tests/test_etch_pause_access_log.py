"""The etch panel's pause switch and the plugin access log (Etch.Plugin EtchPauseCore.cs / EtchPause.cs, AccessLogCore.cs /
AccessLog.cs, EtchPanel.cs, EtchStatusPanel.cs) and their client side (X-Etch-Client, `etch log`, the doctor row, the
ETCH_PAUSED hint).

The C# test tool (native/managed-plugin/tools/EtchAccessTests) compiles the plugin's exact core files: pause policy
(mutating and self-test jobs refused with 409 ETCH_PAUSED, reads pass, persistence, fail-closed state file) and the
access-log writer (redaction, daily files, retention, never throws, reader, panel ring). The static checks pin the
wiring in the host: no route can clear the pause, the dispatcher checks it at enqueue, replay and dequeue."""
import os
from pathlib import Path
import re
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin"
SRC = PLUGIN / "src/Etch.Plugin"
TOOL = PLUGIN / "tools/EtchAccessTests/EtchAccessTests.csproj"
ENV = {**os.environ, "DOTNET_ROLL_FORWARD": "Major"}


def _read(name: str) -> str:
    return (SRC / name).read_text(encoding="utf-8")


@pytest.fixture(scope="module")
def cases() -> set[str]:
    if not shutil.which("dotnet"):
        pytest.skip("the pause/access-log cases require dotnet")
    with tool_lock(TOOL):
        result = subprocess.run(["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet"],
                                capture_output=True, text=True, timeout=600, env=ENV)
    lines = result.stdout.splitlines()
    assert any(line.endswith(" 0 failed") for line in lines), result.stdout[-4000:] + result.stderr[-2000:]
    assert result.returncode == 0, result.stdout[-4000:] + result.stderr[-2000:]
    return {line[5:] for line in lines if line.startswith("PASS ")}


@pytest.mark.parametrize("case", [
    "paused: a mutating job is refused",
    "paused: a self-test job is refused",
    "paused: a read job runs",
    "paused: changing routes are refused",
    "paused: reads, job cancel and the dialog-latch clear pass",
    "code and hint",
    "pause persists (restart reads it back)",
    "atomic write leaves no temp file",
    "malformed state file: paused (fail closed) with an error",
    "mcp with mode and label (label cleaned)",
    "targets: file paths under path/file/folder/document names only, deduplicated",
    "row never carries other parameter values",
    "row keys",
    "one file per UTC day",
    "read: newest first across days",
    "read: since",
    "append never throws (returns false)",
    "retention keeps the newest 30 day files",
    "retention drops files older than 30 days",
    "panel ring keeps the newest 500, newest first",
    "look: no theme gives the light fallback",
    "look: a throwing theme lookup gives the light fallback",
    "look: dark theme body makes a dark palette with the theme's own colours",
    "look: missing hover/selection/border in a dark theme stay dark (no light patches)",
    "look: a header colour equal to the body is replaced by a visible one",
    "look: unreadable theme text (contrast < 3) falls back to the dark default text",
    "look: theme colours arrive as COLORREF (0x00BBGGRR)",
    "tone: access-log results",
    "search: every word must match some field, case-insensitive",
    "placement: first open owed without a marker",
    "placement: marker written once means never again",
    "placement: an unreadable marker still counts as done (never reopen)",
    "clients: loopback is local (IPv4 127/8, IPv6 ::1, IPv4-mapped)",
    "clients: LAN, public, IPv6 and unknown addresses are remote",
    "clients: one row per address + client, remote first",
    "clients: 401s are one separate refused row that never trusts the header",
    "clients: no token or header text in any field",
    "clients: idle after 5 minutes, still listed",
    "clients: dropped 30 minutes after going idle",
    "clients: remote address in access-log rows",
    "clients: a request from the host's own LAN address is local",
    "pause source read back",
    "pause: an unknown change source is refused (state unchanged)",
    "pause: keyboard and code sources are recorded",
    "probe: a GET for a missing artifact is not logged; other refusals are",
])
def test_core_case_passed(cases, case):
    assert case in cases


# --------------------------------------------------------------------------- host wiring (static)

def test_no_route_or_other_caller_can_change_the_pause():
    callers = [path.name for path in SRC.glob("*.cs") if "SetFromPanel(" in path.read_text(encoding="utf-8")]
    assert sorted(callers) == ["EtchPause.cs", "EtchStatusPanel.cs"]
    assert 'EtchPause.SetFromPanel(_pause.Checked, _pause.PendingInput ?? "code")' in _read("EtchStatusPanel.cs")
    assert "if (!AutomationModule.IsUiThread)" in _read("EtchPause.cs")
    host = _read("ManagedHttpHost.cs")
    assert not re.search(r'"/v1/[^"]*pause', host, re.IGNORECASE)
    assert "SetFromPanel" not in host and "EtchPauseCore.Write" not in host


def test_dispatcher_refuses_at_enqueue_replay_and_dequeue():
    dispatcher = _read("MainThreadDispatcher.cs")
    # Enqueue and Replay share one admission method, which checks the pause.
    admit = dispatcher[dispatcher.index("private static ActionCapability AdmitAction("):]
    assert "EtchPause.RequireJobAllowed(request.Action, capability.Mutating, request.SelfTest is not null);" in admit[:1500]
    enqueue = dispatcher[dispatcher.index("internal ManagedJob Enqueue("):dispatcher.index("internal ManagedJob? Get(")]
    replay = dispatcher[dispatcher.index("internal ManagedJob Replay("):]
    assert "var capability = AdmitAction(request);" in enqueue[:300] and "var capability = AdmitAction(request);" in replay[:300]
    drain = dispatcher[dispatcher.index("private void RunJob("):]
    assert drain.index("EtchPause.RequireJobAllowed(job.Action") < drain.index("AltiumCompat.Preflight(") < drain.index("DocumentLease.Acquire(")
    complete = dispatcher[dispatcher.index("private void Complete("):]
    assert "AccessLog.RecordJob(job, mutating, outcome, milliseconds);" in complete


def test_http_host_checks_routes_logs_and_serves_the_read_only_log():
    host = _read("ManagedHttpHost.cs")
    assert host.index("Authenticate(context.Request);") < host.index("EtchPause.RequireRouteAllowed(context.Request.HttpMethod, path);")
    assert 'path == "/v1/access-log" && context.Request.HttpMethod == "GET"' in host
    assert '"/v1/access-log" &&' in host and 'path == "/v1/access-log" && context.Request.HttpMethod == "POST"' not in host
    assert "etch_pause = EtchPause.Health()" in host
    assert "AccessLog.RecordRequest(clientHeader" in host and "_dispatcher.Enqueue(request, clientHeader, remoteAddress)" in host
    # The bearer token never reaches the access log.
    log = _read("AccessLog.cs") + _read("AccessLogCore.cs")
    assert "Authorization" not in log and "Bearer" not in log


def test_panel_registration_is_guarded_and_matches_the_manifest():
    panel = _read("EtchPanel.cs")
    assert 'internal const string Name = "etch";' in panel
    assert "[MethodImpl(MethodImplOptions.NoInlining)]" in panel and "catch (Exception ex)" in panel
    ins = (PLUGIN / "manifest/Etch.Plugin.ins").read_text(encoding="utf-8")
    block = ins[ins.index("PanelInfo"):]
    assert "Name              = 'etch'" in block and "CanDockVertical   = True" in block and "CanDockHorizontal = True" in block
    module = _read("AutomationModule.cs")
    assert "EtchPanel.Register(this, client);" in module and "if (!EtchPanel.Show(_client))" in module
    assert "EtchLibrarySync.ShowPanel();" in module          # the floating window stays the fallback
    for name in ("EtchPanel.cs", "EtchStatusPanel.cs", "EtchPause.cs", "AccessLog.cs", "EtchPanelTheme.cs", "EtchPanelControls.cs", "EtchPanelLookCore.cs"):
        code = _read(name)
        for banned in ("RegisterNotificationHandler", "DispId", "MessageBox", "ShowDialog", "Utils.Show", "Process.Start"):
            assert banned not in code, (name, banned)


def test_panel_first_open_is_once_unfocused_and_guarded():
    panel = _read("EtchPanel.cs")
    first = panel[panel.index("private static string? OpenFirstTime"):]
    first = first[:first.index("\n    }\n")]
    # Visible in the main window, never activated (no focus taken); a panel the restored layout already has is left alone.
    assert "SetPanelVisibleInCurrentForm(Name, true)" in first and "SetPanelActive" not in first
    assert "GetPanelIsOpenInAnyForm(Name)" in first and "GetMainWindowHandle() == 0" in first
    assert "[MethodImpl(MethodImplOptions.NoInlining)]\n    private static string? OpenFirstTime" in panel
    idle = panel[panel.index("internal static void OnIdle"):panel.index("private static string? OpenFirstTime")]
    assert "FirstOpenOwed(marker)" in idle and "WriteMarker(marker" in idle and "catch (Exception ex)" in idle
    # No layout files are written: Altium's own saved layout decides after the first open.
    for code in (panel, _read("EtchPanelLookCore.cs")):
        assert ".TLT" not in code.upper().replace("ETCH", "") and "Desktop Layouts" not in code
    assert "EtchPanel.StartPlacement();" in _read("AutomationModule.cs") and "new System.Windows.Forms.Timer { Interval = 1000 }" in panel


def test_no_docking_hint():
    """The first open stays (floating, once, without focus); there is no docking hint and no floating detection."""
    content = _read("EtchStatusPanel.cs") + _read("EtchPanelControls.cs") + _read("EtchPanel.cs") + _read("EtchPanelLookCore.cs")
    for gone in ("EtchHintBar", "RefreshHint", "FinishHint", "HintOwed", "IsFloating", "hint_done", "next to Properties"):
        assert gone not in content, gone
    assert "SetPanelVisibleInCurrentForm(Name, true)" in _read("EtchPanel.cs")


def test_refresh_updates_lists_in_place_and_details_hide():
    content = _read("EtchStatusPanel.cs")
    assert "_list.Items.Clear()" not in content and "_clients.Items.Clear()" not in content
    assert content.count("EtchListSync.Same(") == 2 and "_pauseNote.Invalidate();\n" not in content
    details = content[content.index("private void ShowRowDetails()"):content.index("// Connected clients:")]
    assert "EtchPanelLookCore.RowDetailsVisible(" in details and "_copyRow.Visible = visible;" in details
    assert "Keys.Escape" in content and "_log.SelectedItems.Clear();" in content
    assert "if (_bodyHeight == value) return;" in _read("EtchPanelControls.cs")

def test_every_request_feeds_the_client_table():
    host = _read("ManagedHttpHost.cs")
    final = host[host.index("// The panel's \"Connected clients\" table"):]
    assert final.index("EtchClients.Seen(remoteAddress, clientHeader, refusedStatus is 401 or 403, refusedCode);") < final.index("AccessLog.RecordRequest(")
    assert "remote: remoteAddress" in final
    clients = _read("EtchClients.cs")
    assert "Task.WhenAny(lookup, Task.Delay(TimeSpan.FromSeconds(2)))" in clients    # reverse DNS never blocks
    for name in ("EtchClients.cs", "EtchClientsCore.cs"):
        code = _read(name)
        assert "Authorization" not in code and "BearerToken" not in code


def test_panel_colours_come_from_altium_theme():
    theme = _read("EtchPanelTheme.cs")
    assert "GlobalVars.UIThemeManager?.CurrentUITheme()" in theme and "theme.GetThemeColor(name, out var value) ?" in theme
    assert "[MethodImpl(MethodImplOptions.NoInlining)]" in theme
    content = _read("EtchStatusPanel.cs")
    assert "Color.OrangeRed" not in content and "ApplyAltiumColours();" in content
    # The theme is re-read on the refresh tick, so switching light/dark updates an open panel.
    refresh = content[content.index("internal void RefreshStatus()\n    {"):]
    assert refresh[:refresh.index("}")].count("ApplyAltiumColours();") == 1


def test_panel_refreshes_only_while_visible_and_at_most_once_a_second():
    content = _read("EtchStatusPanel.cs")
    assert "new() { Interval = 1000 }" in content
    assert "if (Visible && IsHandleCreated) RefreshStatus();" in content
    assert "if (version == _shownLogVersion && filter == _shownFilter" in content


# --------------------------------------------------------------------------- client side

def test_client_header(monkeypatch):
    from etch_for_altium import managed_bridge
    monkeypatch.delenv("ETCH_CLIENT_KIND", raising=False)
    monkeypatch.delenv("ETCH_CLIENT_LABEL", raising=False)
    assert managed_bridge.client_header() == "cli"
    monkeypatch.setenv("ETCH_CLIENT_KIND", "mcp")
    monkeypatch.setenv("ETCH_MCP_ACCESS", "read-only")
    monkeypatch.setenv("ETCH_CLIENT_LABEL", "night agent;rm")
    assert managed_bridge.client_header() == "mcp; mode=read-only; label=night agentrm"


def test_access_log_route_and_table(monkeypatch):
    from etch_for_altium.managed_bridge import ManagedBridge
    from etch_for_altium.etch_cli import _access_log_lines
    seen = []
    monkeypatch.setattr(ManagedBridge, "_request", lambda self, method, path, *a, **k: seen.append((method, path)) or {"rows": []})
    ManagedBridge.access_log(ManagedBridge.__new__(ManagedBridge), 20, "2026-12-05T10:00:00Z")
    assert seen == [("GET", "/v1/access-log?limit=20&since=2026-12-05T10%3A00%3A00Z")]
    lines = _access_log_lines({"paused": True, "rows": [{"time_utc": "2026-12-05T10:00:00+00:00", "client": "mcp", "action": "pcb.rules.apply",
                                                          "kind": "change", "result": "ETCH_PAUSED", "duration_ms": 3, "targets": ["C:\\w\\b.PcbDoc"]}]})
    assert "PAUSED" in lines[0] and "pcb.rules.apply" in lines[1] and "ETCH_PAUSED" in lines[1] and lines[1].endswith("b.PcbDoc")
    assert _access_log_lines({"rows": []}) == ["access log is empty"]
    remote = _access_log_lines({"rows": [{"time_utc": "t", "client": "mcp", "action": "a", "kind": "read", "result": "ok", "remote": "192.0.2.1"},
                                         {"time_utc": "t", "client": "cli", "action": "a", "kind": "read", "result": "ok", "remote": "127.0.0.1"}]})
    assert "mcp @192.0.2.1" in remote[0] and "@" not in remote[1]


def test_artifact_requests_send_the_client_header(monkeypatch, tmp_path):
    """Upload, raw read and streamed download name the client too (they showed as "other" in the panel)."""
    from etch_for_altium import managed_bridge
    from etch_for_altium.managed_bridge import ManagedBridge
    monkeypatch.setenv("ETCH_CLIENT_KIND", "mcp")
    monkeypatch.setenv("ETCH_MCP_ACCESS", "restricted")
    seen = []

    class Response:
        headers = {"X-Etch-Artifact-Sha256": "0" * 64}
        def __enter__(self): return self
        def __exit__(self, *a): return False
        def read(self, *a): return b"" if a else b'{"ok": true}'

    def fake_urlopen(self, request, timeout):
        seen.append({key.lower(): value for key, value in request.header_items()})
        return Response()

    bridge = ManagedBridge.__new__(ManagedBridge)
    for name, value in (("base_url", "https://127.0.0.1:8766"), ("token", "t"), ("instance_id", None), ("timeout_s", 5)):
        object.__setattr__(bridge, name, value)   # frozen dataclass: set fields without its constructor (no env needed)
    monkeypatch.setattr(ManagedBridge, "_urlopen", fake_urlopen)
    monkeypatch.setattr(ManagedBridge, "_route_signed_headers", lambda self, *a: {})
    source = tmp_path / "a.bin"
    source.write_bytes(b"x")
    bridge.upload_artifact(source, "C:\\w\\a.bin")
    bridge._request_bytes("/v1/ui/snapshot.png")
    try:
        bridge._request_to_file("/v1/artifacts/content?path=x", tmp_path / "out.bin", expected_sha256="1" * 64)
    except Exception:
        pass   # the fake body does not hash to the expected value; only the request headers matter here
    assert len(seen) == 3
    assert all(headers.get("x-etch-client") == managed_bridge.client_header() == "mcp; mode=restricted" for headers in seen), seen


def test_expected_artifact_probes_are_not_logged():
    core = _read("AccessLogCore.cs")
    assert 'string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && code == "ARTIFACT_NOT_FOUND"' in core
    host = _read("ManagedHttpHost.cs")
    assert "!AccessLogCore.IsExpectedProbe(context.Request.HttpMethod, refusedCode)" in host


def test_pause_change_source_is_recorded():
    controls = _read("EtchPanelControls.cs")
    assert 'PendingInput = "mouse"; base.OnMouseUp(mevent); PendingInput = null;' in controls
    assert 'PendingInput = "keyboard"; base.OnKeyUp(kevent); PendingInput = null;' in controls
    content = _read("EtchStatusPanel.cs")
    assert 'EtchPause.SetFromPanel(_pause.Checked, _pause.PendingInput ?? "code");' in content
    pause = _read("EtchPause.cs")
    assert "EtchPauseCore.Write(StatePath, paused, now, via);" in pause and '"panel.pause.on" : "panel.pause.off"' in pause
    assert "changed_via = state.ChangedVia" in pause


def test_doctor_row_and_job_hint():
    from etch_for_altium.etch_ops import pause_check
    from etch_for_altium.etch_daily import error_hint
    from etch_for_altium.managed_bridge import ManagedBridgeError
    assert pause_check({})[0] == "ok"
    assert pause_check({"etch_pause": {"paused": False}})[0] == "ok"
    status, name, detail, hint = pause_check({"etch_pause": {"paused": True}})
    assert (status, name) == ("warn", "pause") and "PAUSED" in detail and "etch panel" in detail and "Pause changes by agents" in hint
    error = ManagedBridgeError(409, {"error": {"code": "ETCH_PAUSED", "message": "x"}})
    assert error_hint(error).startswith("etch changes are paused by the user in Altium's etch panel; reads still work")


@pytest.mark.parametrize("case", [
    "progress: no ETA before 3 samples over 2 s",
    "progress: ETA once there are 3 samples over 2 s",
    "progress: steady rate gives a sane ETA",
    "progress: smoothing damps a one-sample burst",
    "progress: unknown total shows the count, an indeterminate bar and no ETA",
    "progress: a stalled count drops the ETA and flags it",
    "progress: a short pause is not a stall",
    "progress: a clock jump backwards never gives NaN or a negative ETA, and estimating continues",
    "progress: a clock jump forwards stays finite",
    "progress: reports are published at most ~4 times per second",
    "progress: the last report becomes visible once the window has passed",
    "progress: a phase without a count resets to indeterminate",
    "progress: a finished count gives ETA 0",
    "progress: reporting never throws (throwing clock, NaN, throwing callback)",
    "progress: concurrent reporters and a reader are safe",
    "progress: a report costs well under a microsecond on average",
    "progress text: count, ETA and elapsed",
    "progress text: timing shows waiting while stalled",
    "progress api: running job fields",
    "progress api: queued job shows its place",
    "progress api: finished jobs carry no progress",
    "progress api: a running job before its first report",
    "activity trail: one line per step change, then the end",
    "activity trail: time, elapsed and count fields",
    "activity trail: bounded lines and labels, end always written",
    "activity trail: a failing writer never throws into the job",
    "progress facade: a batch keeps its own count; nested reports become the detail",
    "progress facade: dispatch/idle activity is ignored",
    "progress facade: a throwing sink never reaches the action",
    "progress rows: client text",
    "progress rows: fade and blend",
    "progress rows: the indeterminate block stays inside the bar",
    "columns: wide panel shows all, Targets takes the spare",
    "columns: no hideable column is ever shown narrower than readable (dropped instead)",
    "columns: a hidden Targets column gets no spare width; Action takes it",
    "columns: very narrow keeps Time, Action, Result only",
    "details: shown only for a selected row",
    "lists: an unchanged refresh touches no row",
    "lists: only changed rows are touched, in place",
    "lists: shorter list removes from the end",
    "remote: amber (the theme's warning colour), local green, refused red",
])
def test_job_progress_core_case_passed(cases, case):
    """Job progress model (JobProgressCore.cs / JobProgress.cs): ETA math, rate limit, thread safety, API shape."""
    assert case in cases
