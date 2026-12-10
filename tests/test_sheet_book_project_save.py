"""Sheet book: project save, template refusals, rollback receipt path, hierarchy scope, allowed compile warnings."""
import re
from pathlib import Path

BOOK = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/SheetDrawingBookActions.cs").read_text()
APPLY = BOOK[BOOK.index("internal static object Apply("):]


def test_project_is_saved_by_altium_after_the_netlist_check_and_before_the_state_hash():
    save = APPLY.index("journal[\"project_save\"] = SaveProjectNatively(projectPath);")
    assert APPLY.index("Post-harness compiled pin-net graph differs") < save < APPLY.index("journal[\"phase\"] = \"state\";")
    helper = BOOK[BOOK.index("private static JsonObject SaveProjectNatively("):]
    helper = helper[:helper.index("\n    }\n")]
    assert "serverDocument.SetModified(true);" in helper and "DoSafeFileSave(\"\")" in helper
    assert "PROJECT_SAVE_REJECTED" in helper and "File.Write" not in helper


def test_template_grid_is_checked_in_the_plan_before_any_change():
    plan = BOOK[BOOK.index("internal static object Plan("):BOOK.index("internal static object Apply(")]
    assert "TemplateBlockers(templatePath)" in plan
    blocker = BOOK[BOOK.index("private static List<JsonObject> TemplateBlockers("):]
    assert "schematic.GetState_SnapGridSize()" in blocker and "TEMPLATE_GRID_INCOMPATIBLE" in blocker
    assert "IClientHelper.CloseDocument(client, open)" in blocker   # a template it opened is closed again
    assert "BookGridCoord % snapGridCoord == 0" in BOOK and "internal const long BookGridCoord = 1_000_000;" in BOOK


def _grid_ok(snap: int) -> bool:   # mirror of TemplateGridMessage: the snap grid must divide 100 mil
    return snap > 0 and 1_000_000 % snap == 0


def test_grid_rule_accepts_imperial_divisors_and_refuses_metric_grids():
    assert all(_grid_ok(s) for s in (1_000_000, 500_000, 100_000, 10_000))
    assert not any(_grid_ok(s) for s in (393_701, 984_252, 0))   # 1 mm, 2.5 mm, unset


def test_rolled_back_apply_never_writes_the_success_receipt_path():
    rollback = APPLY[APPLY.index("journal[\"phase\"] = \"rolled-back\";"):]
    rollback = rollback[:rollback.index("throw new ApiException(rollbackErrors.Count == 0 ? 422 : 500")]
    assert "RolledBackReceiptPath(receiptPath, DateTimeOffset.UtcNow)" in rollback
    assert "ProviderDocuments.Write(receiptPath, journal)" not in rollback
    helper = BOOK[BOOK.index("internal static string RolledBackReceiptPath("):]
    assert ".rolled-back-" in helper and "File.Exists(candidate)" in helper


def test_template_with_design_objects_is_refused_in_the_plan():
    blocker = BOOK[BOOK.index("private static List<JsonObject> TemplateBlockers("):]
    blocker = blocker[:blocker.index("\n    }\n")]
    assert "TEMPLATE_NOT_BLANK" in blocker and "SchIterator_Create(schematic)" in blocker
    kinds = BOOK[BOOK.index("TemplateDesignObjectKinds ="):BOOK.index("internal static string? TemplateDesignObjectMessage(")]
    for kind in ("eSchComponent", "eSheetSymbol", "ePort", "eWire", "eBus", "eNetLabel", "ePowerObject", "eSignalHarness"):
        assert f'"{kind}"' in kinds
    for graphic in ("eLine", "eRectangle", "eLabel", "eImage", "eParameter\""):
        assert graphic not in kinds   # title-block graphics and sheet parameters stay allowed


def test_entryless_hierarchy_gets_the_hierarchical_scope_and_existing_projects_are_checked():
    assert 'internal const string HierarchicalScope = "eFlatten_Hierarchical_GlobalPorts";' in BOOK
    plan = BOOK[BOOK.index("internal static object Plan("):BOOK.index("internal static object Apply(")]
    assert "BOOK_HIERARCHY_COMPILES_FLAT" in plan and "EntrylessHierarchy(desired)" in plan
    scaffold = APPLY[APPLY.index('journal["phase"] = "scaffold";'):APPLY.index('journal["phase"] = "add-child-sheets";')]
    assert 'journal["net_identifier_scope"] = SetHierarchicalScope(projectPath);' in scaffold
    reopen = APPLY[APPLY.index('journal["phase"] = "post-harness-cold-compile";'):]
    assert 'scope["after_reopen"] = ProjectHierarchyMode(projectPath);' in reopen   # the scope must survive the reopen
    options = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/ProjectOptionsActions.cs").read_text()
    setter = options[options.index("internal static bool SetHierarchicalScope("):]
    setter = setter[:setter.index("\n    }\n")]
    assert "wsm.BeginUpdate();" in setter and "wsm.Save();" in setter and "eFlatten_Hierarchical_GlobalPorts" in setter


def test_allowed_compile_warnings_never_cover_errors_and_are_recorded():
    split = BOOK[BOOK.index("internal static (JsonObject[] Allowed, JsonObject[] Blocking) SplitAllowedWarnings("):]
    split = split[:split.index("\n    }\n")]
    assert '(row["error_level"]?.GetValue<int>() ?? 2) < 2' in split   # level 2+ (errors) is never allowed
    assert APPLY.index('throw new ApiException(422, "PROJECT_ERC_ERRORS", "The saved candidate book') < APPLY.index("SplitAllowedWarnings(activeDiagnostics, allowedWarnings)")
    assert 'journal["allowed_compile_warnings"]' in APPLY and "blocking_kinds" in APPLY
    assert '"allowed_compile_warnings");' in BOOK   # an accepted apply parameter
    workspace = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/WorkspaceActions.cs").read_text()
    assert "error_kind_name = ProjectOptionsActions.ErrorKindName((int)violation.Internal_DM_ErrorKind())" in workspace


def _component(designator: str) -> str | None:   # mirror of SheetDrawingBookNetlistCore.ComponentDesignator
    end = len(designator)
    while end and designator[end - 1].isascii() and designator[end - 1].isalpha():
        end -= 1
    return designator[:end] if end < len(designator) and end and designator[end - 1].isdigit() else None


def test_component_designator_strips_only_a_part_suffix_after_a_number():
    assert [_component(d) for d in ("U1A", "U12BC", "U1", "LED", "J3a")] == ["U1", "U12", None, None, "J3"]
    core = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.ProviderData/SheetDrawingBookNetlistCore.cs").read_text()
    assert "char.IsAsciiLetter(designator[end - 1])" in core and "char.IsAsciiDigit(designator[end - 1])" in core


def test_apply_replans_without_the_apply_only_fields():
    # Apply re-runs Plan on its own params; Plan refuses apply-only fields (UNKNOWN_FIELD), so each must be removed
    # first. B7: `sheets apply --allow-warning` died at plan with UNKNOWN_FIELD allowed_compile_warnings.
    head = APPLY[:APPLY.index("var planned = JsonSerializer.SerializeToNode(Plan(")]
    only = BOOK[BOOK.index('JsonFields.Only(parameters, "schematic.sheet_book.apply params"'):]
    apply_fields = set(re.findall(r'"([a-z_]+)"', only[:only.index(");")]))
    plan = BOOK[BOOK.index('JsonFields.Only(parameters, "schematic.sheet_book.plan params"'):]
    plan_fields = set(re.findall(r'"([a-z_]+)"', plan[:plan.index(");")]))
    apply_only = apply_fields - plan_fields
    assert "allowed_compile_warnings" in apply_only
    for field in sorted(apply_only):
        assert f'planInput.Remove("{field}");' in head, field
