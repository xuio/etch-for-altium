"""Signed binding update (etch-native-bindings.json): the plugin's own verification and source rules (C# core cases in
native/managed-plugin/tools/AltiumSurfaceProbeTests, synthetic table, throwaway test keys) and the client's fetch cache."""
from __future__ import annotations

import base64
import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest

from etch_for_altium import etch_native_bindings as nb
from test_etch_update import _keypair, _pem, _sign
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
TOOL = ROOT / "native/managed-plugin/tools/AltiumSurfaceProbeTests/AltiumSurfaceProbeTests.csproj"
SEED, OTHER_SEED = b"\x11" * 32, b"\x22" * 32
DEMO, OTHER = "a" * 64, "b" * 64


def _op(module: str = "Demo.dll", cls: str = "S4", **resolution) -> dict:
    return {"module": module, "class": cls, "classification": "CORE", "resolution": {"manual_verifier": "fixed-rva-prologue-v1",
            "rva": 4096, "prefix_hex": "55", **resolution}, "calling_convention": "x", "string_marshalling": "none",
            "interface_marshalling": "none", "known_good_builds": []}


def _table() -> dict:
    ops = {"demo.s3.method": {**_op(cls="S3"), "resolution": {"type": "T", "method": "M", "returns": "System.Void", "parameters": []}},
           "demo.s4.call": _op(), "demo.s4.module": _op(), "demo.s4.verifier": _op(), "demo.s4.fields": _op(), "demo.s4.locator": _op()}
    build = {"altium_version": "26.10.1.5", "modules": {"Demo.dll": "c" * 64}, "operations": ops}
    older = {"altium_version": "26.9.0.1", "modules": {"Demo.dll": "d" * 64}, "operations": {}}
    return {"schema": "org.etch.altium-native-bindings", "version": "1.0.0", "builds": {"sha256:" + "1" * 64: older, "sha256:" + "2" * 64: build}}


def _update(serial: int = 3, modules: dict | None = None) -> bytes:
    ops = {"demo.s4.call": _op(rva=8192), "demo.unknown": _op(), "demo.s3.method": _op(cls="S3"), "demo.s4.module": _op(module="Other.dll"),
           "demo.s4.verifier": _op(manual_verifier="other"), "demo.s4.fields": _op(extra=1),
           "demo.s4.locator": {**_op(), "module_locator": {"server": "S", "sibling": "Demo.dll"}}}
    build = {"altium_version": "26.12.2.9", "modules": modules or {"Demo.dll": DEMO, "Other.dll": OTHER}, "operations": ops}
    return json.dumps({"schema": nb.SCHEMA, "version": 1, "serial": serial, "builds": {"sha256:" + "3" * 64: build}}).encode()


def _write(folder: Path, name: str, data: bytes, seed: bytes = SEED) -> None:
    (folder / (name + ".json")).write_bytes(data)
    (folder / (name + ".json.sig")).write_text(base64.b64encode(_sign(seed, data)).decode() + "\n")


@pytest.fixture(scope="module")
def core(tmp_path_factory):
    if not shutil.which("dotnet"):
        pytest.skip("the plugin core cases require dotnet")
    folder = tmp_path_factory.mktemp("native-update")
    (folder / "table.json").write_text(json.dumps(_table()))
    (folder / "running.json").write_text(json.dumps({"Demo.dll": DEMO, "Other.dll": OTHER}))
    (folder / "test-key.pub").write_text(_pem(_keypair(SEED)[0]))
    (folder / "other-key.pub").write_text(_pem(_keypair(OTHER_SEED)[0]))
    _write(folder, "good", _update())
    _write(folder, "otherbuild", _update(modules={"Demo.dll": "0" * 64}))
    _write(folder, "notschema", json.dumps({"schema": "x", "version": 1, "serial": 1, "builds": {}}).encode())
    with tool_lock(TOOL):
        result = subprocess.run(["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet", "--",
                                 "--native-update", str(folder)], capture_output=True, text=True, timeout=600,
                                env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"})
    assert result.returncode == 0 and " 0 failed" in result.stdout, result.stdout[-4000:] + result.stderr[-2000:]
    return {line[5:] for line in result.stdout.splitlines() if line.startswith("PASS ")}


@pytest.mark.parametrize("case", [
    "native update: the newest embedded build is the template",
    "native update: a signed update supplies the known S4 entry for the exact running build",
    "native update: unknown operations, S1-S3 entries, other modules, verifiers, fields and locators are rejected one by one",
    "native update: a changed byte, another key or a bad document is refused as a whole",
    "native update: an entry applies only when every listed module hash equals the running Altium",
    "native update: an attempt that never completed reads back as failed",
    "native update: a discovery cache is used only on the build and rules it was made with",
])
def test_plugin_core_case(core, case):
    assert case in core


@pytest.fixture
def env(tmp_path, monkeypatch):
    monkeypatch.setattr(nb, "folder", lambda env=None: Path((env or {}).get("dir", tmp_path / "nb")))
    return {"dir": str(tmp_path / "nb")}


def test_client_caches_only_a_verified_higher_serial(env):
    key = _keypair(SEED)[0]
    data = _update(serial=4)
    first = nb.accept(data, _sign(SEED, data), key, env=env)
    assert first["status"] == "cached" and first["serial"] == 4 and first["altium_versions"] == ["26.12.2.9"]
    for serial in (4, 2):                               # equal or older: ignored, the stored update stays
        older = _update(serial=serial)
        assert nb.accept(older, _sign(SEED, older), key, env=env)["status"] == "ignored"
    assert nb.stored_serial(env) == 4 and nb.cached(env)[0] == data
    with pytest.raises(nb.BindingsError) as error:
        nb.accept(data + b" ", _sign(SEED, data), key, env=env)
    assert error.value.code == "NATIVE_BINDINGS_SIGNATURE_INVALID"
    other = _update(serial=9)
    with pytest.raises(nb.BindingsError):
        nb.accept(other, _sign(OTHER_SEED, other), key, env=env)
    assert nb.stored_serial(env) == 4


def test_offline_install_reads_the_sig_next_to_the_file(tmp_path, env):
    data = _update(serial=5)
    _write(tmp_path, "etch-native-bindings", data)
    result = nb.install_file(tmp_path / "etch-native-bindings.json", key=_keypair(SEED)[0], env=env)
    assert result["status"] == "cached" and result["serial"] == 5


def test_push_hands_the_cached_update_to_the_plugin(tmp_path, env):
    data = _update(serial=6)
    nb.accept(data, _sign(SEED, data), _keypair(SEED)[0], env=env)
    sent = []

    class Bridge:
        def altium_compat_record(self, body):
            sent.append(body)
            return {"status": "installed"}

    assert nb.push(Bridge(), env) == {"status": "installed"}
    assert sent[0]["op"] == "native-bindings" and base64.b64decode(sent[0]["bindings"]["data_base64"]) == data
    assert nb.push(Bridge(), {"dir": str(tmp_path / "none")}) == {"status": "absent"}
