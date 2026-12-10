"""Behavioural cases for two plugin cores that run on any OS (tool: native/managed-plugin/tools/ReadCoreTests).

LibraryIrCanonical: library.schema.plan checks bundles and library state on the provider hash basis library.refresh
stamps them with (before the fix every fresh bundle was refused STALE_CONTENT_HASH) and component/symbol/release IR on
the IR basis. CompileTransientRules: a read-only compile may change only clock special-string text on parameters and
free text strings (Altium's SpiritLevel example). The static checks pin that the plugin uses exactly these cores."""
import os
from pathlib import Path
import shutil
import subprocess

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
TOOL = ROOT / "native/managed-plugin/tools/ReadCoreTests/ReadCoreTests.csproj"
ENV = {**os.environ, "DOTNET_ROLL_FORWARD": "Major"}
CASES = [
    "bundle: refresh-stamped bundle accepted",
    "bundle: one changed pad refused (stale hash)",
    "bundle: resource order is not part of the provider hash (by design)",
    "bundle: model_path/unique_id are not part of the provider hash (by design)",
    "bundle: canonical output keeps the provider hash",
    "state: provider-stamped library state accepted",
    "component IR: IR-stamped document accepted",
    "component IR: changed field refused (stale hash)",
    "component IR: provider-basis stamp refused (bases are not interchangeable)",
    "component IR: non-integral number refused",
    "compile: parameter clock text change accepted",
    "compile: text string clock change accepted (SpiritLevel)",
    "compile: 24-hour clock text accepted",
    "compile: non-clock text change refused",
    "compile: clock to non-clock text refused",
    "compile: text string with a different unique id refused",
    "compile: object id change refused",
    "compile: designator change refused",
    "compile: designator with clock-like text refused",
    "compile: 'Free Documents' cleared on a parameter accepted",
    "compile: 'Free Documents' cleared on a text string refused",
    "compile: clock change with a moved location refused",
    "compile: description not bound to the text refused",
    "compile: invalid 24-hour value refused",
    "compile: =Time ticked between identifier and description reads accepted (CLOCK-SNAPSHOT-RACE)",
    "compile: =CurrentTime parameter ticked between reads accepted",
    "compile: raw text change refused even with clock-like evaluated text",
    "compile: raw text equal but moved refused",
    "sch ir: evaluated CurrentTime identifier does not change the spec",
    "sch ir: evaluated CurrentTime identifier keeps the parameter address",
    "sch ir: raw text edit changes the parameter address",
    "sch ir: non-text record keeps its identifier",
    "sch key: raw text key unchanged",
    "sch key: identifier key unchanged",
    "sch key: null text and identifier unchanged",
    "sch key and sch ir agree on identity (9:31:58 AM/=CurrentTime)",
    "sch key and sch ir agree on identity (Wire/null)",
    "sch key and sch ir agree on identity (x/)",
    "sch key and sch ir agree on identity (null/*)",
    "sch key: receipt raw-text kinds are the old RawTextKinds set",
    "pcb report: known names only",
    "pcb report: board information counts by family",
    "pcb report: components split top/bottom",
    "pcb report: drill table by size and plating, smd pads excluded",
    "pcb report: board information net and unrouted totals",
    "pcb report: netlist status rows sorted with node and unrouted counts",
    "pcb report: net without primitives listed with zero nodes",
    "pcb report: output independent of iteration order",
    "pcb report: testpoint vias counted as vias",
]


@pytest.fixture(scope="module")
def cases() -> set[str]:
    if not shutil.which("dotnet"):
        pytest.skip("the read-core cases require dotnet")
    result = subprocess.run(["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet"],
                            capture_output=True, text=True, timeout=900, env=ENV)
    lines = result.stdout.splitlines()
    assert any(line.endswith(" 0 failed") for line in lines), result.stdout[-4000:] + result.stderr[-2000:]
    assert result.returncode == 0, result.stdout[-4000:] + result.stderr[-2000:]
    return {line[5:] for line in lines if line.startswith("PASS ")}


@pytest.mark.parametrize("case", CASES)
def test_read_core(cases, case):
    assert case in cases


def test_plugin_uses_the_tested_cores():
    schema = (PLUGIN / "LibrarySchemaActions.cs").read_text(encoding="utf-8")
    assert "LibraryIrCanonical.Document(source)" in schema and "LibraryIrCanonical.StaleHash(value)" in schema
    assert "private static bool ProviderHashed" not in schema
    workspace = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")
    assert "=> CompileTransientRules.PermittedChange(before, after);" in workspace
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "LibraryIrCanonical.cs" in worker and "CompileTransientRules.cs" in worker
    assert "SchTextIdentity.cs" in worker
    state = (PLUGIN / "SchematicStateActions.cs").read_text(encoding="utf-8")
    assert "SchTextIdentity.ParameterUniqueId(encoded)" in state and "SchTextIdentity.Stabilize(specific, graphical.GetState_Text())" in state
    # One raw-text identity rule: script receipt keys and SCH IR specs share ScriptReceiptCore.SchIdentity and one kind list.
    script = (PLUGIN / "SystemScriptActions.cs").read_text(encoding="utf-8")
    assert "RawTextKinds = SchTextIdentity.KeyKinds;" in script
    identity = (PLUGIN / "SchTextIdentity.cs").read_text(encoding="utf-8")
    assert "ScriptReceiptCore.SchIdentity(" in identity
    core = (ROOT / "native/managed-plugin/src/Etch.ProviderData/ScriptReceiptCore.cs").read_text(encoding="utf-8")
    assert "{SchIdentity(identifier, rawText)}" in core and "rawText ?? identifier}" not in core
    inspect = (PLUGIN / "SchematicActions.cs").read_text(encoding="utf-8")
    assert 'withRaw["raw_text"]' in inspect


def test_snapshot_compiles_through_the_guarded_route():
    # project.snapshot runs only inside Altium; pin its wiring (live-proven on the SpiritLevel example).
    source = (PLUGIN / "ProjectSnapshotActions.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static object Snapshot(IClient client, JsonElement parameters)"):]
    body = body[:body.index("\n    }\n")]
    assert "WorkspaceActions.Compile(client," in body and 'load_mode = "loaded"' in body and "project.DM_Compile()" not in body
    assert 'version = "1.2.0"' in source and '"1.1.0" or "1.2.0"' in source


def test_compile_incremental_uses_the_guarded_compile_and_leases_its_documents():
    # COMPILE-EXPLAIN-DIVERGE (COMPILEX1, par4): on a freshly resolved hidden project a bare DM_Compile ran with
    # unloaded, unleased sheets: verify_full gave INCREMENTAL_COMPILE_DIVERGED (vacuous incremental snapshot) and
    # verify_full false gave UNEXPECTED_DOCUMENT_OPENED. Every full compile goes through the guarded route.
    source = (PLUGIN / "ProjectSnapshotActions.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static object CompileIncremental(IClient client, JsonElement parameters)"):]
    body = body[:body.index("\n    }\n")]
    assert "project.DM_Compile()" not in body and body.count("GuardedFullCompile(client, project)") == 2
    assert "AutomationModule.LeaseDocumentPaths(" in body and '"full-native-sources-not-loaded"' in body
    helper = source[source.index("private static bool GuardedFullCompile("):]
    assert "WorkspaceActions.CompileLeased(project, client)" in helper[:300]  # COMPILEX2: shared guarded helper
    explain = (PLUGIN / "CompileExplainActions.cs").read_text(encoding="utf-8")
    assert '"full-native-sources-not-loaded" =>' in explain


def test_pcb_inspect_report_uses_the_tested_core():
    # B16-REPORTS1: pcb.inspect report=<name> builds the PCB Reports menu data through PcbReportCore only, read-only.
    source = (PLUGIN / "PcbActions.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static object Inspect(IClient client, JsonElement parameters)"):]
    body = body[:body.index("\n    }\n")]
    assert '"report"' in body and "PcbReportCore.Known(" in body and "PCB_REPORT_UNKNOWN" in body
    assert "ReportItems(board)" in body and "guard.Seal(" in body
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "PcbReportCore.cs" in worker
    # B16-UNROUTED1: pads carry their copper island (typed per-net connectivity), not only connection objects.
    items = source[source.index("private static List<PcbReportItem> ReportItems(PCB.IPCB_Board board)"):]
    items = items[:items.index("\n    }\n")]
    assert "PcbRoutingPathActions.PadIslands(board, objects)" in items and "Island: islands.TryGetValue(primitive" in items
