"""Projects whose sheets show a clock special string (Altium's SpiritLevel example) compile cleanly in reads.

1. Compile re-evaluates =CurrentTime on free text strings (object id 22) as well as on parameters (object id 27);
   the transient-drift guard refused the text-string case as COMPILE_TRANSIENT_NATIVE_DRIFT in
   schematic.topology.inspect. Only the displayed clock text may change; every other property must stay equal.
2. project.snapshot compiled with a bare DM_Compile: the sheets it opened were unleased
   (UNEXPECTED_DOCUMENT_OPENED) and a fresh sheet could stay modified. It now uses the guarded compile route."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
WORKSPACE = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")
SNAPSHOT = (PLUGIN / "ProjectSnapshotActions.cs").read_text(encoding="utf-8")


def _body(source: str, marker: str) -> str:
    start = source.index(marker)
    return source[start:source.index("\n    }\n", start)]


def test_clock_text_allowance_is_limited_to_parameters_and_text_strings():
    assert 'ClockTextObjects = new() { [27] = "Parameter ", [22] = "Text String " }' in WORKSPACE
    body = _body(WORKSPACE, "private static bool PermittedCompileParameterChange")
    # Same object, same unique id, description bound to the displayed text, all other fields equal, clock pattern.
    assert "ClockTextObjects.TryGetValue(id, out var prefix)" in body and 'DeepEquals(before["unique_id"], after["unique_id"])' in body
    assert "prefix + (oldValue" in body and "JsonNode.DeepEquals(oldShape, newShape)" in body
    assert r'^\d{1,2}:\d{2}:\d{2} (AM|PM)$' in body
    assert 'id == 27 && oldValue == "Free Documents"' in body


def test_snapshot_compiles_through_the_guarded_route():
    body = _body(SNAPSHOT, "internal static object Snapshot(IClient client, JsonElement parameters)")
    assert "WorkspaceActions.Compile(client," in body and 'load_mode = "loaded"' in body
    assert "project.DM_Compile()" not in body
    assert '"PROJECT_COMPILE_FAILED"' in body
