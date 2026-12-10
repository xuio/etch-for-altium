"""Sheet-plan differential_pair_directive reaches the native apply (SHEETS-DIFFPAIR1, BENCH1 B1).

Altium forms a schematic differential pair from two nets named <pair>_P/<pair>_N that each carry a
Differential Pair directive (a parameter set with DifferentialPair=True). The plan object therefore names
one point on each net (at = positive, negative_at = negative) and lowers to two native rows of the
schematic.apply kind differential-pair. The host-side code needs Altium; these tests pin the contract
in the source.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"


def _source(name: str) -> str:
    return (SRC / name).read_text(encoding="utf-8")


def test_book_apply_no_longer_blocks_differential_pair_directive() -> None:
    source = _source("Etch.Plugin/SheetDrawingBookActions.cs")
    assert 'if (kind is "net_class_directive" or "differential_pair_directive")' not in source
    # The net class directive stays refused until its own native round trip is proven.
    assert 'if (kind == "net_class_directive")' in source
    assert "DIRECTIVE_NATIVE_NOT_PROMOTED" in source


def test_native_operations_lower_one_directive_per_net() -> None:
    source = _source("Etch.Plugin/SheetDrawingPlanActions.cs")
    assert '"differential_pair_directive" => "differential-pair",' in source
    block = source[source.index("internal static List<JsonObject> NativeOperations("):source.index("internal static string NativeKind(")]
    assert 'DifferentialPairNegativeId(' in block
    assert 'DifferentialPairNegativeProperties(' in block
    assert 'internal static string DifferentialPairNegativeId(string address) => address + ":negative";' in source


def test_native_properties_carry_the_fixed_differential_pair_parameter() -> None:
    source = _source("Etch.Plugin/SheetDrawingPlanActions.cs")
    block = source[source.index('case "differential_pair_directive":'):]
    block = block[:block.index("break;")]
    assert 'result["at_internal"] = at;' in block
    assert 'result["name"] = item["pair_name"]!.GetValue<string>();' in block
    assert '["DifferentialPair"] = "True"' in block


def test_plan_readback_requires_both_directives() -> None:
    source = _source("Etch.Plugin/SheetDrawingPlanActions.cs")
    assert "desiredNegative" in source
    assert "!ids.Contains(DifferentialPairNegativeId(address))" in source


def test_validator_requires_an_on_grid_negative_point() -> None:
    source = _source("Etch.ProviderData/SheetDrawingPlanV2Core.cs")
    assert '"differential_pair_directive" => ["kind", "id", "pair_name", "positive_net", "negative_net", "at", "negative_at"],' in source
    assert 'Point(item["negative_at"], out var negativeAt)' in source


def test_schematic_apply_keeps_the_differential_pair_row_kind() -> None:
    source = _source("Etch.Plugin/SchematicActions.cs")
    assert '"parameter-set" or "directive" or "differential-pair" => AltiumEnum.Value<SCH.TObjectId>("eParameterSet"),' in source
    assert "SchematicDirectivePlan.DifferentialPairParameters(" in source
