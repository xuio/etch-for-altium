"""Per-instance host build ("host pin"): the rules the registered Etch.Plugin applies at Altium start (parse, verify,
resolve) and the single active-host rule used where code looks up "the" Etch.Plugin assembly. Driven through
ProviderDataCli locally; the Windows-only loader (HostPin.cs) calls the same HostPinCore functions."""
from __future__ import annotations

import hashlib
import json
import os
import shutil
import subprocess
import sys
import types
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
SRC = ROOT / "native/managed-plugin/src"
SHA_A = "a" * 64
REGISTERED = "C:\\ProgramData\\Altium\\Altium Designer {X}\\Extensions\\Etch.Plugin-releases\\20261207-183834-cec76c07f196"
PINNED = "C:\\ProgramData\\Etch\\host-builds\\20261208-221500-0123456789ab"
SHADOW = "C:\\ProgramData\\Etch\\Plugin\\instances\\par8\\worker\\shadow\\00000001-d6983ca16bd1-x"


def cli(verb: str, tmp_path: Path, values: dict) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / f"{verb}-input.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), verb, "--input", str(path)], text=True))


def pin(instance: str = "par8", release: str = "r1", host: str = SHA_A, provider: str = SHA_A, **extra) -> dict:
    return {"schema": "org.etch.host-pin", "instance_id": instance, "release_id": release,
            "host_sha256": host, "provider_sha256": provider, "installed_utc": "2026-12-08T22:00:00Z", **extra}


def test_parse_accepts_a_well_formed_pin(tmp_path):
    assert cli("host-pin-parse", tmp_path, {"instance_id": "par8", "pin": pin()}) == {"release_id": "r1", "host_sha256": SHA_A}


@pytest.mark.parametrize("bad, word", [
    (pin() | {"schema": "org.etch.other"}, "schema"),
    (pin(instance="par7"), "instance"),
    (pin(release=".."), "release_id"),
    (pin(release="a\\b"), "release_id"),
    (pin(release=""), "release_id"),
    (pin(host="A" * 64), "SHA-256"),
    (pin(provider="abc"), "SHA-256"),
    ({k: v for k, v in pin().items() if k != "provider_sha256"}, "SHA-256"),
])
def test_parse_refuses_any_other_pin(tmp_path, bad, word):
    out = cli("host-pin-parse", tmp_path, {"instance_id": "par8", "pin": bad})
    assert "release_id" not in out and word in out["error"]


def build(tmp_path: Path, release: str = "r1", instance: str = "par8", host: bytes = b"host", provider: bytes = b"provider",
          pin_host: str | None = None, pin_provider: str | None = None) -> dict:
    pins, builds = tmp_path / "host-pins", tmp_path / "host-builds"
    folder = builds / release
    folder.mkdir(parents=True, exist_ok=True)
    pins.mkdir(exist_ok=True)
    (folder / "Etch.Plugin.dll").write_bytes(host)
    (folder / "Etch.ProviderData.dll").write_bytes(provider)
    values = pin(instance, release, pin_host or hashlib.sha256(host).hexdigest(), pin_provider or hashlib.sha256(provider).hexdigest())
    (pins / f"{instance}.json").write_text(json.dumps(values), encoding="utf-8")
    return {"instance_id": instance, "pin_root": str(pins), "build_root": str(builds)}


def test_resolve_without_pin_keeps_the_registered_build(tmp_path):
    args = build(tmp_path)
    assert cli("host-pin-resolve", tmp_path, args | {"instance_id": "par7"}) == {"state": "none"}
    assert cli("host-pin-resolve", tmp_path, args | {"pin_root": str(tmp_path / "absent")}) == {"state": "none"}


def test_resolve_verified_pin(tmp_path):
    args = build(tmp_path)
    assert cli("host-pin-resolve", tmp_path, args) == {"state": "pinned", "release_id": "r1", "folder": str(tmp_path / "host-builds" / "r1")}


def test_resolve_refuses_sha256_mismatch_of_either_assembly(tmp_path):
    out = cli("host-pin-resolve", tmp_path, build(tmp_path, pin_host="b" * 64))
    assert out == {"error": "Etch.Plugin.dll does not match the host pin SHA-256"}
    out = cli("host-pin-resolve", tmp_path, build(tmp_path, pin_provider="b" * 64))
    assert out == {"error": "Etch.ProviderData.dll does not match the host pin SHA-256"}
    # A build file replaced after install (same pin) is refused too.
    args = build(tmp_path)
    (tmp_path / "host-builds" / "r1" / "Etch.Plugin.dll").write_bytes(b"tampered")
    assert "does not match" in cli("host-pin-resolve", tmp_path, args)["error"]


def test_resolve_refuses_missing_build_files_and_bad_pins(tmp_path):
    args = build(tmp_path)
    (tmp_path / "host-builds" / "r1" / "Etch.ProviderData.dll").unlink()
    assert "missing" in cli("host-pin-resolve", tmp_path, args)["error"]
    args = build(tmp_path, release="r2")
    (tmp_path / "host-pins" / "par8.json").write_text(json.dumps(pin(release="r-absent")), encoding="utf-8")
    assert "missing" in cli("host-pin-resolve", tmp_path, args)["error"]
    (tmp_path / "host-pins" / "par8.json").write_text("{not json", encoding="utf-8")
    assert "not valid JSON" in cli("host-pin-resolve", tmp_path, args)["error"]


@pytest.mark.skipif(os.name == "nt", reason="symlinks need privileges on Windows")
def test_resolve_never_follows_links(tmp_path):
    args = build(tmp_path)
    builds = tmp_path / "host-builds"
    (builds / "r1").rename(builds / "real")
    (builds / "r1").symlink_to(builds / "real", target_is_directory=True)
    assert "link or junction" in cli("host-pin-resolve", tmp_path, args)["error"]
    args = build(tmp_path, release="r3")
    pins = tmp_path / "host-pins"
    (pins / "par8.json").rename(tmp_path / "elsewhere.json")
    (pins / "par8.json").symlink_to(tmp_path / "elsewhere.json")
    assert "link or junction" in cli("host-pin-resolve", tmp_path, args)["error"]


def loaded(*hosts: tuple[str, str | None]) -> list[dict]:
    rows = [{"name": "Etch.Worker", "location": SHADOW + "\\Etch.Worker.dll"}]
    return rows + [{"name": "Etch.Plugin", "location": path + "\\Etch.Plugin.dll", **({"context": ctx} if ctx else {})} for path, ctx in hosts]


def test_locator_with_two_plugin_copies_uses_the_pinned_host(tmp_path):
    rows = loaded((REGISTERED, "Default"), (PINNED, "etch-host-pin"))
    existing = [REGISTERED + "\\dialog-policy-registry.json", PINNED + "\\dialog-policy-registry.json"]
    started = {"loaded": rows, "existing": existing, "pin_active": True}
    assert cli("dialog-registry-locate", tmp_path, started)["path"] == PINNED + "\\dialog-policy-registry.json"
    # The pinned build's registry must exist itself; the registered build's registry is never a fallback for it.
    assert cli("dialog-registry-locate", tmp_path, {**started, "existing": existing[:1]})["path"] is None


def test_locator_ignores_a_pinned_copy_whose_start_failed(tmp_path):
    # The pinned copy is loaded but its server module was never created (pin_active false): the registered build runs,
    # so its registry is the one, never the pinned build's, and the two copies are not an ambiguity.
    rows = loaded((REGISTERED, "Default"), (PINNED, "etch-host-pin"))
    existing = [REGISTERED + "\\dialog-policy-registry.json", PINNED + "\\dialog-policy-registry.json"]
    assert cli("dialog-registry-locate", tmp_path, {"loaded": rows, "existing": existing})["path"] == existing[0]
    assert cli("dialog-registry-locate", tmp_path, {"loaded": rows, "existing": existing, "pin_active": False})["path"] == existing[0]


def test_locator_still_refuses_two_unpinned_copies(tmp_path):
    rows = loaded((REGISTERED, "Default"), ("D:\\other", "Default"))
    existing = [REGISTERED + "\\dialog-policy-registry.json", "D:\\other\\dialog-policy-registry.json"]
    assert cli("dialog-registry-locate", tmp_path, {"loaded": rows, "existing": existing})["path"] is None


def test_single_host_lookups_use_the_active_host_rule():
    # Both places that looked up "the" Etch.Plugin by name would see two copies once a pin loads: they now go through
    # HostPinCore.ActiveHosts (the rule the locator tests above drive), and the loader uses HostPinCore.Resolve.
    gate = (SRC / "Etch.Plugin/UpgradeGateActions.cs").read_text(encoding="utf-8")
    migration = (SRC / "Etch.Plugin/PcbBoardConstraintMigration.cs").read_text(encoding="utf-8")
    loader = (SRC / "Etch.Plugin/HostPin.cs").read_text(encoding="utf-8")
    assert "HostPinCore.ActiveHosts(" in gate and "HostPinCore.ActiveHosts(" in migration
    # Both pass the process-wide flag that only a successful Redirect sets, and a failed start releases its resources.
    assert "HostPinCore.PinnedHostActive)" in gate and "HostPinCore.PinnedHostActive)" in migration
    assert loader.index("SetData(HostPinCore.ActiveDataKey, true)") < loader.index("return module;")
    assert "AbandonPinned(pinned)" in loader
    assert 'SingleOrDefault(value =>\n            string.Equals(value.GetName().Name, "Etch.Plugin"' not in gate
    assert "HostPinCore.Resolve(id, HostPinCore.PinRoot, HostPinCore.BuildRoot)" in loader
    assert "File.ReadAllBytes(pinPath)" not in loader


# --- install path (Python side runs here; the PowerShell runs on the host, so its shape is checked as text) ---

from etch_for_altium import etch_ops  # noqa: E402

WINDOWS = ROOT / "windows"


def remote_deploy(monkeypatch, settings="https://10.0.0.5:8766/instances/par8", **kwargs) -> list[list[str]]:
    calls: list[list[str]] = []

    def run(command):
        calls.append(command)
        return "ETCH_STAGING=C:\\Users\\a\\.etch-dev-staging\\ab\n" if len(calls) == 1 else '{"status": "installed"}'
    monkeypatch.setattr(etch_ops, "_run", run)
    monkeypatch.setattr(etch_ops, "_dev_archive", lambda path: Path(path).write_bytes(b""))
    monkeypatch.setattr(etch_ops, "_settings_url", lambda: settings)
    monkeypatch.setattr(etch_ops.etch_platform, "require_tool", lambda *args: None)
    etch_ops.dev_deploy("install", target="u@h", **kwargs)
    return calls


def test_dev_install_for_a_named_instance_passes_instance_and_previous(monkeypatch):
    run = next(" ".join(c) for c in remote_deploy(monkeypatch, instance_id="par8") if "-File" in " ".join(c))
    assert "etch-dev-install-host.ps1" in run and " -InstanceId par8" in run and "-Previous" not in run
    assert "-BaseUri https://10.0.0.5:8766/instances/par8" in run
    run = next(" ".join(c) for c in remote_deploy(monkeypatch, instance_id="par8", previous=True) if "-File" in " ".join(c))
    assert " -InstanceId par8 -Previous" in run


def test_dev_install_default_stays_the_shared_install(monkeypatch):
    run = next(" ".join(c) for c in remote_deploy(monkeypatch) if "-File" in " ".join(c))
    assert "-InstanceId" not in run and "-Previous" not in run


@pytest.mark.parametrize("mode, instance", [("install", "default"), ("reload", "par8")])
def test_previous_only_with_a_named_instance_install(mode, instance):
    with pytest.raises(ValueError, match="--previous"):
        etch_ops.dev_deploy(mode, target="u@h", instance_id=instance, previous=True)


def test_cli_dev_install_has_previous_flag():
    cli_source = (ROOT / "src/etch_for_altium/etch_cli.py").read_text(encoding="utf-8")
    assert 'dev_p.add_argument("--previous", action="store_true"' in cli_source and "previous=args.previous" in cli_source


def host_build(**values) -> dict:
    return {"host_build": {"release_id": "shared-r", "source": "shared", "registered_release_id": "shared-r",
                           "pin": None, "instance_pins": {}} | values}


def test_doctor_host_build_row():
    assert etch_ops.host_build_check({}) is None
    assert etch_ops.host_build_check(host_build())[:3] == ("ok", "host build", "shared-r (shared)")
    pinned = host_build(release_id="pin-r", source="instance-pin", pin={"release_id": "pin-r", "loaded": True, "error": None},
                        instance_pins={"par8": "pin-r"})
    status, _, detail, _ = etch_ops.host_build_check(pinned)
    assert status == "warn" and "par8 pin-r" in detail and "shared shared-r" in detail
    # Another instance pinned, this one shared: mixed builds are allowed (warn), never fail.
    assert etch_ops.host_build_check(host_build(instance_pins={"par3": "pin-r"}))[0] == "warn"
    # A pin of this instance that did not load: the instance silently runs the shared build -> fail.
    failed = host_build(pin={"release_id": "pin-r", "loaded": False, "error": "Etch.Plugin.dll does not match the host pin SHA-256"},
                        instance_pins={"par8": "pin-r"})
    status, _, detail, _ = etch_ops.host_build_check(failed)
    assert status == "fail" and "SHA-256" in detail and "shared build shared-r" in detail
    unreadable = host_build(pin={"release_id": None, "loaded": False, "error": "host pin is not valid JSON"}, instance_pins={"par8": None})
    assert etch_ops.host_build_check(unreadable)[0] == "fail"
    assert etch_ops.host_build_check(host_build(instance_pins={"par3": None}))[0] == "warn"


def test_install_plugin_instance_path_leaves_registry_and_other_instances_alone():
    text = (WINDOWS / "install-plugin.ps1").read_text(encoding="utf-8")
    block = text[text.index("if($InstanceId){\n    # Host pin paths"):text.index("$dllSource=$hostSource")]
    install = text[text.index("if($InstanceId){\n    Assert-EtchRegisteredHostReadsPins"):text.index("$extensionRoot = Join-Path")]
    assert "if (-not $InstanceId -and (Get-Process -Name X2" in text
    for part in (block, install):
        assert "$xml.Save" not in part and "XmlWriter" not in part and "Stop-Process" not in part
    # Same paths and schema as HostPinCore; the old pin is kept; the build is verified before the pin is written.
    assert "'host-pins'" in block and "'host-builds'" in block and '"$InstanceId.previous.json"' in block
    assert "schema='org.etch.host-pin'" in install and "provider_sha256=$providerHash" in install
    assert install.index("does not match its source") < install.index("Write-EtchTextNoFollow $pinPath")
    assert "Write-EtchInstanceWorker $folder" in install and "Copy-EtchFileNoFollow" in install


def test_dev_install_instance_path_stops_only_that_instance():
    text = (WINDOWS / "etch-dev-install-host.ps1").read_text(encoding="utf-8")
    assert "if (-not $InstanceId -and @(Get-Process -Name X2" in text
    stop = text[text.index("if ($InstanceId) {\n        # Only this instance's X2"):text.index("$deadline = (Get-Date).AddSeconds(30)")]
    instance_branch = stop[:stop.index("} else {")]
    assert "Stop-Process -Id $instanceProcessId" in instance_branch and "Get-Process -Name X2" not in instance_branch
    assert '$launchTask = "EtchInstance-$InstanceId"' in text and "$keysTarget = @{ Path = @($instanceConfig) }" in text
    # The process to stop is read from the instance's own health before anything is unpacked.
    assert text.index("$instanceProcessId = [int]$before.process_id") < text.index("tar -xzf")
    assert "$health.host_build.source -eq 'instance-pin'" in text and "@instanceArgs" in text


def test_install_release_passes_instance_through_and_keeps_shared_state():
    text = (WINDOWS / "install-release.ps1").read_text(encoding="utf-8")
    assert "-not $StageOnly -and -not $InstanceId -and (Get-Process -Name X2" in text
    assert text.index("if($InstanceId){\n            # One instance's host build only") < text.index("configure-managed-http-listener.ps1') `")
    assert "@instanceArgs" in text


def test_instance_install_refuses_when_the_registered_build_cannot_read_pins():
    # The pin is honoured only by a registered Etch.Plugin.dll with the pin loader; 1.8.4 and older ignore it.
    plugin = (WINDOWS / "install-plugin.ps1").read_text(encoding="utf-8")
    install = plugin[plugin.index("if($InstanceId){\n    Assert-EtchRegisteredHostReadsPins"):plugin.index("$extensionRoot = Join-Path")]
    assert install.index("Assert-EtchRegisteredHostReadsPins") < install.index("New-EtchDirectoryNoLink $folder")
    swap = plugin[plugin.index("        if($previousPin){"):plugin.index("        if(-not $currentPin){\n")]
    assert swap.index("Assert-EtchRegisteredHostReadsPins") < swap.index("Write-EtchFileNoFollow $pinPath")
    assert "No pin was written." in plugin
    # The dev install refuses from the running instance's health before any process is stopped or anything unpacked.
    dev = (WINDOWS / "etch-dev-install-host.ps1").read_text(encoding="utf-8")
    guard = dev.index("$before.PSObject.Properties['host_build']")
    assert guard < dev.index("tar -xzf") < dev.index("Stop-Process -Id $instanceProcessId")
    assert "-not $Previous -and $null -eq $before.PSObject.Properties['host_build']" in dev


def test_dev_install_refuses_a_registered_build_that_never_loads_a_pin():
    # HOSTPIN-LOAD (par2): a registered build from before HOSTPIN-NONDEFAULT that Altium loads outside the default
    # load context takes itself for the pinned copy: it never loads the pin and reports source instance-pin, no
    # registered build and no load_context. A per-instance install cannot fix that (only the registered build reads
    # the pin), so the dev install refuses from health before any process is stopped.
    dev = (WINDOWS / "etch-dev-install-host.ps1").read_text(encoding="utf-8")
    guard = dev.index("$before.host_build.PSObject.Properties['load_context']")
    assert guard < dev.index("tar -xzf") < dev.index("Stop-Process -Id $instanceProcessId")
    line = dev[dev.rindex("\n", 0, guard):dev.index("\n", guard)]
    for part in ("-not $Previous", "$before.host_build.source -eq 'instance-pin'", "-not $before.host_build.registered_release_id",
                 "outside the default load context", "do one shared install", "No process was stopped."):
        assert part in line, part


@pytest.mark.parametrize("settings, instance, expected", [
    (None, "par8", "-BaseUri https://h:8766/instances/par8"),
    ("https://10.0.0.5:8766", "par8", "-BaseUri https://10.0.0.5:8766/instances/par8"),
    ("https://10.0.0.5:8766/instances/par2", "par8", "-BaseUri https://10.0.0.5:8766/instances/par8"),
    ("https://10.0.0.5:8766/instances/par8", "default", "-BaseUri https://10.0.0.5:8766 "),
])
def test_dev_install_probes_the_named_instance_url(monkeypatch, settings, instance, expected):
    # A host root URL answers as 'default': a named-instance install must probe /instances/<id> (else it refuses).
    calls = remote_deploy(monkeypatch, settings=settings, instance_id=instance)
    run = next(" ".join(c) for c in calls if "-File" in " ".join(c)) + " "
    assert expected in run


@pytest.mark.parametrize("settings, instance, expected", [
    ("http://127.0.0.1:8766", "par8", "http://127.0.0.1:8766/instances/par8"),
    ("http://127.0.0.1:8766/instances/par2", "par8", "http://127.0.0.1:8766/instances/par8"),
    (None, "par8", "http://127.0.0.1:8766/instances/par8"),
    ("http://127.0.0.1:8766/instances/par2", "default", "http://127.0.0.1:8766"),
    (None, "default", None),
])
def test_local_dev_install_probes_the_named_instance_url(monkeypatch, tmp_path, settings, instance, expected):
    # Local mode runs the real _dev_deploy_local up to PowerShell; only the PowerShell call is faked.
    from etch_for_altium import etch_platform
    calls = []
    monkeypatch.setattr(etch_ops, "_settings_url", lambda: settings)
    monkeypatch.setattr(etch_platform, "run_powershell", lambda script, *, file, arguments, timeout=None: calls.append(arguments)
                        or types.SimpleNamespace(returncode=0, stdout='{"status": "installed"}', stderr=""))
    etch_ops._dev_deploy_local("etch-dev-install-host.ps1", str(tmp_path / "incoming"), instance)
    args = calls[0]
    assert (args[args.index("-BaseUri") + 1] if "-BaseUri" in args else None) == expected


def test_settings_url_keeps_an_instance_path(monkeypatch):
    for url, kept in (("https://h:8766/instances/par8/", "https://h:8766/instances/par8"), ("https://h:8766", "https://h:8766"),
                      ("https://h:8766/other", None)):
        monkeypatch.setattr(etch_ops.etch_daily, "load_settings", lambda u=url: type("S", (), {"url": u})())
        assert etch_ops._settings_url() == kept


def test_dev_install_never_leaves_the_named_instance_stopped():
    dev = (WINDOWS / "etch-dev-install-host.ps1").read_text(encoding="utf-8")
    stop = dev.index("Stop-Process -Id $instanceProcessId")
    # --previous without any pin refuses before the stop, so it never reaches install-plugin.ps1 with the instance down.
    assert dev.index("has no host pin to roll back") < dev.index("tar -xzf") < stop
    # One try from the stop through the --previous parse; its catch starts the instance again (driven below).
    region = restart_region(dev)
    assert region.index("try {") < region.index("Stop-Process -Id") < region.index("ConvertFrom-Json $installOutput") < region.index("\n} catch {\n")


def restart_region(dev: str) -> str:
    start = dev.index("$pinFile = if ($InstanceId)")
    return dev[start:dev.index("\n}\n", dev.index("\n} catch {\n", start) + 3) + 3]


# Each case: (fake install-plugin.ps1 body, -Previous, Get-ScheduledTask throws) -> the start must run and the message
# must name the build the pin names afterwards. Process and task cmdlets are stubbed (a fake pid and task name).
RESTART_CASES = {
    "refused": ("throw 'refused before the pin'", "$false", "$false", "its previous host build (pin: none (shared build))"),
    "pin-written": ("[IO.File]::WriteAllText($env:ETCH_HARNESS_PIN, '{\"release_id\":\"r-new\"}'); throw 'receipt write failed'",
                    "$false", "$false", "the build its pin names now (r-new; before: none (shared build))"),
    "previous-not-json": ("'not json'", "$true", "$false", "failed after the stop"),
    "task-query": ("'{}'", "$false", "$true", "its previous host build"),
}


def restart_harness(region: str) -> str:
    # Self-contained (own temp folder), so the same script runs in CI and on a Windows host by hand.
    lines = ["$ErrorActionPreference = 'Stop'", "$results = @()",
             "$root = Join-Path ([IO.Path]::GetTempPath()) ('etch-restart-harness-' + [guid]::NewGuid().ToString('N'))"]
    for name, (body, previous, task_throws, _) in RESTART_CASES.items():
        lines += [
            f"$case = Join-Path $root '{name}'; $null = New-Item -ItemType Directory -Path (Join-Path $case 'windows')",
            "Set-Content -LiteralPath (Join-Path $case 'windows\\install-plugin.ps1') -Encoding UTF8 -Value @'", body, "'@",
            "$started = @(); $env:ETCH_HARNESS_PIN = Join-Path $case 'pin.json'",
            "function Stop-Process { }", "function Get-Process { }", "function Stop-ScheduledTask { }",
            "function Start-ScheduledTask { param($TaskName) $script:started += $TaskName }",
            f"function Get-ScheduledTask {{ if ({task_throws}) {{ throw 'task query failed' }}; [pscustomobject]@{{ State = 'Ready' }} }}",
            f"$InstanceId = 'zzharness'; $instanceProcessId = 999999; $waitTask = 'EtchInstance-zzharness'; $Previous = {previous}",
            "$source = $case; $WorkRoot = $case; $releaseId = 'r-new'; $instanceArgs = @{}",
            "try {",
            region.replace("$pinFile = if ($InstanceId) {", "$pinFile = if ($InstanceId) { $env:ETCH_HARNESS_PIN } elseif ($false) {", 1),
            f"  $results += '{name}|' + ($started -join ',') + '|no error' }} catch {{ $results += '{name}|' + ($started -join ',') + '|' + $_.Exception.Message }}",
        ]
    lines += ["Remove-Item -LiteralPath $root -Recurse -Force", "$results"]
    return "\n".join(lines) + "\n"


def test_dev_install_restart_on_failure_runs(tmp_path):
    shell = shutil.which("powershell") or shutil.which("pwsh")
    if not shell:
        pytest.skip("PowerShell not available; the same harness is run on the Windows host")
    script = tmp_path / "harness.ps1"
    script.write_text(restart_harness(restart_region((WINDOWS / "etch-dev-install-host.ps1").read_text(encoding="utf-8"))), encoding="utf-8")
    rows = subprocess.check_output([shell, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(script)], text=True).splitlines()
    got = {row.split("|")[0]: row.split("|", 2) for row in rows if "|" in row}
    for name, (*_, expected) in RESTART_CASES.items():
        assert got[name][1] == "EtchInstance-zzharness" and expected in got[name][2], got[name]


PIN_MARKER = "AbandonFailedStart"
PLUGIN_DLL = ROOT / "native/managed-plugin/src/Etch.Plugin/bin/Release/net8.0-windows/Etch.Plugin.dll"


def test_pin_aware_marker_is_in_the_built_host_and_names_the_release_hook():
    # The installers decide "pin-aware" by this ASCII marker in Etch.Plugin.dll (the failed-start release hook, which
    # came with the loader and the active-host rule). Check it against a real build, not only the script text.
    plugin = (WINDOWS / "install-plugin.ps1").read_text(encoding="utf-8")
    release = (WINDOWS / "install-release.ps1").read_text(encoding="utf-8")
    assert f".Contains('{PIN_MARKER}')" in plugin and f".Contains('{PIN_MARKER}')" in release
    assert f"internal static void {PIN_MARKER}()" in (SRC / "Etch.Plugin/AutomationModule.cs").read_text(encoding="utf-8")
    if not PLUGIN_DLL.exists():
        pytest.skip("Etch.Plugin not built")
    assert PIN_MARKER.encode("ascii") in PLUGIN_DLL.read_bytes()


def test_pre_pin_builds_are_refused_before_anything_changes():
    plugin = (WINDOWS / "install-plugin.ps1").read_text(encoding="utf-8")
    checks = plugin[plugin.index("function Test-EtchHostReadsPins"):plugin.index("$RuntimeUser=Resolve-EtchRuntimeUser $RuntimeUser\n$null=Protect-EtchTree")]
    # Pinning: the build being pinned AND the registered build must be pin-aware, checked before ACLs or files change.
    instance = checks[checks.index("if($InstanceId){"):checks.index("} else {")]
    assert "Test-EtchHostReadsPins $hostSource" in instance and "Assert-EtchRegisteredHostReadsPins" in instance
    # Shared install: a pre-pin build is refused while any instance has a pin (it would drop them silently).
    shared = checks[checks.index("} else {"):]
    assert "'host-pins'" in shared and "-notmatch '\\.'" in shared and "Test-EtchHostReadsPins $hostSource" in shared
    assert plugin.index("$hostSource=Join-Path $BuildOutput") < plugin.index("if (-not $InstanceId -and (Get-Process -Name X2")
    release = (WINDOWS / "install-release.ps1").read_text(encoding="utf-8")
    assert release.index(f".Contains('{PIN_MARKER}')") < release.index("-ProtectRootsOnly -RuntimeUser")


# PowerShell harnesses on COPIES of the shared installers (scratch %ProgramData%, no Altium check, nothing elevated is
# touched): written by the tests below, run by pytest where PowerShell exists and by hand on the Windows host
# (powershell -File harness.ps1 -Copy copy.ps1). Each row: "<case>|ok|<result>" or "<case>|error|<message>".
def harness_copy(script: str, replacements: list[tuple[str, str]]) -> str:
    text = (WINDOWS / script).read_text(encoding="utf-8")
    for old, new in replacements:
        assert text.count(old) == 1, (script, old)
        text = text.replace(old, new)
    return text


RELEASE_COPY = [
    ("if(-not $StageOnly -and -not $InstanceId -and (Get-Process -Name X2 -ErrorAction SilentlyContinue)){throw 'Close Altium before activating a release.'}", ""),
    ("$programDataEtch=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch'", "$programDataEtch=$env:ETCH_HARNESS_PD"),
    ("$null=& (Get-EtchVerifiedScript $payload $manifest 'windows/install-plugin.ps1') -ProtectRootsOnly -RuntimeUser $RuntimeUser",
     "throw 'HARNESS: reached the ACL step'"),
]
# (pins present, Etch.Plugin.dll pin-aware) -> expected text in the row
RELEASE_CASES = {
    "no-pins-old": ("", "$false", "error|HARNESS: reached the ACL step"),
    "pin-old": ("par8.json", "$false", "error|Instance(s) par8 have a host pin, and release r-old predates"),
    "pin-new": ("par8.json", "$true", "error|HARNESS: reached the ACL step"),
    "dotted-old": ("par8.previous.json,par8.bad-20261208T000000000Z.json", "$false", "error|HARNESS: reached the ACL step"),
}
HARNESS_HEAD = ["param([Parameter(Mandatory=$true)][string]$Copy)", "$ErrorActionPreference = 'Stop'", "$results = @()",
                "$root = Join-Path ([IO.Path]::GetTempPath()) ('etch-pin-harness-' + [guid]::NewGuid().ToString('N'))",
                "function Put([string]$Path, [string]$Text) { $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Path); [IO.File]::WriteAllText($Path, $Text) }",
                "function Dll([string]$Path, $Aware) { Put $Path $(if ($Aware) { 'MZ host AbandonFailedStart' } else { 'MZ host 1.8.4' }) }",
                "function Pins([string]$Pd, [string]$Names) { foreach ($name in ($Names -split ',' | Where-Object { $_ })) { Put (Join-Path $Pd \"host-pins\\$name\") '{}' } }"]


def release_harness() -> str:
    lines = list(HARNESS_HEAD)
    for name, (pins, aware, _) in RELEASE_CASES.items():
        lines += [
            f"$case = Join-Path $root '{name}'; $pd = Join-Path $case 'pd'; $env:ETCH_HARNESS_PD = $pd; $pkg = Join-Path $case 'pkg'",
            f"Pins $pd '{pins}'; Dll (Join-Path $pkg 'payload\\plugin\\Etch.Plugin.dll') {aware}",
            "Put (Join-Path $pkg 'payload\\compat.json') '{\"required_actions\":[]}'; Put (Join-Path $pkg 'payload\\generated\\actions.json') '{\"actions\":[]}'",
            "$files = @(foreach ($rel in 'plugin/Etch.Plugin.dll', 'compat.json', 'generated/actions.json') { $f = Join-Path $pkg ('payload\\' + $rel.Replace('/', '\\')); [ordered]@{ path = $rel; sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $f).Hash.ToLowerInvariant(); length = (Get-Item -LiteralPath $f).Length } })",
            "Put (Join-Path $pkg 'release.json') ([ordered]@{ schema = 'org.etch.altium-automation.release'; version = '1.0.0'; release_id = 'r-old'; compatibility = 'compat.json'; files = $files } | ConvertTo-Json -Depth 5)",
            "$zip = Join-Path $case 'package.zip'; Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $zip",
            f"try {{ $null = & $Copy -PackagePath $zip -InstallRoot $pd -AllowUnverified 3>$null; $results += '{name}|ok|' }} catch {{ $results += '{name}|error|' + $_.Exception.Message }}",
        ]
    lines += ["Remove-Item -LiteralPath $root -Recurse -Force", "$results"]
    return "\n".join(lines) + "\n"


ROLLBACK_COPY = [
    ("if(Get-Process -Name X2 -ErrorAction SilentlyContinue){throw 'Close Altium before rollback.'}", ""),
    ("$programData=[Environment]::GetFolderPath('CommonApplicationData')", "$programData=$env:ETCH_HARNESS_PD"),
    ("Assert-AdminOnlyFile $ReceiptPath 'Rollback receipt'", "function Assert-AdminOnlyFile { }"),
]
# (pins present, the backup's Etch.Plugin build: '' none / pin-aware) -> expected row (|restored|=registry now equals the backup)
ROLLBACK_CASES = {
    "no-pins-old": ("", "old", "ok|restored|True"),
    "pin-old": ("par8.json", "old", "error|Instance(s) par8 have a host pin, and the build this rollback restores"),
    "pin-missing": ("par8.json", "missing", "error|Instance(s) par8 have a host pin, and the build this rollback restores"),
    "pin-new": ("par8.json", "new", "ok|restored|True"),
    "pin-no-plugin": ("par8.json", "", "ok|restored|True"),
    "dotted-old": ("par8.previous.json,par8.bad-20261208T000000000Z.json", "old", "ok|restored|True"),
}


def rollback_harness() -> str:
    lines = list(HARNESS_HEAD)
    for name, (pins, build, _) in ROLLBACK_CASES.items():
        item = "" if not build else "<Item HRID=\"Etch.Plugin\" Path=\"' + $build + '\"/>"
        lines += [
            f"$case = Join-Path $root '{name}'; $pd = Join-Path $case 'pd'; $env:ETCH_HARNESS_PD = $pd; $build = Join-Path $case 'r-old'",
            f"Pins (Join-Path $pd 'Etch') '{pins}'" + ("; Dll (Join-Path $build 'Etch.Plugin.dll') " + ("$true" if build == "new" else "$false") if build in ("old", "new") else ""),
            "$registry = Join-Path $pd 'Altium\\AD\\Extensions\\ExtensionsRegistry.xml'; Put $registry '<Extensions><Item HRID=\"Etch.Plugin\" Path=\"C:\\current\"/></Extensions>'",
            f"$backup = Join-Path $pd 'Etch\\backups\\managed-plugin\\ExtensionsRegistry-20261208-1.xml'; Put $backup ('<Extensions>{item}</Extensions>')",
            "$receipt = Join-Path $case 'receipt.json'; Put $receipt (@{ release_id = 'r-new'; registry_path = $registry; registry_backup = $backup } | ConvertTo-Json)",
            f"try {{ $out = & $Copy -ReceiptPath $receipt -OutputReceipt (Join-Path $case 'out.json') | ConvertFrom-Json; $results += '{name}|ok|' + $out.status + '|' + ((Get-FileHash $registry).Hash -eq (Get-FileHash $backup).Hash) }}",
            f"catch {{ $results += '{name}|error|' + $_.Exception.Message + '|' + ((Get-FileHash $registry).Hash -eq (Get-FileHash $backup).Hash) }}",
        ]
    lines += ["Remove-Item -LiteralPath $root -Recurse -Force", "$results"]
    return "\n".join(lines) + "\n"


# The run_harness tests drive the real installer code: Windows principals, MoveFileExW and the registry.
# pwsh on Linux/macOS cannot run them, so they are Windows-only (on Windows they run unchanged).
windows_powershell = pytest.mark.skipif(sys.platform != "win32", reason="needs Windows PowerShell (Windows principals, MoveFileExW, registry)")


def run_harness(tmp_path: Path, harness: str, copy: str) -> dict:
    shell = shutil.which("powershell") or shutil.which("pwsh")
    if not shell:
        pytest.skip("PowerShell not available; the same harness is run on the Windows host")
    (tmp_path / "harness.ps1").write_text(harness, encoding="utf-8")
    (tmp_path / "copy.ps1").write_text(copy, encoding="utf-8")
    rows = subprocess.check_output([shell, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(tmp_path / "harness.ps1"),
                                    "-Copy", str(tmp_path / "copy.ps1")], text=True).splitlines()
    return {row.split("|", 1)[0]: row.split("|", 1)[1] for row in rows if "|" in row}


def test_harness_copies_still_match_the_installers():
    # The anchors the harness copies replace must stay in the scripts (else the harness would test something else).
    harness_copy("install-release.ps1", RELEASE_COPY)
    harness_copy("rollback-managed-plugin.ps1", ROLLBACK_COPY)
    release = (WINDOWS / "install-release.ps1").read_text(encoding="utf-8")
    assert release.index("if($pinned.Count){throw \"Instance(s)") < release.index("-ProtectRootsOnly -RuntimeUser")
    rollback = (WINDOWS / "rollback-managed-plugin.ps1").read_text(encoding="utf-8")
    assert rollback.index("'Etch\\host-pins'") < rollback.index("$null=Copy-EtchFileNoFollow $backup $registry")


@windows_powershell
def test_shared_install_release_refuses_a_pre_pin_release_while_a_pin_exists(tmp_path):
    got = run_harness(tmp_path, release_harness(), harness_copy("install-release.ps1", RELEASE_COPY))
    for name, (*_, expected) in RELEASE_CASES.items():
        assert got[name].startswith(expected), (name, got.get(name))


@windows_powershell
def test_rollback_refuses_to_restore_a_pre_pin_build_while_a_pin_exists(tmp_path):
    got = run_harness(tmp_path, rollback_harness(), harness_copy("rollback-managed-plugin.ps1", ROLLBACK_COPY))
    for name, (*_, expected) in ROLLBACK_CASES.items():
        assert got[name].startswith(expected), (name, got.get(name))
    assert got["pin-old"].endswith("|False")   # refused before the registry was touched


PIN_COPY = [
    ("$programDataEtch=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch'", "$programDataEtch=$env:ETCH_HARNESS_PD"),
    ("$RuntimeUser=Resolve-EtchRuntimeUser $RuntimeUser\n$null=Protect-EtchTree -Root $programDataEtch -RuntimeUser $RuntimeUser -UserRights RX -Keep @('Plugin') -Writable @('provider-assets')\n$null=Protect-EtchTree -Root $DataRoot -RuntimeUser $RuntimeUser -UserRights M\n",
     "$RuntimeUser='harness'\n"),
]
GOOD = "good"
# case: (instance, current pin, previous pin, install args) -> (result prefix, pin files, worker\current\Etch.Worker.dll, set-aside count)
# A pin value is a release id (a good pin), "junk" (unreadable) or "" (none). Builds: r0/r1 pin-aware, rold pre-pin, rgone missing.
PIN_CASES = {
    "unpin": ("zzh", "r1", "", "-Unpin", ("ok:unpinned", "zzh.previous.json", "none", "0")),
    "unpin-default": ("default", "r1", "", "-Unpin", ("ok:unpinned", "default.previous.json", "registered worker", "0")),
    "install-over-junk": ("zzh", "junk", "", "-ReleaseId r2", ("ok:installed", "zzh.bad-T.json,zzh.json", "r2 worker", "1")),
    "refused-keeps-junk": ("zzh", "junk", "rgone", "-Previous", ("error:The previous host build rgone is gone", "zzh.json,zzh.previous.json", "old pinned worker", "-")),
    "both-junk": ("zzh", "junk", "junk", "-Previous", ("ok:unpinned", "zzh.bad-T.json,zzh.previous.bad-T.json", "none", "2")),
    "unpin-only-junk": ("zzh", "junk", "", "-Unpin", ("ok:unpinned", "zzh.bad-T.json", "none", "1")),
    "previous-pre-pin": ("zzh", "r1", "rold", "-Previous", ("error:The previous host build rold has no pin-aware", "zzh.json,zzh.previous.json", "old pinned worker", "-")),
    "previous-swap": ("zzh", "r1", "r0", "-Previous", ("ok:restored", "zzh.json,zzh.previous.json", "r0 worker", "0")),
}


def pin_harness() -> str:
    lines = list(HARNESS_HEAD) + [
        "function PinText([string]$Id, [string]$Release) { if ($Release -eq 'junk') { 'not a pin' } else { '{\"schema\":\"org.etch.host-pin\",\"instance_id\":\"' + $Id + '\",\"release_id\":\"' + $Release + '\"}' } }",
        "function Build([string]$Pd, [string]$Release, $Aware) { $f = Join-Path $Pd \"host-builds\\$Release\"; Dll (Join-Path $f 'Etch.Plugin.dll') $Aware; Put (Join-Path $f 'Etch.Worker.dll') \"$Release worker\" }",
    ]
    for name, (instance, current, previous, args, _) in PIN_CASES.items():
        lines += [
            f"$case = Join-Path $root '{name}'; $pd = Join-Path $case 'pd'; $env:ETCH_HARNESS_PD = $pd; $id = '{instance}'",
            "$reg = Join-Path $case 'registered'; Dll (Join-Path $reg 'Etch.Plugin.dll') $true; Put (Join-Path $reg 'Etch.Worker.dll') 'registered worker'",
            "$ext = Join-Path $case 'ext'; Put (Join-Path $ext 'ExtensionsRegistry.xml') ('<Extensions><Item HRID=\"Etch.Plugin\" Path=\"' + $reg + '\"/></Extensions>')",
            "$cfg = if ($id -eq 'default') { Join-Path $pd 'Plugin' } else { Join-Path $pd \"Plugin\\instances\\$id\" }; Put (Join-Path $cfg 'server.json') '{}'",
            "Put (Join-Path $cfg 'worker\\current\\Etch.Worker.dll') 'old pinned worker'; $null = New-Item -ItemType Directory -Force -Path (Join-Path $pd 'receipts'), (Join-Path $pd 'host-pins')",
            "Build $pd 'r0' $true; Build $pd 'r1' $true; Build $pd 'rold' $false",
            "$src = Join-Path $case 'src'; $bo = Join-Path $case 'out'; Dll (Join-Path $bo 'Etch.Plugin.dll') $true; Put (Join-Path $bo 'Etch.Worker.dll') 'r2 worker'; Put (Join-Path $bo 'Etch.ProviderData.dll') 'provider'",
            "foreach ($rel in 'config\\dialog-policy-registry.json', 'windows\\dismiss-altium-dialog.ps1', 'native\\managed-plugin\\manifest\\Etch.Plugin.ins', 'native\\managed-plugin\\manifest\\Etch.Plugin.rcs') { Put (Join-Path $src $rel) 'x' }",
        ]
        if current:
            lines.append(f"Put (Join-Path $pd \"host-pins\\$id.json\") (PinText $id '{current}')")
        if previous:
            lines.append(f"Put (Join-Path $pd \"host-pins\\$id.previous.json\") (PinText $id '{previous}')")
        flag, _, value = args.partition(" ")
        call = f"{flag} '{value}'" if value else flag
        lines += [
            "$receipt = Join-Path $pd \"receipts\\host-pin-$id.json\"",
            f"try {{ $null = & $Copy -InstanceId $id -AltiumExtensionRoot $ext -SourceRoot $src -BuildOutput $bo {call}; $result = 'ok:' + (Get-Content -Raw -LiteralPath $receipt | ConvertFrom-Json).status }} catch {{ $result = 'error:' + $_.Exception.Message }}",
            "$pins = @(Get-ChildItem -LiteralPath (Join-Path $pd 'host-pins') -File | ForEach-Object { $_.Name -replace 'bad-\\d{8}T\\d{9}Z', 'bad-T' }) -join ','",
            "$w = Join-Path $cfg 'worker\\current\\Etch.Worker.dll'; $worker = if (Test-Path -LiteralPath $w) { [IO.File]::ReadAllText($w) } else { 'none' }",
            "$sa = if (Test-Path -LiteralPath $receipt) { @((Get-Content -Raw -LiteralPath $receipt | ConvertFrom-Json).set_aside_pins).Count } else { '-' }",
            f"$results += '{name}|' + $result + '|' + $pins + '|' + $worker + '|' + $sa",
        ]
    lines += ["Remove-Item -LiteralPath $root -Recurse -Force", "$results"]
    return "\n".join(lines) + "\n"


def check_pin_rows(got: dict) -> None:
    for name, (*_, (result, pins, worker, aside)) in PIN_CASES.items():
        row = got[name].split("|")
        assert row[0].startswith(result) and set(row[1].split(",")) == set(pins.split(",")) and row[2:] == [worker, aside], (name, got[name])


@windows_powershell
def test_pin_install_unpin_set_aside_and_worker_reset_run(tmp_path):
    # N-c/N-d/N-e/N-f: unpin and worker reset (named + default instance), set-aside only at the commit point with unique
    # names, a refusal leaves the unreadable pin, -Previous refuses a pre-pin build. Runs on a copy (scratch ProgramData).
    check_pin_rows(run_harness(tmp_path, pin_harness(), harness_copy("install-plugin.ps1", PIN_COPY)))


def test_bad_pins_are_set_aside_only_at_the_commit_point():
    plugin = (WINDOWS / "install-plugin.ps1").read_text(encoding="utf-8")
    reader = plugin[plugin.index("function Read-EtchHostPin"):plugin.index("function Move-EtchBadHostPins")]
    assert "Move-EtchFileNoFollow" not in reader and "$script:badPins+=" in reader
    assert ".bad-$stamp.json" in plugin and "$InstanceId.bad.json" not in plugin
    # Every commit point sets bad pins aside after its last refusal and before the pin or worker changes.
    assert plugin.count("Move-EtchBadHostPins\n") + plugin.count("Move-EtchBadHostPins;") == 4
    install = plugin[plugin.index("$pin=[ordered]@{schema='org.etch.host-pin'"):]
    assert install.index("Move-EtchBadHostPins") < install.index("Write-EtchTextNoFollow $pinPath")


# HOSTPIN-NONDEFAULT: on par2 the registered build itself ran outside AssemblyLoadContext.Default; the old loader treated
# every non-Default context as "already the pinned copy", never loaded the pin and reported loaded:false error:null.
@pytest.mark.parametrize(("context", "is_default", "redirect", "source"), [
    ("Default", True, True, "shared"),
    ("etch-host-pin", False, False, "instance-pin"),
    ("Altium.PluginContext", False, True, "shared"),
    (None, False, True, "shared"),
])
def test_only_the_host_pin_context_counts_as_the_pinned_copy(tmp_path, context, is_default, redirect, source):
    out = cli("host-pin-context", tmp_path, {"context": context, "is_default": is_default})
    assert out == {"redirect": redirect, "source": source}


def test_pin_state_never_reports_not_loaded_without_an_error(tmp_path):
    def state(**values):
        return cli("host-pin-state", tmp_path, {"own_pin": "r2", "loaded_release": "r1", "context": "Altium.PluginContext",
                                                "error": None} | values)
    assert state(loaded_release="r2", context="etch-host-pin") == {"loaded": True, "error": None}
    # Pin names r2, the registered build r1 runs in a non-pin context and no load error was recorded: say so.
    out = state()
    assert out["loaded"] is False and "r2" in out["error"] and "'Altium.PluginContext'" in out["error"]
    assert "'(unnamed)'" in state(context=None)["error"]
    # A recorded load error is passed through unchanged.
    assert state(error="Etch.Plugin.dll does not match the host pin SHA-256") == {
        "loaded": False, "error": "Etch.Plugin.dll does not match the host pin SHA-256"}
    # The same release id in a non-pin context is not a loaded pin.
    assert state(loaded_release="r2")["loaded"] is False


def test_loader_uses_the_context_name_rule_and_health_quotes_the_context():
    host_pin = (SRC / "Etch.Plugin/HostPin.cs").read_text(encoding="utf-8")
    assert "return null;   // this is already a pinned build" not in host_pin
    assert "HostPinCore.ShouldRedirect(" in host_pin and "HostPinCore.PinState(" in host_pin
    assert "load_context =" in host_pin and "HostPinCore.HostSource(" in host_pin
    # The pinned build resolves Altium/.NET assemblies from the registered build's own context (DXP type identity).
    assert "_parent.LoadFromAssemblyName(name)" in host_pin


def test_dev_install_fails_fast_on_a_pin_load_error():
    script = (ROOT / "windows/etch-dev-install-host.ps1").read_text(encoding="utf-8")
    loop = script[script.index("Start-ScheduledTask -TaskName $launchTask"):script.index("} while ((Get-Date) -lt $deadline)")]
    assert "$health.host_build.pin.error" in loop and "not loaded" in loop
    assert loop.index("$health.host_build.pin.error") < loop.index("Start-Sleep")


# HOSTPIN-FIX3: the worker's collectible context returned null for everything but ProviderData, so Etch.Plugin, Altium
# and DXP assemblies came from AssemblyLoadContext.Default even when the host (the registered or the pinned build) ran in
# another context; the worker could then bind a different copy than the host. Non-Default hosts resolve through their own
# context (which falls back to Default); a Default host keeps the old behaviour.
@pytest.mark.parametrize(("name", "host_context", "source"), [
    ("Etch.ProviderData", "Default", "shadow"),
    ("Etch.ProviderData", "etch-host-pin", "shadow"),
    ("Altium.Dxp.Interfaces", "Default", "default"),
    ("Etch.Plugin", "Default", "default"),
    ("Altium.Dxp.Interfaces", "etch-host-pin", "host"),
    ("Etch.Plugin", "Altium.PluginContext", "host"),
    ("System.Text.Json", "Altium.PluginContext", "host"),
    ("Altium.Sch.Interfaces", None, "host"),
])
def test_worker_resolves_through_the_host_context_when_it_is_not_default(tmp_path, name, host_context, source):
    out = cli("host-pin-worker-resolve", tmp_path, {"name": name, "host_context": host_context,
                                                     "host_is_default": host_context == "Default"})
    assert out == {"source": source}


def test_worker_load_context_uses_the_host_context_rule():
    host = (SRC / "Etch.Plugin/ReloadableWorkerHost.cs").read_text(encoding="utf-8")
    assert "HostPinCore.WorkerResolve(" in host
    assert "AssemblyLoadContext.GetLoadContext(typeof(ReloadableWorkerHost).Assembly)" in host
