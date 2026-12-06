from __future__ import annotations

from copy import deepcopy
import json
import hashlib
from pathlib import Path
import subprocess
import tempfile
import unittest

import pytest

from etch_for_altium.design_merkle import qualified_hash
from etch_for_altium.sync_result import (
    ARTIFACT_SCHEMA,
    COMPARISON_POLICY,
    PROVIDER_FINGERPRINT,
    SEMANTIC_SCHEMA,
    VERSION,
    hash_payload,
    public_advisory,
    replay,
    verify,
)


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
NATIVE_FIXTURE = ROOT / "fixtures/sync/design-sync-out-of-sync.json"
DENIED = ("address", "path", "host", "mtime", "process", "session", "timestamp")


def fixture() -> dict:
    canonical = {
        "schema": SEMANTIC_SCHEMA,
        "version": VERSION,
        "source_hashes": {
            "project_sha256": "sha256:" + "1" * 64,
            "pcb_sha256": "sha256:" + "2" * 64,
            "schematic_documents_sha256": ["sha256:" + "3" * 64],
            "project_options_hash": "sha256:" + "4" * 64,
        },
        "comparison_policy": dict(COMPARISON_POLICY),
        "provider_fingerprint": PROVIDER_FINGERPRINT,
        "differences": [{
            "difference_id": "a" * 64,
            "kind": "ExtraComponent",
            "fields": {
                "object_kind": "Component",
                "descriptor": "Component R1 (1 kOhm)",
                "values": {"designator": "R1", "comment": "1 kOhm"},
                "valid_update_source": False,
                "valid_update_target": True,
            },
        }],
    }
    return {
        "schema": ARTIFACT_SCHEMA,
        "version": VERSION,
        "status": "out-of-sync",
        "in_sync": False,
        "difference_count": 1,
        "canonical": canonical,
        "content_hash": qualified_hash(canonical),
        "advisory": {
            "project_path": r"C:\\candidate\\board.PrjPcb",
            "pcb_path": r"C:\\candidate\\board.PcbDoc",
            "native_differences": [{"object_address": 140701234567890}],
            "host_name": "host-a",
            "process_id": 1234,
            "session_id": "session-a",
            "mtime_utc": "2026-08-24T10:00:00Z",
        },
    }


def walk_keys(value):
    if isinstance(value, dict):
        for key, child in value.items():
            yield key
            yield from walk_keys(child)
    elif isinstance(value, list):
        for child in value:
            yield from walk_keys(child)


def test_portable_semantic_hash_ignores_advisory_runtime_identity():
    first = fixture()
    second = deepcopy(first)
    second["advisory"] = {
        "project_path": "/different/checkout/board.PrjPcb",
        "pcb_path": "/different/checkout/board.PcbDoc",
        "native_differences": [{"object_address": 999}],
        "host_name": "host-b",
        "process_id": 5678,
        "session_id": "session-b",
        "mtime_utc": "2030-01-01T00:00:00Z",
    }
    assert verify(first)["content_hash"] == verify(second)["content_hash"]
    assert hash_payload(first) == hash_payload(second)


def test_pre_hash_form_structurally_excludes_machine_local_fields():
    payload = hash_payload(fixture())
    offending = [key for key in walk_keys(payload)
                 if key != "difference_id" and (key.casefold() == "id" or any(fragment in key.casefold() for fragment in DENIED))]
    assert offending == []
    assert all(not (isinstance(value, str) and (value.startswith("/") or ":\\" in value))
               for value in _walk_values(payload))


def _walk_values(value):
    if isinstance(value, dict):
        for child in value.values():
            yield from _walk_values(child)
    elif isinstance(value, list):
        for child in value:
            yield from _walk_values(child)
    else:
        yield value


@pytest.mark.parametrize("field", ["object_address", "source_path", "host_name", "mtime_utc", "process_id", "session_id"])
def test_pre_hash_denylist_fails_closed(field: str):
    artifact = fixture()
    artifact["canonical"]["differences"][0]["fields"]["values"][field] = "volatile"
    artifact["content_hash"] = qualified_hash(artifact["canonical"])
    with pytest.raises(ValueError, match="volatile field"):
        verify(artifact)


def test_absolute_path_in_semantic_payload_fails_closed():
    artifact = fixture()
    artifact["canonical"]["differences"][0]["fields"]["descriptor"] = r"C:\\checkout\\board.PcbDoc"
    artifact["content_hash"] = qualified_hash(artifact["canonical"])
    with pytest.raises(ValueError, match="Filesystem paths|filesystem paths"):
        verify(artifact)


def test_replay_is_altium_free_and_preserves_identity():
    result = replay(fixture())
    assert result["status"] == "replayed"
    assert result["cache_hit"] is True
    assert result["altium_object_model_access"] is False
    assert result["content_hash"] == fixture()["content_hash"]


def test_checked_in_native_fixture_is_portable_and_replayable():
    artifact = json.loads(NATIVE_FIXTURE.read_text(encoding="utf-8"))
    assert verify(artifact)["content_hash"] == "sha256:7ff6c335b3755b7fd6c22aa0ba1e57f1eb64b6572b9cae06576019e3d74743cc"
    assert replay(artifact)["altium_object_model_access"] is False
    assert all("address" not in key.casefold() for key in walk_keys(hash_payload(artifact)))


def test_dotnet_and_independent_python_agree():
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    artifact = fixture()
    with tempfile.TemporaryDirectory() as tmp:
        source = Path(tmp) / "sync.json"
        source.write_text(json.dumps(artifact), encoding="utf-8")
        verified = json.loads(subprocess.check_output(
            ["dotnet", str(CLI), "verify-sync-result", "--input", str(source)], text=True))
        native_replay = json.loads(subprocess.check_output(
            ["dotnet", str(CLI), "replay-sync-result", "--input", str(source)], text=True))
    assert verified["content_hash"] == artifact["content_hash"]
    assert native_replay["content_hash"] == replay(artifact)["content_hash"]
    assert native_replay["canonical"] == artifact["canonical"]


def test_dotnet_pre_hash_denylist_fails_closed():
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    artifact = fixture()
    artifact["canonical"]["differences"][0]["fields"]["values"]["process_id"] = 42
    artifact["content_hash"] = qualified_hash(artifact["canonical"])
    with tempfile.TemporaryDirectory() as tmp:
        source = Path(tmp) / "volatile.json"
        source.write_text(json.dumps(artifact), encoding="utf-8")
        result = subprocess.run(
            ["dotnet", str(CLI), "verify-sync-result", "--input", str(source)],
            text=True, capture_output=True, check=False,
        )
    assert result.returncode != 0
    assert "Volatile field is forbidden" in result.stderr


def _sha(path: Path) -> str:
    return "sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()


def test_dotnet_sync_cache_is_exact_input_altium_free_and_hash_invalidated():
    if not CLI.exists():
        raise unittest.SkipTest("etch.dll is not built")
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        project = root / "board.PrjPcb"; project.write_text("project", encoding="utf-8")
        pcb = root / "board.PcbDoc"; pcb.write_text("pcb", encoding="utf-8")
        schematic = root / "main.SchDoc"; schematic.write_text("schematic-v1", encoding="utf-8")
        native_report = root / "native.txt"; native_report.write_text("native comparator result", encoding="utf-8")
        replay_report = root / "replayed.txt"
        artifact = fixture()
        artifact["canonical"]["source_hashes"] = {
            "project_sha256": _sha(project), "pcb_sha256": _sha(pcb),
            "schematic_documents_sha256": [_sha(schematic)],
            "project_options_hash": "sha256:" + "4" * 64,
        }
        artifact["advisory"]["project_path"] = str(project)
        artifact["advisory"]["pcb_path"] = str(pcb)
        artifact["advisory"]["schematic_documents"] = [{"path": str(schematic), "sha256": _sha(schematic)}]
        artifact["advisory"]["native_report"] = {"path": str(native_report), "exists": True,
            "bytes": native_report.stat().st_size, "sha256": _sha(native_report), "zero_difference_absence_allowed": False}
        artifact["content_hash"] = qualified_hash(artifact["canonical"])
        source = root / "artifact.json"; source.write_text(json.dumps(artifact), encoding="utf-8")
        cache = root / "cache"
        stored = json.loads(subprocess.check_output(["dotnet", str(CLI), "sync-cache-store", "--input", str(source),
            "--cache-directory", str(cache), "--project", str(project), "--pcb", str(pcb), "--report", str(native_report)], text=True))
        replayed = json.loads(subprocess.check_output(["dotnet", str(CLI), "sync-cache-replay", "--cache-directory", str(cache),
            "--project", str(project), "--pcb", str(pcb), "--project-sha256", _sha(project), "--pcb-sha256", _sha(pcb),
            "--report", str(replay_report)], text=True))
        assert stored["input_key"] == replayed["input_key"]
        assert replayed["cache_hit"] is True
        assert replayed["altium_object_model_access"] is False
        assert replay_report.read_bytes() == native_report.read_bytes()
        schematic.write_text("schematic-v2", encoding="utf-8")
        missed = subprocess.run(["dotnet", str(CLI), "sync-cache-replay", "--cache-directory", str(cache),
            "--project", str(project), "--pcb", str(pcb), "--project-sha256", _sha(project), "--pcb-sha256", _sha(pcb),
            "--report", str(replay_report)], text=True, capture_output=True, check=False)
        assert missed.returncode == 3
        assert json.loads(missed.stdout) == {"status": "miss", "altium_required": True}


def test_replay_output_has_no_host_paths_pointers_or_enum_prefixes():
    artifact = json.loads(NATIVE_FIXTURE.read_text(encoding="utf-8"))
    result = replay(artifact)
    text = json.dumps({key: value for key, value in result.items() if key != "canonical"})
    assert "C:\\\\" not in text and "eDifference_" not in text and "object_address" not in text and "eIdDifference" not in text
    assert result["advisory"]["project"] == "Eco.PrjPcb" and result["advisory"]["pcb"] == "Eco.PcbDoc"
    assert result["advisory"]["native_report"]["file"].endswith("-report.txt")
    row = next(item for item in result["differences"] if item["kind"] == "ExtraComponentClass")
    assert row == {"difference_id": row["difference_id"], "kind": "ExtraComponentClass",
                   "descriptor": "Extra Component Classes", "valid_update_target": True}
    assert result["canonical"] == artifact["canonical"]          # the hashed part is untouched


def test_replay_advisory_names_schematic_documents_by_file():
    advisory = {"schematic_documents": [{"path": "C:\\Etch\\work\\board\\Main.SchDoc", "sha256": "sha256:" + "a" * 64}]}
    result = public_advisory(advisory)
    assert result == {"schematic_documents": [{"sha256": "sha256:" + "a" * 64, "file": "Main.SchDoc"}]}
    assert "C:\\" not in json.dumps(result)
