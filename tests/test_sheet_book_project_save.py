"""Sheet book apply: native project save after the netlist check, template grid refusal, rollback receipt path."""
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
    assert "TemplateGridBlocker(templatePath)" in plan
    blocker = BOOK[BOOK.index("private static JsonObject? TemplateGridBlocker("):]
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
