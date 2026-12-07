"""Classic rules versus the Constraint Manager (PcbRuleSystem.cs): detect, read, refuse, migrate only on confirm."""
from pathlib import Path

from etch_for_altium.etch_mcp_capabilities import ACTIONS

ROOT = Path(__file__).resolve().parents[1] / "native/managed-plugin"
PLUGIN = ROOT / "src/Etch.Plugin"
SOURCE = (PLUGIN / "PcbRuleSystem.cs").read_text()


def _between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


def test_detection_uses_typed_board_and_project_switches():
    assert "((RT_PCB.IPCB_BoardEx)(object)board).GetState_UseConstraintManager()" in SOURCE
    assert "properties.DM_ConstraintManagerFlow()" in SOURCE
    assert 'internal const string Classic = "classic";' in SOURCE
    assert 'internal const string ConstraintManager = "constraint_manager";' in SOURCE


def test_etch_never_switches_a_board_or_project_by_itself():
    # Only the confirmed migration calls Altium's switch, and no board setter is used anywhere.
    for path in PLUGIN.glob("*.cs"):
        text = path.read_text()
        assert "SetState_UseConstraintManager" not in text, path.name
        assert "SetIsConstraintManagerFlowEnabled" not in text, path.name
        if path.name != "PcbRuleSystem.cs":
            assert "DM_MigrateToConstraintManagerFlow" not in text, path.name
    for forbidden in ("ReOverlay", "File.WriteAllBytes", "File.WriteAllText", "SendInput", "PostMessage"):
        assert forbidden not in SOURCE, forbidden


def test_inspect_is_read_only_and_checks_the_file():
    inspect = _between(SOURCE, "internal static object Inspect(", "internal static object ProjectReadback(")
    for forbidden in ("DoSafeFileSave", "SetModified", "SetState_", "AddOrUpdate", "Remove"):
        assert forbidden not in inspect, forbidden
    assert 'throw new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", path);' in inspect
    assert "board_migration_pending" in inspect


def test_migration_needs_literal_true_confirm_and_hash_and_backs_up():
    migrate = _between(SOURCE, "internal static object Migrate(", "private static string[] PcbPaths(")
    confirm = migrate.index("confirm.ValueKind != JsonValueKind.True")
    assert confirm < migrate.index("DM_MigrateToConstraintManagerFlow()")
    assert '"MIGRATION_CONFIRM_REQUIRED"' in migrate
    assert '"NATIVE_STATE_STALE"' in migrate
    assert migrate.index("File.Copy(Path.Combine(folder, file), Path.Combine(backup, file), false)") < migrate.index(
        "DM_MigrateToConstraintManagerFlow()")
    assert '"CONSTRAINT_MIGRATION_ROLLED_BACK"' in migrate and "Restore(client, folder, backup" in migrate
    assert 'status = "already_constraint_manager"' in migrate


def test_every_classic_rule_writer_refuses_a_constraint_manager_board():
    rules = (PLUGIN / "PcbRuleActions.cs").read_text()
    apply = _between(rules, "internal static object Apply(", "var server = PCB.GlobalVars.PCBServer")
    assert 'PcbRuleSystem.RequireClassic(board, "pcb.rules.apply", path);' in apply
    for name in ("PcbRuleImportActions.cs", "PcbRuleExportActions.cs"):
        text = (PLUGIN / name).read_text()
        guard = text.index("PcbRuleSystem.RequireClassicAt(client, path, Action);")
        assert guard < text.index("ForegroundLease.Acquire();"), name
    design = (PLUGIN / "DesignPcbStateActions.cs").read_text()
    guard = design.index('PcbRuleSystem.RequireClassic(board, "design.pcb.apply", input.Path);')
    assert design.index("if (ruleResources.Length > 0)") < guard < design.index("ApplyRules(board, server, ruleResources")
    assert 'RefusalCode = "PCB_RULE_SYSTEM_CONSTRAINT_MANAGER"' in SOURCE


def test_inspect_actions_report_the_rule_system():
    assert "rule_system = PcbRuleSystem.Of(board)," in (PLUGIN / "BoardSetupActions.cs").read_text()
    pcb = (PLUGIN / "PcbActions.cs").read_text()
    snapshot = _between(pcb, "var canonical = JsonSerializer.Serialize(payload);", "private static BoardOutlineReadback")
    # Outside the native_state_hash: the canonical payload is hashed before rule_system is set.
    assert "rule_system = PcbRuleSystem.Of(board)" in snapshot
    assert "rule_system = PcbRuleSystem.ProjectRuleSystem(project)," in (PLUGIN / "ProjectScaffoldActions.cs").read_text()


def test_registered_in_catalogue_dispatch_worker_and_mcp():
    catalogue = (PLUGIN / "CapabilityCatalog.cs").read_text()
    assert 'new("pcb.constraints.inspect", "pcb", "available", false,' in catalogue
    assert 'new("project.constraint_manager.migrate", "project", "available", true,' in catalogue
    dispatch = (PLUGIN / "ManagedActions.cs").read_text()
    assert '"pcb.constraints.inspect" => PcbRuleSystem.Inspect(client, parameters),' in dispatch
    assert '"project.constraint_manager.migrate" => PcbRuleSystem.Migrate(client, parameters),' in dispatch
    assert "PcbRuleSystem.cs" in (ROOT / "src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert ACTIONS["pcb.constraints.inspect"]["effect"] == "read"
    migrate = ACTIONS["project.constraint_manager.migrate"]
    assert migrate["effect"] == "write-design"
    assert migrate["params"]["confirm_migration"] == "restricted-flag"
