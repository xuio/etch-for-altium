"""schematic.component_links library paths (LINKSPATH1).

- Plan, apply and the post-save readback share one normaliser (ComponentLinkPathCore + LibraryPath): a
  non-canonical library_path (doubled separators, `..`, forward slashes on Windows) plans and reads back equal
  instead of rolling back SCHEMATIC_COMPONENT_LINK_READBACK_MISMATCH (LINKSBAKLIVE1 Flag 1).
- library_path / footprint_library_path must name a library kind Altium accepts for the field, else
  LINK_LIBRARY_KIND_INVALID (LINKSBAKLIVE1 Flag 2: any existing file was accepted).
"""

from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

from providerdata_cli import LAZY_CLI

ROOT = Path(__file__).resolve().parents[1]
ACTIONS = ROOT / "native/managed-plugin/src/Etch.Plugin/SchematicComponentLinkActions.cs"


def _cli(*args: str) -> tuple[int, dict]:
    done = subprocess.run(["dotnet", str(LAZY_CLI), "component-link-path", *args], capture_output=True, text=True, check=False)
    return done.returncode, json.loads(done.stdout)


def test_non_canonical_path_reads_back_equal(tmp_path: Path) -> None:
    library = tmp_path / "lib" / "Parts.SchLib"
    stored = str(library)
    raw = f"{tmp_path}//lib/../lib/./Parts.SchLib"
    rc, reply = _cli("--field", "library_path", "--path", raw, "--stored", stored)
    assert rc == 0, reply
    assert reply["normalised"] == str(Path(tmp_path, "lib", "Parts.SchLib"))
    assert reply["same"] is True
    rc, reply = _cli("--field", "footprint_library_path", "--path", raw.replace(".SchLib", ".PcbLib"),
                     "--stored", stored.replace(".SchLib", ".PCBLIB").upper())
    assert rc == 0 and reply["same"] is True, reply  # case-insensitive, as Windows paths


@pytest.mark.parametrize(("field", "name"), [
    ("library_path", "Bench1R.PrjPcbStructure"),
    ("library_path", "Parts.PcbLib"),
    ("footprint_library_path", "Parts.SchLib"),
    ("footprint_library_path", "Parts.DbLib"),
])
def test_wrong_library_kind_refused(tmp_path: Path, field: str, name: str) -> None:
    rc, reply = _cli("--field", field, "--path", str(tmp_path / name))
    assert rc == 3
    assert reply["error_code"] == "LINK_LIBRARY_KIND_INVALID"


@pytest.mark.parametrize(("field", "name"), [
    ("library_path", "a.SchLib"), ("library_path", "a.IntLib"), ("library_path", "a.DbLib"),
    ("library_path", "a.SvnDbLib"), ("footprint_library_path", "a.PcbLib"), ("footprint_library_path", "a.IntLib"),
])
def test_accepted_library_kinds(tmp_path: Path, field: str, name: str) -> None:
    rc, reply = _cli("--field", field, "--path", str(tmp_path / name))
    assert rc == 0 and "error_code" not in reply, reply


def test_plan_apply_readback_share_the_normaliser() -> None:
    source = ACTIONS.read_text(encoding="utf-8")
    # No comparison of a stored path against the raw operation string is left.
    assert not re.search(r"\.GetString\(\), StringComparison\.OrdinalIgnoreCase", source)
    assert source.count('LibraryPath(operation, "library_path")') == 3  # apply, readback, plan Matches
    assert source.count('LibraryPath(operation, "footprint_library_path")') == 3
    assert "_ = LibraryPath(value, name);" in source  # plan validation
    assert source.count("ComponentLinkPathCore.Same(") == 4
    assert "ComponentLinkPathCore.KindError(name, path)" in source
