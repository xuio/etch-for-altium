"""The four-channel audio test board's system driver (examples/test-boards/audio4/build_system.py) and the
multiboard.inspect lifecycle lease it depends on (E2-MCMB7)."""
import importlib.util
import re
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("audio4_build_system", ROOT / "examples/test-boards/audio4/build_system.py")
DRIVER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(DRIVER)
MULTIBOARD = (ROOT / "native/managed-plugin/src/Etch.Plugin/MultiBoardActions.cs").read_text()


def _system(refuse_create=False, existing=()):
    system = DRIVER.System.__new__(DRIVER.System)
    system.audio_dir, system.supply_dir = r"C:\w\EtchAudio4", r"C:\s\EtchDemoUsbLdo"
    system.audio_prj, system.audio_pcb = system.audio_dir + r"\EtchAudio4.PrjPcb", system.audio_dir + r"\EtchAudio4.PcbDoc"
    system.supply_prj, system.supply_pcb = system.supply_dir + r"\EtchDemoUsbLdo.PrjPcb", system.supply_dir + r"\EtchDemoUsbLdo.PcbDoc"
    system.system_dir = r"C:\w\Audio4System"
    calls = []

    def call(stage, action, params):
        calls.append((action, params.get("project_path") or params.get("path")))
        if action == "multiboard.project.create" and refuse_create:
            raise RuntimeError(action)
        return {}

    system.call = call
    system.sha = lambda path: "ab" * 32 if path in existing else None
    return system, calls


def _reopened_after_create(calls, system):
    create = [action for action, _ in calls].index("multiboard.project.create")
    return [path for action, path in calls[create:] if action == "workspace.open_project"] == [system.audio_prj, system.supply_prj]


def test_children_are_reopened_after_a_successful_create_before_the_inspection():
    system, calls = _system()
    system.multiboard()
    assert _reopened_after_create(calls, system)
    actions = [action for action, _ in calls]
    assert actions.index("workspace.open_project") < actions.index("multiboard.inspect")


def test_children_are_reopened_when_the_create_is_refused():
    system, calls = _system(refuse_create=True)
    with pytest.raises(RuntimeError):
        system.multiboard()
    assert _reopened_after_create(calls, system)
    assert "multiboard.inspect" not in [action for action, _ in calls]


def test_harness_creates_the_wiring_diagram_once_and_reuses_an_existing_one():
    wir = r"C:\w\EtchAudio4\SupplyCable.WirDoc"
    system, calls = _system()
    system.harness()
    assert [action for action, _ in calls] == ["harness.document.create", "harness.wiring.apply", "harness.document.inspect"]
    # A free document: Altium connects harness wire ends only in a .PrjHar or in Free Documents, not in a .PrjPcb.
    assert calls[0] == ("harness.document.create", wir)
    system, calls = _system(existing={wir})
    system.harness()
    assert [action for action, _ in calls] == ["harness.wiring.apply", "harness.document.inspect"]


def test_multiboard_inspect_leases_the_document_it_opens():
    body = MULTIBOARD[MULTIBOARD.index("internal static object Inspect("):]
    body = body[:body.index("\n    }\n")]
    lease = body.index("AutomationModule.LeaseDocumentPaths([path]);")
    assert body.index('PathValue(parameters, "path", mustExist: true)') < lease < body.index("Open(client, path)")
    assert len(re.findall(r"LeaseDocumentPaths", body)) == 1


def test_harness_document_is_created_before_the_multiboard_project():
    # Creating the wiring diagram after the PrjMbd create fails with a duplicate SupplyCable.WirDoc key (Altium-side
    # ordering), so the full run creates the harness document first.
    system, calls = _system()
    for stage in DRIVER.STAGES:
        if stage in ("harness", "multiboard"):
            getattr(system, stage)()
    actions = [action for action, _ in calls]
    assert actions.index("harness.document.create") < actions.index("multiboard.project.create")
