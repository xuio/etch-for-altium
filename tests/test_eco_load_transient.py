"""ECO-DIRTY1: `etch eco --apply` refused UNSAVED_DOCUMENT_CHANGES on a clean saved project because loading
the sheets set Altium's modified flag (no edit, no save; live par4 Bench1R after a component-links apply).

The ECO job clears such a load-transient flag on a sheet it loaded itself, under the SCH-REFRESH-TITLE rule
(DocumentLifecycleCore.OpenedModifiedRefusal: not open at job start, disk hash and in-memory fingerprint
unchanged since its own load), before the clean check. A sheet that was already open, or changed on disk or
in memory, stays modified and the clean check still refuses."""
import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
A, B = "sha256:" + "a" * 64, "sha256:" + "b" * 64
F, G = "48:sha256:" + "f" * 64, "49:sha256:" + "e" * 64


def _loaded_class() -> str:
    cs = (PLUGIN / "PcbEcoActions.cs").read_text()
    start = cs.index("internal sealed class SchematicSourcesLoaded")
    return cs[start:cs.index("internal static void Close(IClient client, string path)", start)]


def test_the_eco_sheet_loader_records_hash_before_and_fingerprint_after_its_own_load():
    cls = _loaded_class()
    load = cls[cls.index("var openBefore = IClientHelper.GetDocumentByPath(client, path) is not null;"):cls.index("internal IReadOnlyList<string> Loaded")]
    assert load.index("DocumentLifecycleCore.TryFileSha256(path)") < load.index("source.DM_LoadDocument()")
    assert load.index("source.DM_LoadDocument()") < load.index("OpenedModifiedDocuments.InMemoryFingerprint(path)")
    # only sheets this call loaded itself are recorded (an already-open sheet is never cleared)
    assert "if (!openBefore)" in load


def test_the_load_transient_clear_uses_the_lifecycle_rule_and_never_saves():
    cls = _loaded_class()
    clear = cls[cls.index("internal object[] ClearLoadTransient()"):cls.index("public void Dispose()")]
    assert "DocumentLifecycleCore.OpenedModifiedRefusal(false, false," in clear
    assert "OpenedModifiedDocuments.InMemoryFingerprint(" in clear
    assert "DocumentLifecycleCore.TryFileSha256(" in clear
    assert clear.index("OpenedModifiedRefusal(") < clear.index("SetModified(false)")
    assert "if (refusal is null)" in clear
    assert "DoFileSave" not in clear and "DoSafeFileSave" not in clear
    for action in ("load-transient-cleared", "kept-modified"):
        assert f'"{action}"' in clear


def test_eco_apply_clears_the_load_transient_after_compare_and_before_the_clean_check():
    state = (PLUGIN / "PcbEcoStateActions.cs").read_text()
    apply = state[state.index("internal static object Apply("):state.index("private static NativeComparison Compare(")]
    clear = apply.index("sheets.ClearLoadTransient()")
    assert apply.index("using var sheets = LoadSheets(") < apply.index("freshComparison = Compare(client,") < clear
    assert clear < apply.index("RequireClean(client, resources, sheets, loadTransient);")
    assert "sheet_load_transient = loadTransient" in apply


def test_the_load_transient_report_carries_the_disk_and_in_memory_evidence_per_sheet():
    clear = _loaded_class()
    clear = clear[clear.index("internal object[] ClearLoadTransient()"):]
    assert '"not-modified"' in clear and '"not-open"' in clear
    for field in ("disk_sha256_at_load", "disk_sha256_now", "fingerprint_at_load", "fingerprint_now"):
        assert clear.count(f"{field} = ") == 3, field  # not-open, not-modified, cleared/kept
    # The rule sees exactly the values the reply reports.
    assert "OpenedModifiedRefusal(false, false, record.Hash, hashNow, record.Fingerprint, fingerprintNow)" in clear


@pytest.mark.parametrize(("hash_now", "fingerprint_now", "refusal"), [
    (A, F, None),
    (A, G, "in-memory-changed"),
    (B, F, "file-hash-changed"),
    (A, None, "in-memory-unverifiable"),
])
def test_the_eco_clear_refuses_a_sheet_whose_memory_or_disk_differs_from_its_load(tmp_path: Path, hash_now, fingerprint_now, refusal):
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    path.write_text(json.dumps({"open_at_job_start": False, "action_mutating": False, "hash_at_open": A, "hash_now": hash_now,
                                "fingerprint_at_open": F, "fingerprint_now": fingerprint_now}), encoding="utf-8")
    result = json.loads(subprocess.check_output(["dotnet", str(CLI), "lifecycle-opened-modified", "--input", str(path)], text=True))
    assert result["refusal"] == refusal
    assert result["close_without_saving"] is (refusal is None)


def test_eco_apply_records_the_project_and_open_documents_before_it_resolves_the_project():
    """ECO-DIRTY1C (main 04:50): the job-start state is taken before the job's own project open."""
    state = (PLUGIN / "PcbEcoStateActions.cs").read_text()
    load = state[state.index("private static PcbEcoActions.SchematicSourcesLoaded LoadSheets"):]
    load = load[:load.index("\n    }\n")]
    assert load.index("SchematicSourcesLoaded.OpenAtJobStart(client, projectPath)") < load.index("WorkspaceActions.ResolveProject(")
    assert "new(client, project, openAtJobStart)" in load
    cls = _loaded_class()
    helper = cls[cls.index("internal static IReadOnlyCollection<string>? OpenAtJobStart("):cls.index("internal IReadOnlyList<string> Loaded")]
    assert "WorkspaceActions.ProjectRegistered(" in helper and "? null" in helper and "WorkActions.OpenDocumentPaths(client)" in helper


def test_the_eco_plan_job_records_job_start_and_its_dispose_clears_before_closing():
    """Live par4 eco7 (gen 5): the plan job left its load-modified sheets open; the apply job saw them open at its start."""
    eco = (PLUGIN / "PcbEcoActions.cs").read_text()
    plan = eco[eco.index("internal static object Plan(IClient client, JsonElement parameters)"):]
    plan = plan[:plan.index("project.DM_ClearViolations();")]
    assert plan.index("SchematicSourcesLoaded.OpenAtJobStart(client,") < plan.index("WorkspaceActions.ResolveProject(parameters)")
    assert "new SchematicSourcesLoaded(client, project, openAtJobStart)" in plan
    dispose = _loaded_class()
    dispose = dispose[dispose.index("public void Dispose()"):]
    assert dispose.index("ClearLoadTransient();") < dispose.index("foreach (var path in _loaded)")
    assert "SetModified" not in dispose and "DoFileSave" not in dispose


def test_only_a_project_this_job_opened_lets_the_loader_record_its_already_loaded_sheets():
    cls = _loaded_class()
    branch = cls[cls.index("if (source.DM_DocumentIsLoaded())"):cls.index("var openBefore = IClientHelper.GetDocumentByPath(client, path) is not null;")]
    # Null openAtJobStart = project open before the job: nothing recorded, so nothing cleared.
    assert "openAtJobStart is not null && !openBeforeJob.Contains(Path.GetFullPath(path))" in branch
    assert branch.index("if (byJobOpen)") < branch.index("_loadRecords[")
    assert "DocumentLifecycleCore.TryFileSha256(path), OpenedModifiedDocuments.InMemoryFingerprint(path)" in branch
    assert '"loaded-by-job-project-open"' in branch and '"already-loaded"' in branch


def test_the_eco_clean_refusal_carries_the_loader_routes_and_the_clear_evidence():
    state = (PLUGIN / "PcbEcoStateActions.cs").read_text()
    clean = state[state.index("private static void RequireClean("):]
    clean = clean[:clean.index("\n    }\n")]
    for field in ("paths = dirty", "project_open_at_job_start = sheets.ProjectOpenAtJobStart", "sheet_load_routes = sheets.Routes", "sheet_load_transient = loadTransient"):
        assert field in clean
    assert "RequireClean(client, resources, sheets, loadTransient);" in state
    assert "sheet_load_routes = sheets.Routes," in state[state.index("sheet_load_transient = loadTransient,"):]
    for route in ('"stale-refresh"', '"stale-refresh-open-before"', '"loaded"', '"loaded-open-before"'):
        assert route in _loaded_class()
