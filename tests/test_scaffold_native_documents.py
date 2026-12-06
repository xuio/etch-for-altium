"""Template-free scaffolds: Altium creates the SchDoc/PcbDoc/OutJob itself (ProjectScaffoldActions.cs, PcbActions.cs)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
SCAFFOLD = (ROOT / "ProjectScaffoldActions.cs").read_text()
PCB = (ROOT / "PcbActions.cs").read_text()


def test_native_route_is_open_new_document_plus_native_save_as():
    helper = SCAFFOLD[SCAFFOLD.index("internal static void CreateNativeDocument("):SCAFFOLD.index("private static string? OptionalTemplate(")]
    assert "IClientHelper.OpenNewDocument(client, kind," in helper
    assert "DoSafeChangeFileNameAndSave(path" in helper
    assert "File.WriteAllBytes" not in helper and "File.Copy" not in helper   # no fabricated binaries


def test_each_kind_uses_the_native_route_without_a_template():
    assert 'CreateNativeDocument(client, "SCH", "SCH", path);' in SCAFFOLD
    assert 'CreateNativeDocument(client, "OUTPUTJOB",' in SCAFFOLD
    assert 'ProjectScaffoldActions.CreateNativeDocument(client, "PCB", "PCB", path);' in PCB
    # the sheet format and board outline steps still run after a native create
    apply = SCAFFOLD[SCAFFOLD.index("internal static object Apply("):]
    assert apply.index('CreateNativeDocument(client, "SCH"') < apply.index("PrepareEmptySheet(client, path, sheet);")
    assert 'Required(document, "template")' not in SCAFFOLD
