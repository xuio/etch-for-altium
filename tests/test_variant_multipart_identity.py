"""Compiled multipart identity census folds a variant-suffixed uid onto its base (ALT-MULTIPART-CONFLICT).

Live evidence (par4, E1-VARIANTS14, journal14, apply rolled back): after the alternate R7 -> Res1 in variant Alt12 was
written, the compiled project listed R7 twice, `\\RXRCHMUW` and `\\RXRCHMUW@Alt12`, same sheet, empty source uid, and the
H4 guard raised COMPILED_COMPONENT_MULTIPART_IDENTITY_CONFLICT. Ruling (main 22:18): `<uid>@<variant>` is the SAME
identity as `<uid>` (an alternate is a variation of the placed component, not a second part). The fold applies only
when the suffix names a project variant; two different base uids still conflict."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess

import pytest

from test_variant_comment_echo import CLI

ROOT = Path(__file__).resolve().parents[1]
MIRROR = (ROOT / "native/managed-plugin/src/Etch.Plugin/VariantMirrorActions.cs").read_text()
SHEET = "SL1 Xilinx Spartan-IIE PQ208 Rev1.02.SchDoc"


def _row(uid: str, sheet: str = SHEET, source_uid: str = "") -> dict:
    return {"physical_designator": "R7", "source_relative_path": sheet, "source_unique_id": source_uid, "unique_id": uid}


def _census(tmp_path: Path, rows: list[dict], variants: list[str]) -> list[str]:
    path = tmp_path / "census.json"
    path.write_text(json.dumps({"variant_names": variants, "rows": rows}), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "compiled-identity-census", "--census", str(path)],
                            capture_output=True, text=True, check=True)
    return json.loads(result.stdout.strip().splitlines()[-1])["identities"]


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_journal14_variant_suffixed_uid_is_one_identity(tmp_path):
    # Verbatim identities from journal14: [<sheet> |  | \RXRCHMUW] ; [<sheet> |  | \RXRCHMUW@Alt12]
    identities = _census(tmp_path, [_row("\\RXRCHMUW"), _row("\\RXRCHMUW@Alt12")], ["Alt12"])
    assert identities == [f"{SHEET}\n\n\\RXRCHMUW"]


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_two_different_base_uids_still_conflict(tmp_path):
    identities = _census(tmp_path, [_row("\\RXRCHMUW"), _row("\\QQQQQQQQ@Alt12")], ["Alt12"])
    assert len(identities) == 2


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_suffix_that_names_no_variant_does_not_fold(tmp_path):
    identities = _census(tmp_path, [_row("\\RXRCHMUW"), _row("\\RXRCHMUW@Other")], ["Alt12"])
    assert len(identities) == 2


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_different_sheets_still_conflict(tmp_path):
    identities = _census(tmp_path, [_row("\\RXRCHMUW"), _row("\\RXRCHMUW@Alt12", sheet="Other.SchDoc")], ["Alt12"])
    assert len(identities) == 2


def test_plugin_guard_uses_the_census_and_keeps_the_base_row():
    start = MIRROR.index('"COMPILED_COMPONENT_MULTIPART_IDENTITY_CONFLICT"')
    block = MIRROR[MIRROR.rindex("foreach", 0, start) : start]
    assert "VariantMirrorCodec.CompiledIdentities(" in block, block
    assert "if (identities.Length != 1)" in MIRROR
    assert "VariantMirrorCodec.CompiledBaseUniqueId(" in MIRROR
