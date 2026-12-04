"""Source assertions for the multi-board guards added after session 4's P04/P05-M proofs (2026-10-04)."""
from pathlib import Path

POC = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"


def test_assembly_apply_compares_every_reopened_mate_by_content_not_id():
    source = (POC / "MultiBoardAssemblyActions.cs").read_text()
    apply = source[source.index("internal static object Apply(IClient client"):source.index("private static (MBA.IMBA_ServerModule Module")]
    assert apply.index("var expectedMates = MateContents(sdk.GetDataModel().GetMates());") < apply.index("sdk.UpdateAllParts();")
    assert "!actualMates.SequenceEqual(expectedMates, StringComparer.Ordinal)" in apply
    assert '"MBA_MATE_READBACK_MISMATCH"' in apply
    assert "MBA_MATE_REMOVE_READBACK_MISMATCH" not in apply and "TryFindMate(afterMates" not in apply
    contents = source[source.index("private static string[] MateContents("):source.index("private static MBA2.IMBA2_SDK_MatingPair FindMate(")]
    assert 'content.Remove("mate_id");' in contents and ".Order(StringComparer.Ordinal)" in contents
