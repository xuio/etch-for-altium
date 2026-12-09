"""SchLib transfer readback: a primitive-count mismatch names the lost/changed kinds (source vs reopened
copy), so a 29 -> 9 rollback (live: SpiritLevel 2N7002) says which primitives did not survive."""
from __future__ import annotations

from providerdata_cli import run_json


def diff(expected, actual):
    return run_json("primitive-kind-diff", [{"expected": expected, "actual": actual}])[0]


def test_equal_kinds_give_no_rows():
    kinds = ["ePin", "ePolyline", "ePin"]
    assert diff(kinds, list(reversed(kinds))) == {"rows": [], "expected": {"ePin": 2, "ePolyline": 1}}


def test_lost_and_changed_kinds_are_listed_sorted_compact():
    src = ["ePolyline"] * 15 + ["ePolygon"] * 2 + ["ePin"] * 3 + ["eDesignator", "eParameter", "eParameter"]
    dst = ["ePin"] * 3 + ["eDesignator", "eParameter", "eParameter", "ePolyline", "eLine"]
    assert diff(src, dst)["rows"] == [["eLine", 0, 1], ["ePolygon", 2, 0], ["ePolyline", 15, 1]]


def test_missing_kind_names_count_as_unknown():
    assert diff(["ePin", None, ""], ["ePin"])["rows"] == [["unknown", 2, 0]]
