"""The plugin's per-feature Altium compatibility gate (Etch.Plugin AltiumSurfaceProbe.cs, AltiumCompatCore.cs, AltiumCompat.cs).

The C# test tool (native/managed-plugin/tools/AltiumSurfaceProbeTests) compiles the plugin's exact probe and gate-core
sources. Its core cases always run (record matching, the dispatcher's 409 decisions, the self-test path rule, the
maintainer list, Ed25519 against RFC 8032). With the static Altium copies it also builds Etch.Plugin (which builds
Etch.Worker) and probes both embedded surface manifests against 26.10.1.5 and 26.12.2.9 (metadata only), then mutated
manifests. The static checks pin the wiring in the host (dispatcher preflight before any lease, the job request field,
the routes, the daily upgrade gate without the build-stamp block)."""
import os
from pathlib import Path
import shutil
import subprocess

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin"
SRC = PLUGIN / "src/Etch.Plugin"
TOOL = PLUGIN / "tools/AltiumSurfaceProbeTests/AltiumSurfaceProbeTests.csproj"
STATIC = Path.home() / "altium-static"
ALTIUMS = [STATIC / "26.10.1.5/System", STATIC / "26.12.2.9/System"]
ENV = {**os.environ, "DOTNET_ROLL_FORWARD": "Major"}


def _desktop_ref() -> list[str]:
    packs = sorted((Path.home() / ".nuget/packages/microsoft.windowsdesktop.app.ref").glob("8.*/ref/net8.0"))
    return ["--desktop-ref", str(packs[-1])] if packs else []


def _run_tool(*args: str) -> set[str]:
    result = subprocess.run(["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet", "--", *args],
                            capture_output=True, text=True, timeout=600, env=ENV)
    lines = result.stdout.splitlines()
    assert any(line.endswith(" 0 failed") for line in lines), result.stdout[-4000:] + result.stderr[-2000:]
    assert result.returncode == 0, result.stdout[-4000:] + result.stderr[-2000:]
    return {line[5:] for line in lines if line.startswith("PASS ")}


@pytest.fixture(scope="module")
def core():
    if not shutil.which("dotnet"):
        pytest.skip("the compatibility gate cases require dotnet")
    return _run_tool()


@pytest.fixture(scope="module")
def probed():
    if not shutil.which("dotnet") or not all(path.is_dir() for path in ALTIUMS):
        pytest.skip("probing the real manifests requires dotnet and ~/altium-static/26.10.1.5 + 26.12.2.9")
    build = subprocess.run(["dotnet", "build", str(PLUGIN / "src/Etch.Plugin/Etch.Plugin.csproj"), "-c", "Release",
                            f"-p:AltiumSystem={ALTIUMS[0]}", "-p:EnableWindowsTargeting=true", "-p:NuGetAudit=false",
                            "--ignore-failed-sources", "-v", "q", "-nologo"], capture_output=True, text=True, timeout=900, env=ENV)
    assert build.returncode == 0, build.stdout[-3000:]
    manifests = [PLUGIN / f"src/{project}/bin/Release/net8.0-windows/Etch.AltiumSurface.json" for project in ("Etch.Plugin", "Etch.Worker")]
    args = [arg for path in manifests for arg in ("--manifest", str(path))] + [arg for path in ALTIUMS for arg in ("--altium", str(path))]
    return _run_tool(*args, *_desktop_ref())


@pytest.mark.parametrize("case", [
    "record applies on exact version and module hashes",
    "record for another version does not apply",
    "record with a different module hash does not apply",
    "record without module hashes does not apply",
    "qualification: selftest wins over manual, other builds ignored, unknown family unqualified",
    "maintainer wildcard qualifies every family",
    "a maintainer record of another etch version qualifies nothing on this etch",
    "a maintainer record of this etch version qualifies",
    "self-test and manual records of another etch version still qualify the build",
    "incompatible read is refused 409 ALTIUM_SURFACE_INCOMPATIBLE with hint",
    "incompatible write is refused even when qualified",
    "read in an unqualified family runs",
    "write in an unqualified family is refused 409 ALTIUM_FAMILY_UNQUALIFIED with the contract hint",
    "write in a qualified family runs",
    "self-test write inside its work dir runs",
    "self-test write outside its work dir is refused",
    "incompatible host refuses everything but ping/worker status",
    "self test: every path inside the work dir",
    "self test: one path outside refuses",
    "self test: a job without a path refuses",
    "self test: '..' escapes refuse",
    "self test: UNC paths refuse",
    "self test: a sibling prefix is not inside",
    "self test: the work dir must be an upgrade-check folder directly under the canary root",
    "self test: a named instance uses its own canary folder",
    "self test: cleanup clears read-only files (git objects) before deleting the work dir",
    "maintainer list: the exact entry qualifies its families",
    "maintainer list: another etch version, surface or a module subset gives nothing",
    "Ed25519 verifies RFC 8032 test vectors 1 and 2",
    "Ed25519 rejects a changed message, signature or key",
    "the shipped update key parses as an Ed25519 public key",
    "records document round-trips with sorted keys",
    "notice: an unqualified new build gets the one line with counts and the three ways to qualify",
    "notice: none when a record qualifies the build",
    "notice: a record for another version or module set does not silence it",
    "notice: none without a UI",
    "notice: none once shown for this build",
    "notice: another module hash is another build",
    "notice: none for an unknown build (no module hashes)",
    "notice: hidden actions are counted, up to 5 named in order, and point to etch doctor",
    "notice: a failed host floor gets the short update-etch line, even on a qualified build",
    "notice: the host-floor line is remembered apart from the new-build line",
    "notice state: a missing file means nothing shown",
    "notice state: shown builds persist once each, with schema and build, and the decision honours them",
    "notice state: the write is atomic (no stage file left behind)",
    "notice state: an unreadable file counts as nothing shown and is replaced on the next write",
    "canary ledger: records uploads into a self-test work dir only",
    "canary grant: staged, unchanged files of an allowed self-test ECO job",
    "canary grant: refused for a non-self-test job and a refused marker",
    "canary grant: refused for any other action",
    "canary grant: refused outside the canary root",
    "canary grant: '..', forward-slash and sibling-prefix escapes refused",
    "canary grant: a junction or symlink on the way is refused",
    "canary grant: a pre-existing file the self test did not stage is refused",
    "canary grant: a staged file changed since staging is refused, and the worker re-checks the hash",
    "canary grant: another instance's work dir does not count",
    "canary covers: only granted paths, never with a forged work dir",
    "canary split: the worker strips the reserved key; a client sending it is detectable",
])
def test_compat_core_case_passed(core, case):
    assert case in core


@pytest.mark.parametrize("case", [
    "Etch.Plugin manifest vs 26.10.1.5: 0 incompatible",
    "Etch.Plugin manifest vs 26.12.2.9: 0 incompatible",
    "Etch.Worker manifest vs 26.10.1.5: 0 incompatible",
    "Etch.Worker manifest vs 26.12.2.9: 0 incompatible",
    "Etch.Plugin manifest vs 26.12.2.9: host compatible",
    "mutated manifest hides exactly the actions that use a broken item",
    "mutation reasons are member-missing, enum-member-missing, iid-changed, signature-changed",
    "unaffected actions keep their state",
    "an unimplemented interface member makes the host incompatible",
    "a missing Altium assembly hides exactly its actions",
    "a missing native export hides its actions (export-missing)",
    "probe time is under 300 ms",
])
def test_real_manifest_probe_case_passed(probed, case):
    assert case in probed


def _read(name: str) -> str:
    return (SRC / name).read_text(encoding="utf-8")


def test_dispatcher_runs_the_compat_preflight_before_any_lease():
    s = _read("MainThreadDispatcher.cs")
    preflight = s.index("AltiumCompat.Preflight(job.Action, capability, job.SelfTest);")
    assert preflight < s.index("job.DocumentLease = DocumentLease.Acquire(job, capability.Mutating);")
    assert preflight < s.index('writerMutex = new Mutex(false, "Local\\\\Etch.NativeWriter."')


def test_job_request_accepts_self_test_and_the_compat_routes_exist():
    s = _read("ManagedHttpHost.cs")
    assert 'JsonFields.Only(root, "job request", "action", "params", "self_test");' in s
    assert "SelfTestMarker.From(selfTestValue, parameters)" in s
    for route in ('path == "/v1/altium-compat" && context.Request.HttpMethod == "GET"',
                  'path == "/v1/altium-compat/records" && context.Request.HttpMethod == "POST"',
                  'path == "/v1/upgrade-check/cleanup" && context.Request.HttpMethod == "POST"'):
        assert route in s
    # The JSON-bodied routes are route-signed over the exact bytes the handler parses.
    assert "await ValidateRouteSignature(context.Request, path, routeBody)" in s
    # Host floor: nothing else is served when the plugin class or implemented interfaces do not fit this Altium.
    assert s.index("AltiumCompat.HostIncompatible") < s.index('path == "/v1/jobs" && context.Request.HttpMethod == "POST"')


def test_daily_upgrade_gate_no_longer_blocks_on_a_stale_build_stamp():
    s = _read("UpgradeGateActions.cs")
    assert "UPGRADE_GATE_BUILD_STALE" not in s
    assert "UPGRADE_GATE_BUILD_UNSTAMPED" in s           # an unstamped build stays refused
    assert "internal static object Run(IClient client, JsonElement parameters)" in s   # release-level gate kept


def test_capabilities_carry_the_probe_and_the_worker_compiles_the_probe():
    assert "return AltiumCompat.Apply(list);" in _read("ReloadableWorkerHost.cs")
    catalogue = _read("CapabilityCatalog.cs")
    assert '"unavailable-altium-incompatible"' in catalogue and "JsonIgnoreCondition.WhenWritingNull" in catalogue
    worker = (PLUGIN / "src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\AltiumSurfaceProbe.cs"' in worker
    plugin = (PLUGIN / "src/Etch.Plugin/Etch.Plugin.csproj").read_text(encoding="utf-8")
    assert 'LogicalName="Etch.UpdateSigningKey.pub"' in plugin


def test_qualification_records_live_beside_the_canary_receipt():
    s = _read("AltiumCompat.cs")
    assert 'Path.Combine(ServerConfig.Root, "upgrade-gate", RecordsFileName)' in s
    assert 'RecordsFileName = "altium-qualification.json"' in s


def test_new_version_notice_rides_the_existing_timer_and_never_opens_a_dialog():
    module = _read("AutomationModule.cs")
    # Driven from the dispatcher timer next to the DISPID 266 registration tick; no handler of its own.
    assert module.index("AltiumNotifications.Tick(client, _dispatcher);") < module.index("AltiumCompatNotifier.Tick(_dispatcher);")
    notifier = _read("AltiumCompatNotifier.cs")
    for banned in ("RegisterNotificationHandler", "DispId", "ShowInfo", "ShowWarning", "MessageBox", "ShowDialog", "upgrade-check", "Preflight("):
        assert banned not in notifier
    # Waits for an idle dispatcher and no latched dialog hard stop; shown at most once per process.
    assert "!dispatcher.DialogIsIdle || DialogPolicyMonitor.HardStop" in notifier and "_done = true;" in notifier
    assert 'manager.AddMessage("[Warning]", notice.Message, "etch"' in notifier
    assert "AltiumCompatNotice.MarkShown(StatePath, notice" in notifier
    assert 'Path.Combine(ServerConfig.Root, "upgrade-gate", AltiumCompatNotice.StateFileName)' in notifier
    assert "AltiumCompatNotifier.PanelLine()" in _read("EtchStatusPanel.cs")
    tool = TOOL.read_text(encoding="utf-8")
    assert 'Include="..\\..\\src\\Etch.Plugin\\AltiumCompatNotice.cs"' in tool


# --------------------------------------------------------------------------- client side (remote record hand-over)
from types import SimpleNamespace

from etch_for_altium import etch_compat, etch_upgrade
from etch_for_altium.managed_bridge import ManagedBridgeError


class _Bridge:
    def __init__(self, error: ManagedBridgeError | None = None):
        self.sent: list[tuple[str, dict]] = []
        self.error = error

    def altium_compat_record(self, body):
        self.sent.append(("record", body))
        if self.error:
            raise self.error
        return {"status": "recorded"}

    def cleanup_self_test(self, work_dir):
        self.sent.append(("cleanup", work_dir))
        if self.error:
            raise self.error
        return {"status": "removed"}


def test_push_record_sends_the_record_and_the_signed_list():
    bridge = _Bridge()
    etch_compat.push_record(bridge, {"kind": "maintainer", "by": "x", "families": ["*"], "reason": None}, signed_list=(b"{}", b"sig"))
    (_, body), = bridge.sent
    assert body == {"op": "append", "record": {"kind": "maintainer", "by": "x", "families": ["*"]},
                    "list": {"data_base64": "e30=", "signature_base64": "c2ln"}}


def test_push_record_tolerates_an_old_plugin_and_stub_bridges():
    assert etch_compat.push_record(_Bridge(ManagedBridgeError(404, {"error": {"code": "NOT_FOUND"}})), {"kind": "manual", "by": "x"}) is None
    assert etch_compat.push_record(object(), {"kind": "manual", "by": "x"}) is None
    with pytest.raises(ManagedBridgeError):
        etch_compat.push_record(_Bridge(ManagedBridgeError(409, {"error": {"code": "ALTIUM_COMPAT_SIGNATURE_INVALID"}})), {"kind": "maintainer", "by": "x"})


def test_only_remote_mode_with_the_default_file_hands_records_to_the_plugin(monkeypatch, tmp_path):
    from etch_for_altium import etch_daily
    monkeypatch.delenv(etch_compat.PATH_ENV, raising=False)
    monkeypatch.setattr(etch_daily, "_settings_or_none", lambda: SimpleNamespace(mode="remote"))
    assert etch_compat.plugin_holds_records()
    assert not etch_compat.plugin_holds_records(tmp_path / "q.json")
    assert not etch_compat.plugin_holds_records(env={etch_compat.PATH_ENV: str(tmp_path / "q.json")})
    monkeypatch.setattr(etch_daily, "_settings_or_none", lambda: SimpleNamespace(mode="local"))
    assert not etch_compat.plugin_holds_records()


def test_upgrade_check_removes_its_work_dir_on_the_host():
    logged: list[str] = []
    bridge = _Bridge()
    etch_upgrade._remove_work_dir(SimpleNamespace(bridge=bridge, root=r"C:\Etch\canaries\upgrade-check-1", log=logged.append))
    assert bridge.sent == [("cleanup", r"C:\Etch\canaries\upgrade-check-1")] and not logged
    failing = _Bridge(ManagedBridgeError(409, {"error": {"code": "UPGRADE_CHECK_WORK_DIR_BUSY"}}))
    etch_upgrade._remove_work_dir(SimpleNamespace(bridge=failing, root="r", log=logged.append))
    assert logged and "stays on the host" in logged[0]
    etch_upgrade._remove_work_dir(SimpleNamespace(bridge=object(), root="r", log=logged.append))   # old bridge: nothing


def test_bridge_routes_for_records_and_cleanup():
    from etch_for_altium import managed_bridge
    calls = []
    fake = SimpleNamespace(_request=lambda method, path, body=None, **_: calls.append((method, path, body)) or {})
    managed_bridge.ManagedBridge.altium_compat_record(fake, {"op": "append"})
    managed_bridge.ManagedBridge.cleanup_self_test(fake, "C:\\x")
    assert calls == [("POST", "/v1/altium-compat/records", {"op": "append"}), ("POST", "/v1/upgrade-check/cleanup", {"work_dir": "C:\\x"})]
    assert managed_bridge.signature_kind("POST", "/v1/altium-compat/records") == "route"


def test_self_test_canary_exemption_is_wired_host_and_worker_side():
    """Self-test canary rule: the host records etch-staged uploads, grants only exempt self-test jobs, refuses a client that
    sends the reserved key; the worker splits the grant off and ECO / design.pcb.apply skip the approval only for it."""
    src = PLUGIN / "src"
    host = (src / "Etch.Plugin/ManagedHttpHost.cs").read_text()
    assert "SelfTestCanary.Ledger.Record(artifact, expected, ServerConfig.InstanceId);" in host
    assert '"RESERVED_PARAM"' in host and "SelfTestCanaryCore.HasReserved(parameters)" in host
    assert "SelfTestCanary.WithGrant(job.Action, job.Params, job.SelfTest)" in (src / "Etch.Plugin/MainThreadDispatcher.cs").read_text()
    worker = (src / "Etch.Worker/WorkerEntry.cs").read_text()
    assert "SelfTestCanaryCore.Split(parametersJson)" in worker and "SelfTestCanaryCore.Current = null;" in worker
    assert "SelfTestCanaryCore.cs" in (src / "Etch.Worker/Etch.Worker.csproj").read_text()
    eco = (src / "Etch.Plugin/PcbEcoStateActions.cs").read_text()
    assert "SelfTestCanaryCore.CurrentCovers(pcbPath) && SelfTestCanaryCore.CurrentCovers(projectPath)" in eco
    assert "(ServerConfig.IsDailyWorkPath(pcbPath) || selfTestCanary)" in eco
    pcb = (src / "Etch.Plugin/DesignPcbStateActions.cs").read_text()
    assert "var attribution = selfTestCanary || candidateTarget ? null : ApprovalAttributionActions.Require(parameters, freshPlan);" in pcb
    assert "if (!selfTestCanary && !candidateTarget && input.ApprovalLedgerPath is null)" in pcb
