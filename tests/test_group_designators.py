"""pcb.groups.apply re-places the moved parts' designators (default "auto") and counts silkscreen DRC rows.

Live 2026-12-08 on the demo board copy (13 parts grouped): designators kept -> 7 silk/text DRC rows after the apply;
Altium's own AutoPosition_NameComment -> 12; the silkscreen auto placer -> 0.
"""

from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbGroupActions.cs"


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    depth = 0
    for index in range(text.index("{", start), len(text)):
        depth += {"{": 1, "}": -1}.get(text[index], 0)
        if depth == 0:
            return text[start:index + 1]
    raise AssertionError(f"unterminated body: {signature}")


def test_apply_places_designators_after_the_pose_readback_and_before_the_final_drc():
    apply = _body(SOURCE.read_text(encoding="utf-8"), "internal static object Apply(")
    assert 'JsonFields.String(parameters, "designators", "auto")' in apply
    assert 'designatorMode is not ("auto" or "keep")' in apply
    readback = apply.index("Readback(reopened, moves)")
    silk = apply.index("PcbBoardFinishActions.SilkscreenApply(client")
    assert readback < silk < apply.index("var drcAfter")
    call = apply[silk:apply.index("var drcAfter")]
    assert "expected_sha256 = PcbTopologyActions.Hash(context.Path)" in call and "auto = new { }" in call
    assert 'move["designator"]' in call  # only the moved parts
    assert ".AutoPosition_NameComment()" not in SOURCE.read_text(encoding="utf-8")  # measured worse than the placer


def test_drc_summary_counts_silk_rows():
    drc = _body(SOURCE.read_text(encoding="utf-8"), "static object Drc(IClient client, string path)")
    assert "silk_rows =" in drc and '"Silk"' in drc and '"Text"' in drc
