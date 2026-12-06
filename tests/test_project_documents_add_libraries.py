"""project.documents.add adds project libraries and reads back all library sources (OutJobActions.cs)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/OutJobActions.cs").read_text()


def test_library_kinds_are_addable():
    line = next(value for value in SOURCE.splitlines() if "AddableDocumentKinds = new" in value)
    for kind in (".SchLib", ".PcbLib", ".IntLib", ".DbLib", ".SvnDbLib", ".WirDoc", ".LdrDoc"):
        assert f'"{kind}"' in line, kind


def test_result_reads_back_three_library_sources():
    block = SOURCE[SOURCE.index("internal static object LibrarySources("):SOURCE.index("internal static object Inspect(")]
    for member in ("DM_LogicalDocuments", "DM_SearchPaths", "DM_InstalledLibraries"):
        assert member in block, member
    for key in ("project_libraries", "search_paths", "installed_libraries"):
        assert key in block, key
    # No writes outside the project: installed libraries and search paths are read only.
    assert "DM_AddSearchPath" not in SOURCE
    assert SOURCE.count("libraries = LibrarySources(project)") == 2  # unchanged and added results


def test_added_paths_are_leased_to_the_lifecycle():
    block = SOURCE[SOURCE.index("internal static object AddDocuments("):SOURCE.index("internal static object LibrarySources(")]
    assert block.index("AutomationModule.LeaseDocumentPaths(paths);") < block.index("DM_AddSourceDocument")
