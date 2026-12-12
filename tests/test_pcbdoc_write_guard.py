"""BOARDFIX4: every action that writes a PcbDoc calls the shared write precondition
DesignPcbStateActions.RequireWritablePcbDoc (open modified document -> UNSAVED_DOCUMENT_CHANGES, read-only file ->
PCBDOC_READ_ONLY) before its first Altium write; the codes are listed once as a common_errors group."""
import re
from pathlib import Path

from etch_for_altium import etch_actions

PLUGIN = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"
CALL = "DesignPcbStateActions.RequireWritablePcbDoc("
GROUP = "DesignPcbStateActions.RequireWritablePcbDoc"
#: PcbDoc writers (file -> number of call sites). DesignPcbStateActions (design.pcb.apply) calls it unqualified.
WRITERS = {
    "ConnectivityActions.cs": 1, "LibraryUpdateActions.cs": 1, "McadActions.cs": 1, "PcbActions.cs": 3,
    "PcbAdvancedActions.cs": 1, "PcbBoardConstraintMigration.cs": 1, "PcbConstraintRuleWrite.cs": 1,
    "PcbConstructionActions.cs": 1, "PcbConvertActions.cs": 1, "PcbDrillActions.cs": 1, "PcbEcoActions.cs": 1,
    "PcbEcoStateActions.cs": 1, "PcbExchangeActions.cs": 1, "PcbGridActions.cs": 1, "PcbRuleActions.cs": 1,
    "PcbRuleImportActions.cs": 1, "PcbRuleSystem.cs": 3, "PcbStackupActions.cs": 1, "PcbTopologyActions.cs": 1,
    "RoomActions.cs": 1, "SwapOptimizerActions.cs": 3,
}
#: Writer actions whose handler (or a helper the catalogue generator follows) calls the precondition.
LISTED = (
    "design.pcb.apply", "design.pcb.copper.apply", "design.swap_optimizer.run", "pcb.initialize", "pcb.connectivity.apply",
    "pcb.convert.apply", "pcb.grids.apply", "pcb.drill_pairs.apply", "pcb.rules.apply", "pcb.rules.import",
    "pcb.footprints_update.apply", "pcb.maintenance.run", "pcb.construction.apply", "pcb.import", "pcb.room.apply",
    "pcb.stackup.apply", "pcb.mcad.apply", "pcb.constraints.schematic.apply", "project.constraint_manager.migrate",
)
#: BOARDFIX5: writers that reach the precondition only through a private helper of their own class
#: (PcbEcoStateActions.RequireClean, PcbConstraintRuleWrite.ApplyCore); the generator follows such helpers.
VIA_PRIVATE_HELPER = ("pcb.eco_from_schematic", "pcb.constraints.clearance.apply", "pcb.constraints.rule.apply")


def _source(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_every_pcbdoc_writer_calls_the_shared_write_precondition():
    found = {path.name: path.read_text(encoding="utf-8").count(CALL) for path in sorted(PLUGIN.glob("*.cs"))}
    assert {name: count for name, count in found.items() if count} == WRITERS
    assert "RequireWritablePcbDoc(client, input.Path);" in _source("DesignPcbStateActions.cs")


def test_each_pcbdoc_mutation_check_is_preceded_by_the_precondition():
    # Every inline "open modified PcbDoc" refusal in a writer has the shared call within the 3 lines above it.
    for name in WRITERS:
        lines = _source(name).splitlines()
        for index, line in enumerate(lines):
            if '"UNSAVED_DOCUMENT_CHANGES"' in line and "PcbDoc" in line and "Refusing" in line:
                assert any(CALL in previous for previous in lines[max(0, index - 4):index]), f"{name}:{index + 1}"


def test_precondition_messages_are_neutral_and_a_missing_file_is_left_to_the_caller():
    source = _source("DesignPcbStateActions.cs")
    body = source[source.index("internal static void RequireWritablePcbDoc"):]
    body = body[:body.index("\n    }\n")]
    assert "Apply refuses" not in body
    assert re.search(r"File\.Exists\(path\) && File\.GetAttributes\(path\)", body)


def test_writer_actions_reference_the_common_group_without_per_action_growth():
    for action in LISTED:
        value = etch_actions.describe(action)
        assert GROUP in (value.get("common_errors") or {}), action
        assert "PCBDOC_READ_ONLY" not in value["errors"], action


def test_writers_reaching_the_precondition_through_a_private_helper_list_the_group():
    for action in VIA_PRIVATE_HELPER:
        value = etch_actions.describe(action)
        assert GROUP in (value.get("common_errors") or {}), action
        assert "PCBDOC_READ_ONLY" not in value["errors"], action
        line = next(l for l in etch_actions.describe_lines(value) if l.startswith("common errors via " + GROUP))
        assert "only when the action writes" in line, action
