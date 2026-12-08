"""Per-instance host build ("host pin"): the rules the registered Etch.Plugin applies at Altium start (parse, verify,
resolve) and the single active-host rule used where code looks up "the" Etch.Plugin assembly. Driven through
ProviderDataCli on the Mac; the Windows-only loader (HostPin.cs) calls the same HostPinCore functions."""
from __future__ import annotations

import hashlib
import json
import os
import subprocess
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
    assert cli("dialog-registry-locate", tmp_path, {"loaded": rows, "existing": existing})["path"] == PINNED + "\\dialog-policy-registry.json"
    # The pinned build's registry must exist itself; the registered build's registry is never a fallback for it.
    assert cli("dialog-registry-locate", tmp_path, {"loaded": rows, "existing": existing[:1]})["path"] is None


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
    assert 'SingleOrDefault(value =>\n            string.Equals(value.GetName().Name, "Etch.Plugin"' not in gate
    assert "HostPinCore.Resolve(id, HostPinCore.PinRoot, HostPinCore.BuildRoot)" in loader
    assert "File.ReadAllBytes(pinPath)" not in loader
