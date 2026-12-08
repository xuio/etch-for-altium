"""Behaviour of the pure board-sweep rules (BoardSweepCore through ProviderDataCli): geometry-key match outcome,
fresh DXF/DWG detection, DXF content readback and the native-teardrop set."""
import json
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"


def core(tmp_path: Path, spec: dict):
    path = tmp_path / "spec.json"
    path.write_text(json.dumps(spec))
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "board-sweep-core", "--spec", str(path)], text=True))["result"]


def test_geometry_key_match_zero_one_many_and_kind_filter(tmp_path: Path) -> None:
    candidates = [{"kind": "track", "fingerprint": "a"}, {"kind": "arc", "fingerprint": "a"}, {"kind": "track", "fingerprint": "b"},
                  {"kind": "track", "fingerprint": "a"}]
    assert core(tmp_path, {"op": "key-match", "candidates": candidates, "kind": "track", "key": "b"}) == {"outcome": "resolved", "matches": [2]}
    assert core(tmp_path, {"op": "key-match", "candidates": candidates, "kind": "track", "key": "a"}) == {"outcome": "ambiguous", "matches": [0, 3]}
    assert core(tmp_path, {"op": "key-match", "candidates": candidates, "kind": "arc", "key": "a"}) == {"outcome": "resolved", "matches": [1]}
    assert core(tmp_path, {"op": "key-match", "candidates": candidates, "kind": None, "key": "a"})["outcome"] == "ambiguous"
    assert core(tmp_path, {"op": "key-match", "candidates": candidates, "kind": "track", "key": "zz"}) == {"outcome": "not_found", "matches": []}
    # A changed fingerprint never matches by case folding either.
    assert core(tmp_path, {"op": "key-match", "candidates": candidates, "kind": "track", "key": "B"})["outcome"] == "not_found"


def test_fresh_dxf_detection_new_changed_rewritten_and_untouched(tmp_path: Path) -> None:
    before = {"C:\\o\\old.dxf": {"sha256": "1", "ticks": 10}, "C:\\o\\same.dxf": {"sha256": "2", "ticks": 20}, "C:\\o\\rewritten.dwg": {"sha256": "3", "ticks": 30}}
    after = [{"path": "C:\\o\\old.dxf", "sha256": "1b", "ticks": 11}, {"path": "C:\\o\\same.dxf", "sha256": "2", "ticks": 20},
             {"path": "C:\\o\\rewritten.dwg", "sha256": "3", "ticks": 31}, {"path": "C:\\o\\new.DXF", "sha256": "4", "ticks": 40},
             {"path": "C:\\o\\report.txt", "sha256": "5", "ticks": 50}]
    assert core(tmp_path, {"op": "fresh-dxf", "before": before, "after": after}) == ["C:\\o\\new.DXF", "C:\\o\\old.dxf", "C:\\o\\rewritten.dwg"]
    assert core(tmp_path, {"op": "fresh-dxf", "before": before, "after": [after[1]]}) == []


def test_dxf_content_needs_an_entity_or_a_layer_besides_zero(tmp_path: Path) -> None:
    assert core(tmp_path, {"op": "dxf-content", "layers": ["0"], "entities": 0}) is False
    assert core(tmp_path, {"op": "dxf-content", "layers": [], "entities": 0}) is False
    assert core(tmp_path, {"op": "dxf-content", "layers": ["0"], "entities": 3}) is True
    assert core(tmp_path, {"op": "dxf-content", "layers": ["0", "TopLayer"], "entities": 0}) is True


def test_native_teardrops_exclude_managed_ones(tmp_path: Path) -> None:
    flags = [True, False, True, True, False]
    assert core(tmp_path, {"op": "native-teardrops", "flags": flags, "managed": []}) == [0, 2, 3]
    # An etch-managed teardrop that also carries the native flag is counted once, as managed only.
    assert core(tmp_path, {"op": "native-teardrops", "flags": flags, "managed": [2, 4]}) == [0, 3]
