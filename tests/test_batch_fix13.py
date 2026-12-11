"""BATCH-FIX13: F8 (sheet_plan.plan checks the new-sheet template at plan time), F9 (the AltiumEnumTests lookup cost
bound survives a loaded host), F11b (a new candidate sheet without template_path is Altium's native new SchDoc, as
project.scaffold makes it), F12 (pytest-xdist workers never build the same .NET tool at once) and F13 (a sheet plan
for a new sheet adds one SchDoc to the existing project instead of scaffolding a project into its folder)."""
import re
import subprocess
import sys
import textwrap
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SHEET = (PLUGIN / "SheetDrawingPlanActions.cs").read_text(encoding="utf-8")


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    end = text.find("\n    }\n", start)
    return text[start:end]


def test_f8_plan_accepts_and_checks_template_path():
    only = re.search(r'JsonFields\.Only\(parameters, "schematic\.sheet_plan\.plan params",([^)]*)\)', SHEET)
    assert only and '"template_path"' in only.group(1)
    assert '"TEMPLATE_INVALID"' in SHEET and '"TEMPLATE_NOT_FOUND"' in SHEET
    assert '"native-new"' in SHEET and '["new_sheet"]' in SHEET


def test_f11b_new_sheet_without_template_is_native():
    scaffold = _body(SHEET, "private static void Scaffold(IClient client, Request request)")
    assert "TEMPLATE_REQUIRED" not in scaffold
    assert "template = request.TemplatePath" in scaffold


def test_f13_new_sheet_joins_the_existing_project():
    scaffold = _body(SHEET, "private static void Scaffold(IClient client, Request request)")
    add = _body(SHEET, "private static void AddSheetToProject(IClient client, Request request")
    # An existing project gets one new SchDoc (template copy or Altium's native new sheet) added natively; the
    # whole-project scaffold (empty destination only) stays for a project that does not exist yet.
    assert "File.Exists(request.ProjectPath)" in scaffold and "AddSheetToProject(client, request" in scaffold
    assert "ProjectScaffoldActions.CreateBlankSchDoc(client, request.TargetPath, request.TemplatePath" in add
    assert "DM_AddSourceDocument(request.TargetPath)" in add and "DoSafeFileSave" in add
    assert "DM_IndexOfSourceDocument(request.TargetPath)" in add


def test_f9_lookup_bound_is_min_of_rounds():
    program = (ROOT / "native/managed-plugin/tools/AltiumEnumTests/Program.cs").read_text(encoding="utf-8")
    perf = program[program.index("// --- cost of a lookup"):]
    assert "lookup_rounds" in perf and "Math.Min(" in perf


def test_f12_project_lock_serializes_workers(tmp_path):
    project = tmp_path / "Tool" / "Tool.csproj"
    project.parent.mkdir()
    project.write_text("<Project />", encoding="utf-8")
    log = tmp_path / "log.txt"
    script = textwrap.dedent(f"""
        import sys, time
        sys.path.insert(0, {str(ROOT / 'tests')!r})
        from dotnet_lock import project_lock
        from pathlib import Path
        with project_lock(Path({str(project)!r})):
            with open({str(log)!r}, "a") as out:
                out.write(f"start {{time.monotonic()}}\\n")
            time.sleep(0.4)
            with open({str(log)!r}, "a") as out:
                out.write(f"end {{time.monotonic()}}\\n")
    """)
    workers = [subprocess.Popen([sys.executable, "-c", script]) for _ in range(3)]
    assert [worker.wait(timeout=30) for worker in workers] == [0, 0, 0]
    kinds = [line.split()[0] for line in log.read_text(encoding="utf-8").splitlines()]
    assert kinds == ["start", "end"] * 3


def test_f12_plugin_core_cases_build_under_the_lock():
    text = (ROOT / "tests/test_plugin_core_cases.py").read_text(encoding="utf-8")
    assert "from dotnet_lock import project_lock" in text and "with project_lock(project):" in text
