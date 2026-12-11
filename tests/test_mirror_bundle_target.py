"""PULL-SAFE1: a mirror publish (design.pcb.pull, design.mba.pull, design.variant.pull) replaces its output_directory
(move aside + delete), so the shared MirrorBundleTarget check refuses a target that is or contains the source
document's folder, or that exists, is not empty and is not an earlier bundle of the same kind. Found live by
BATCH-FIX6C: a pull with --bundle = the board's own folder deleted the board copy."""
from __future__ import annotations

import json
import re
import subprocess
import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from etch_for_altium import etch_errors  # noqa: E402
from providerdata_cli import LAZY_CLI  # noqa: E402

PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
PUBLISHERS = {
    "PcbMirrorActions.cs": "pcbdoc",
    "MbaMirrorActions.cs": "mbadoc",
    "VariantMirrorActions.cs": "project-variants",
}
CODE = "BUNDLE_OUTPUT_UNSAFE"


def _bundle(folder: Path, kind: str) -> Path:
    (folder / "objects" / "sha256" / "ab").mkdir(parents=True)
    (folder / "objects" / "sha256" / "ab" / "cd").write_bytes(b"x")
    manifest = {"schema": "org.etch.design-manifest", "version": "1", "document_kind": kind}
    (folder / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
    return folder


@pytest.fixture()
def board(tmp_path: Path) -> Path:
    folder = tmp_path / "s1" / "Bench1R"
    folder.mkdir(parents=True)
    for name in ("Bench1R.PcbDoc", "Bench1R.PrjPcb", "Bench1R.PrjPcbStructure", "A.SchDoc", "B.SchDoc", "C.SchDoc"):
        (folder / name).write_bytes(name.encode())
    return folder / "Bench1R.PcbDoc"


def _check(cases: list[dict]) -> list[dict]:
    spec = cases[0]["output"] + ".spec.json"
    Path(spec).write_text(json.dumps(cases), encoding="utf-8")
    out = subprocess.run(["dotnet", str(LAZY_CLI), "mirror-bundle-target", "--spec", spec],
                         capture_output=True, text=True, check=True)
    Path(spec).unlink()
    return json.loads(out.stdout)


def _one(output: Path | str, source: Path, kind: str = "pcbdoc") -> dict:
    return _check([{"output": str(output), "source": str(source), "kind": kind}])[0]


def test_output_equal_to_the_board_folder_is_refused_and_the_board_stays(board):
    before = sorted(p.name for p in board.parent.iterdir())
    result = _one(board.parent, board)
    assert result == {"code": CODE, "reason": "output-holds-source", "found_document_kind": None}
    assert sorted(p.name for p in board.parent.iterdir()) == before


def test_output_with_trailing_separator_or_parent_of_the_board_is_refused(board):
    assert _one(str(board.parent) + "/", board)["reason"] == "output-holds-source"
    assert _one(board.parent.parent, board)["reason"] == "output-holds-source"


def test_board_folder_that_also_holds_a_prior_bundle_is_still_refused(board):
    _bundle(board.parent, "pcbdoc")
    assert _one(board.parent, board)["reason"] == "output-holds-source"


def test_non_bundle_folder_with_a_file_is_refused(board, tmp_path):
    other = tmp_path / "notes"
    other.mkdir()
    (other / "keep.txt").write_text("keep", encoding="utf-8")
    assert _one(other, board) == {"code": CODE, "reason": "output-not-a-bundle", "found_document_kind": None}
    assert (other / "keep.txt").read_text(encoding="utf-8") == "keep"


def test_prior_bundle_of_another_kind_or_unreadable_manifest_is_refused(board, tmp_path):
    mba = _bundle(tmp_path / "mba", "mbadoc")
    assert _one(mba, board) == {"code": CODE, "reason": "output-other-bundle-kind", "found_document_kind": "mbadoc"}
    broken = tmp_path / "broken"
    broken.mkdir()
    (broken / "manifest.json").write_text("{not json", encoding="utf-8")
    assert _one(broken, board)["reason"] == "output-other-bundle-kind"
    foreign = tmp_path / "foreign"
    foreign.mkdir()
    (foreign / "manifest.json").write_text(json.dumps({"document_kind": "pcbdoc"}), encoding="utf-8")
    assert _one(foreign, board)["reason"] == "output-other-bundle-kind"


def test_earlier_bundle_new_folder_and_empty_folder_are_accepted(board, tmp_path):
    prior = _bundle(tmp_path / "pull1", "pcbdoc")
    empty = tmp_path / "pull2"
    empty.mkdir()
    inside = board.parent / "pull3"
    cases = [
        {"output": str(prior), "source": str(board), "kind": "pcbdoc"},
        {"output": str(empty), "source": str(board), "kind": "pcbdoc"},
        {"output": str(tmp_path / "pull4"), "source": str(board), "kind": "pcbdoc"},
        {"output": str(inside), "source": str(board), "kind": "pcbdoc"},
        {"output": str(_bundle(tmp_path / "var", "project-variants")), "source": str(board.with_suffix(".PrjPcb")),
         "kind": "project-variants"},
    ]
    assert [r["code"] for r in _check(cases)] == [None] * len(cases)


@pytest.mark.parametrize("name,kind", sorted(PUBLISHERS.items()))
def test_every_publisher_checks_the_target_before_reading_or_publishing(name, kind):
    text = (PLUGIN / name).read_text(encoding="utf-8")
    check = text.index("MirrorBundleTarget.Check(output, path, \"" + kind + "\")")
    assert check < text.index("var manifestPath = Path.Combine(output, \"manifest.json\")")
    assert check < text.index("Directory.Move(output, backup)")
    assert re.search(r'throw new ApiException\(409, "BUNDLE_OUTPUT_UNSAFE",', text[check:check + 400])
    assert text.count("Directory.Move(output, backup)") == 1


@pytest.mark.parametrize("kind", sorted(set(PUBLISHERS.values())))
def test_publisher_kinds_match_the_codec_document_kind(kind):
    codecs = "".join(p.read_text(encoding="utf-8") for p in
                     (ROOT / "native/managed-plugin/src/Etch.ProviderData").glob("*MirrorCodec.cs"))
    assert f'["document_kind"] = "{kind}"' in codecs


def test_error_code_is_registered_with_a_fix_reason():
    assert CODE in etch_errors.CODES
    retryable, next_kind, reason = etch_errors.CODES[CODE]
    assert retryable is False and next_kind is None and "output_directory" in reason
