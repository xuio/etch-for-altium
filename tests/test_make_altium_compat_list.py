"""scripts/make_altium_compat_list.py: the maintainer known-good list from a self-test receipt and a System folder."""
from __future__ import annotations

import gzip
import hashlib
import importlib.util
import json
from pathlib import Path

import pytest

from etch_for_altium import etch_compat

ROOT = Path(__file__).resolve().parents[1]
MODULES = ["Altium.A.dll", "Altium.B.dll"]


def _script():
    spec = importlib.util.spec_from_file_location("make_altium_compat_list", ROOT / "scripts/make_altium_compat_list.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


@pytest.fixture()
def inputs(tmp_path):
    surface = json.dumps({"schema": "org.etch.altium-surface", "version": 1,
                          "compiled_against": {"altium_version": "1.0.0.1",
                                               "modules_sha256": {name: "0" * 64 for name in MODULES}},
                          "items": [], "actions": {}, "host": []}).encode()
    (tmp_path / "surface.json.gz").write_bytes(gzip.compress(surface))
    receipt = {"schema": "org.etch.upgrade-selftest-receipt", "version": 1, "etch_version": "9.9.9",
               "altium": {"altium_version": "2.0.0.2", "modules_sha256": {name: "a" * 64 for name in MODULES}},
               "families": {"pcb": {"status": "passed"}, "library": {"status": "passed"},
                            "draftsman": {"status": "not-self-testable"}, "multiboard": {"status": "skipped"}}}
    (tmp_path / "receipt.json").write_text(json.dumps(receipt))
    system = tmp_path / "System"
    system.mkdir()
    for name in MODULES:
        (system / name).write_bytes(name.encode())
    return tmp_path, _sha(surface)


def _run(tmp_path, *extra):
    return _script().main(["--etch-version", "9.9.9", "--surface-manifest", str(tmp_path / "surface.json.gz"),
                           "--receipt", str(tmp_path / "receipt.json"),
                           "--manual", "1.0.0.1", str(tmp_path / "System"), "schematic,pcb",
                           "--issued-utc", "2026-01-01T00:00:00Z", *extra])


def test_builds_a_list_that_etch_parses_and_applies(inputs):
    tmp_path, surface = inputs
    assert _run(tmp_path, "--out", str(tmp_path / "list.json")) == 0
    data = (tmp_path / "list.json").read_bytes()
    assert data.endswith(b"}\n") and data == (json.dumps(json.loads(data), indent=2, sort_keys=True) + "\n").encode()
    doc = etch_compat.parse_list(data)
    assert (doc["schema"], doc["version"], doc["serial"], doc["issued_utc"]) == ("org.etch.altium-compat", 1, 1, "2026-01-01T00:00:00Z")
    selftest, manual = doc["entries"]                     # command-line order
    assert selftest == {"etch_version": "9.9.9", "etch_surface_sha256": surface, "altium_version": "2.0.0.2",
                        "altium_modules_sha256": {name: "a" * 64 for name in MODULES}, "families": ["library", "pcb"],
                        "selftest_receipt_sha256": _sha((tmp_path / "receipt.json").read_bytes())}
    assert manual["altium_modules_sha256"] == {name: _sha(name.encode()) for name in MODULES}
    assert (manual["families"], manual["selftest_receipt_sha256"]) == (["pcb", "schematic"], None)
    summary = {"altium_version": "1.0.0.1", "modules_sha256": manual["altium_modules_sha256"], "surface_sha256": surface}
    records = etch_compat.maintainer_records(doc, summary, _sha(data), etch_version="9.9.9")
    assert [record["families"] for record in records] == [["pcb", "schematic"]]


def test_previous_list_raises_the_serial_and_carries_other_entries(inputs):
    tmp_path, _ = inputs
    _run(tmp_path, "--out", str(tmp_path / "first.json"))
    first = json.loads((tmp_path / "first.json").read_text())
    old = dict(first["entries"][0], etch_version="9.9.8")
    first["entries"].append(old)
    first["serial"] = 6
    (tmp_path / "first.json").write_text(json.dumps(first))
    assert _run(tmp_path, "--previous", str(tmp_path / "first.json"), "--out", str(tmp_path / "next.json")) == 0
    doc = json.loads((tmp_path / "next.json").read_text())
    assert doc["serial"] == 7
    assert [entry["etch_version"] for entry in doc["entries"]] == ["9.9.9", "9.9.9", "9.9.8"]   # same builds replaced
    assert _run(tmp_path, "--previous", str(tmp_path / "first.json"), "--no-carry", "--out", str(tmp_path / "bare.json")) == 0
    assert len(json.loads((tmp_path / "bare.json").read_text())["entries"]) == 2


def test_refuses_a_foreign_receipt_and_an_incomplete_system_folder(inputs, capsys):
    tmp_path, _ = inputs
    script = _script()
    common = ["--surface-sha256", "b" * 64, "--issued-utc", "2026-01-01T00:00:00Z", "--out", str(tmp_path / "x.json")]
    assert script.main(["--etch-version", "1.0.0", "--receipt", str(tmp_path / "receipt.json"), *common]) == 2
    assert "not 1.0.0" in capsys.readouterr().err
    (tmp_path / "System" / MODULES[1]).unlink()
    assert script.main(["--etch-version", "9.9.9", "--receipt", str(tmp_path / "receipt.json"),
                        "--manual", "1.0.0.1", str(tmp_path / "System"), "pcb", *common]) == 2
    assert "is missing" in capsys.readouterr().err
    assert not (tmp_path / "x.json").exists()


def test_parse_list_refuses_a_foreign_document():
    with pytest.raises(etch_compat.CompatError):
        etch_compat.parse_list(b'{"schema": "org.etch.altium-compat", "version": 2, "serial": 1, "entries": []}')


def test_a_route_based_receipt_marks_its_entry_and_an_old_one_does_not(inputs):
    tmp_path, _ = inputs
    script = _script()
    receipt = json.loads((tmp_path / "receipt.json").read_text())
    assert "basis" not in script.entry_from_receipt(tmp_path / "receipt.json", "9.9.9")
    (tmp_path / "receipt.json").write_text(json.dumps({**receipt, "qualification_basis": "routes"}))
    entry = script.entry_from_receipt(tmp_path / "receipt.json", "9.9.9")
    assert entry["basis"] == "routes" and entry["families"] == ["library", "pcb"]


def test_hand_proven_families_join_the_entry_with_their_limits(inputs):
    tmp_path, _ = inputs
    assert _run(tmp_path, "--proven", "draftsman,harness-multiboard", "--out", str(tmp_path / "list.json")) == 0
    doc = etch_compat.parse_list((tmp_path / "list.json").read_bytes())
    for entry in doc["entries"]:
        assert {"draftsman", "harness-multiboard"} <= set(entry["families"]) and entry["families"] == sorted(entry["families"])
        assert entry["hand_proven"]["draftsman"]["routes"] == ["design.draftsman.drawing.plan",
                                                               "design.draftsman.drawing.apply",
                                                               "design.draftsman.drawing.export",
                                                               "design.draftsman.pull"]
        limits = " ".join(entry["hand_proven"]["draftsman"]["limits"])
        assert "first sheet" not in limits and "outline" in limits and "Plated" in limits


def test_read_only_and_route_only_families_can_be_hand_proven(inputs):
    tmp_path, _ = inputs
    assert _run(tmp_path, "--proven", "connectivity,pcb-state", "--out", str(tmp_path / "list.json")) == 0
    doc = etch_compat.parse_list((tmp_path / "list.json").read_bytes())
    for entry in doc["entries"]:
        assert {"connectivity", "pcb-state"} <= set(entry["families"]) and entry["families"] == sorted(entry["families"])
        assert entry["hand_proven"]["connectivity"]["routes"] == ["pcb.eco.describe"]
        assert entry["hand_proven"]["pcb-state"]["routes"] == ["design.pcb.apply"]


def test_the_26_12_hand_proven_families_join_with_their_routes(inputs):
    tmp_path, _ = inputs
    assert _run(tmp_path, "--proven", "variant-bom,multiboard,project-state,harness-multiboard",
                "--out", str(tmp_path / "list.json")) == 0
    doc = etch_compat.parse_list((tmp_path / "list.json").read_bytes())
    for entry in doc["entries"]:
        proven = entry["hand_proven"]
        assert proven["harness-multiboard"]["routes"] == ["harness.document.inspect", "harness.document.create",
                                                         "multiboard.assembly.initialize"]
        assert "design.variant.apply" in proven["variant-bom"]["routes"]
        assert proven["multiboard"]["routes"] == ["multiboard.native_types"]
        assert proven["project-state"]["routes"] == ["project.options.pull"]
        assert not any("proof_job" in proven[name] for name in proven)


def test_proven_refuses_a_family_without_a_documented_hand_proof(inputs, capsys):
    tmp_path, _ = inputs
    assert _run(tmp_path, "--proven", "routing", "--out", str(tmp_path / "list.json")) == 2
    assert "--proven names routing" in capsys.readouterr().err and not (tmp_path / "list.json").exists()
