"""harness.inspect lists a project's Harness Design documents.

Wiring diagrams (*.WirDoc) and layout drawings (*.LdrDoc) carry no schematic harness connectors or nets, so the
count filter that builds `documents` skipped them and a project holding an etch-created wiring diagram read as
0 documents. They now get their own census (`harness_documents`); `documents` keeps its meaning."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/WorkspaceActions.cs").read_text(encoding="utf-8")
HARNESS_DOCS = (ROOT / "native/managed-plugin/src/Etch.Plugin/HarnessDocumentActions.cs").read_text(encoding="utf-8")


def _body(marker: str) -> str:
    start = SOURCE.index(marker)
    return SOURCE[start:SOURCE.index("\n    }\n", start)]


def test_census_runs_before_the_harness_count_filter():
    body = _body("internal static object BuildHarnessInspection")
    census = body.index("HarnessDesignKind(document.DM_FullPath(), document.DM_DocumentKind())")
    assert census < body.index("DM_HarnessConnectorCount() == 0 && document.DM_HarnessNetCount() == 0")
    assert "harness_document_count = harnessDocuments.Count" in body and "harness_documents = " in body
    # The existing field keeps its meaning (documents with schematic harness connectors or nets).
    assert "document_count = documents.Count" in body


def test_design_kinds_match_the_harness_document_actions():
    kinds = _body("internal static string? HarnessDesignKind")
    for kind, native, extension in (("wiring-diagram", "HarnessWiringDiagram", ".WirDoc"),
                                    ("layout-drawing", "HarnessLayoutDrawing", ".LdrDoc")):
        assert f'["{kind}"] = ("{native}", "{extension}")' in HARNESS_DOCS
        assert f'"{extension}"' in kinds and f'"{native}"' in kinds and f'return "{kind}"' in kinds
