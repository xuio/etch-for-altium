"""Source and config assertions for pcb.query / sch.query (QueryActions.cs, C6 §3.1/§3.2/§6)."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "QueryActions.cs").read_text(encoding="utf-8")
DIALECT = json.loads((ROOT / "config/sch-query-dialect.json").read_text(encoding="utf-8"))

# Valid schematic predicates proven live or plainly schematic-only.
SCHEMATIC_IDENTIFIERS = {"IsSchComponent", "IsWire", "IsNetLabel", "IsPin", "IsPort", "IsPowerObject", "IsBus",
                         "IsJunction", "IsSheetSymbol", "IsSheetEntry", "IsParameter", "IsLine", "IsArc", "IsPolygon"}


def _section(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end)]


def _strip_quotes(expression: str) -> str:
    return re.sub(r"'(?:[^']|'')*'|\"(?:[^\"]|\"\")*\"", " ", expression)


def _denied(expression: str) -> list[str]:
    table = {entry["identifier"].lower() for entry in DIALECT["denied"]}
    return [name for name in re.findall(r"[A-Za-z_][A-Za-z0-9_]*", _strip_quotes(expression)) if name.lower() in table]


def test_dialect_table_is_well_formed_and_never_blocks_schematic_predicates():
    assert DIALECT["schema"] == "org.etch.sch-query-dialect" and DIALECT["version"] == "1.0.0"
    names = [entry["identifier"] for entry in DIALECT["denied"]]
    assert len({name.lower() for name in names}) == len(names)
    assert not {name.lower() for name in names} & {name.lower() for name in SCHEMATIC_IDENTIFIERS}
    by_name = {entry["identifier"]: entry for entry in DIALECT["denied"]}
    assert by_name["IsComponent"]["suggestion"] == "IsSchComponent"
    assert all(entry["suggestion"] is None or entry["suggestion"] in SCHEMATIC_IDENTIFIERS for entry in DIALECT["denied"])


def test_dialect_preflight_is_case_insensitive_and_ignores_quoted_text():
    # Mirrors QuotedText/Identifier in QueryActions.RequireSchematicDialect.
    assert _denied("IsComponent") == ["IsComponent"]
    assert _denied("iscomponent and InNet('GND')") == ["iscomponent"]
    assert _denied("IsSchComponent and (Designator = 'IsComponent')") == []
    assert _denied("IsWire or IsNetLabel") == []
    assert "@\"'(?:[^']|'')*'|\"\"(?:[^\"\"]|\"\"\"\")*\"\"\"" in SOURCE
    assert 'new(@"[A-Za-z_][A-Za-z0-9_]*"' in SOURCE
    assert "new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)" in SOURCE


def test_requests_bound_limit_and_document_kind():
    request = _section("private static (string Path, string Expression, int Limit) Request(", "private static JsonNode Match(")
    assert 'JsonFields.Only(parameters, action + " params", "path", "expression", "limit")' in request
    assert "DefaultLimit = 200" in SOURCE and "MaximumLimit = 5000" in SOURCE
    assert "limit is < 1 or > MaximumLimit" in request
    assert "RequireAllowedPath" in request and "QUERY_DOCUMENT_KIND_UNSUPPORTED" in request
    assert SOURCE.count("truncated = count > limit") == 1 and SOURCE.count("truncated = matches.Length > limit") == 1


def test_pcb_query_validates_non_modally_and_restores_selection_exactly():
    pcb = _section("internal static object Pcb(", "private static void RestoreSelection(")
    validate = pcb.index("IsExpressionValid(expression, raw, out var line, out var character, out var message)")
    assert pcb.index('"PCB_QUERY_INVALID"') > validate and "new { expression, line, @char = character, message }" in pcb
    assert validate < pcb.index("HighlightByExpression")
    assert 'AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Select")' in pcb and "eHighlight_Filter" not in SOURCE
    assert "var snapshot = objects.Select(value => value.GetState_Selected()).ToArray();" in pcb
    assert "finally { RestoreSelection(objects, snapshot); }" in pcb
    restore = _section("private static void RestoreSelection(", "private static Dictionary<string, double> PinPackageLengths(")
    assert "QUERY_SELECTION_RESTORE_FAILED" in restore and "pass < 2" in restore
    assert "ObjectRecords.PcbObjects(board)" in pcb and "ObjectRecords.Pcb(board, match, path, sha)" in pcb
    assert '"PCB_QUERY_EVALUATION_FAILED"' in pcb and '"PCB_EXPRESSION_MANAGER_UNAVAILABLE"' in pcb


def test_both_actions_are_read_only_with_hash_and_modified_guards():
    for start, end in (("internal static object Pcb(", "private static void RestoreSelection("),
                       ("internal static object Sch(", "private static void Evaluate(")):
        body = _section(start, end)
        # ReadOnlyDocumentGuard (RO-GUARD-2): bytes and flag verified by guard.Seal on the result; the flag is never reset.
        # review-P #3: one full-file hash per call, the guard's pre-read hash is the source hash
        assert "Sha256(path)" not in body
        assert body.index("ReadOnlyDocumentGuard.Begin(document, path, ") < body.index("var sha = guard.HashBefore;") < body.index("return guard.Seal(new")
        assert "SetModified" not in body and "finally\n        {\n            if (!modified)" not in body
        assert "AutomationModule.LeaseDocumentPaths([path]);" in body
    assert SOURCE.count('new ApiException(500, "QUERY_MUTATED_FILE", message, details)') == 2
    # sch.query reads the flag before show/focus: a flag set by showing the sheet also fails the call.
    assert "if (!modified && guard.InitiallyModified)" in SOURCE
    for forbidden in ("DoFileSave", "SaveDocument", "CloseDocument", "Refresh(true)", "iterations", "Stopwatch",
                      "GetMethod(", "GetProperty(name", "BindingFlags", "Invoke(value"):
        assert forbidden not in SOURCE, forbidden


def test_sch_query_uses_typed_filter_scope_one_and_shared_records():
    sch = _section("internal static object Sch(", "private static void Evaluate(")
    assert sch.index("RequireSchematicDialect(expression);") < sch.index("AutomationModule.LeaseDocumentPaths")
    assert 'WorkspaceActions.OpenShownDocument(client, "SCH", path, hideOthers: false)' in sch
    assert sch.index("var modified = IClientHelper.GetDocumentByPath(client, path)?.GetModified() ?? false;") < sch.index("OpenShownDocument")
    assert "WorkspaceActions.RequireCurrentView(client, path);" in sch
    assert "using var results = new SchFilterResultSet(1);" in sch
    assert re.findall(r"new SchFilterResultSet\((\w*)\)", SOURCE) == ["1"]  # scope 1 only, never caller-selected
    assert "results.Refresh(false);" in SOURCE
    assert "ObjectRecords.SchObjects(sheet, owners)" in sch and "ObjectRecords.Sch((SCH.ISch_GraphicalObject)legacy" in sch
    for reason in ("unique_id_missing", "not_found", "ambiguous", "object_id_mismatch", "not_graphical"):
        assert f'"{reason}"' in sch
    assert "Enumerable.Range(1, value.GetState_VerticesCount())" in SOURCE  # 1-based vertices


def test_parser_prompt_route_is_cancel_only_and_fails_the_action():
    evaluate = _section("private static void Evaluate(", "private static string? ParserMessage(")
    assert 'ActionDialogPolicy.Start("sch.query",' in evaluate
    allows = re.findall(r"new ActionDialogPolicy\.Allow\(([^)]*)\)", SOURCE)
    assert allows == ['ParserPromptAlias, "#32770", "X2", "Button", "Cancel"']
    for control in ('"OK"', '"Continue"', '"Yes"'):
        assert control not in SOURCE
    assert 'ParserPromptAlias = "sha256:ab8f16759af342d8ff87f27b245ab9cd503d90f738db583b3f17f70548f37be9"' in SOURCE
    assert evaluate.index("policy.Complete(") < evaluate.index('"SCH_QUERY_INVALID"') < evaluate.index('"SCH_QUERY_FAILED"') < evaluate.index('"SCH_QUERY_ABORTED"')
    assert 'value.Status == "handled" && value.DeclaredIdentityAlias == ParserPromptAlias' in evaluate
    # The fail-safe reasoning for the generic X2 profile is documented at the declaration.
    assert "Cancel only" in SOURCE and "matches any such" in SOURCE


def test_records_stay_unchanged_and_query_values_live_under_extra():
    match = _section("private static JsonNode Match(", "private static ObjectRecords.Record NullEmptyBounds(")
    assert 'node["extra"] = JsonSerializer.SerializeToNode(extra, JsonOptions.Default);' in match
    assert "record with { bounds_mm = null }" in SOURCE
    assert "net_length = netLength" in SOURCE and "line_width_enum = lineWidth" in SOURCE
    assert "total_length_mm = routed + (package ?? 0)" in SOURCE
    assert "new ObjectRecords.Record(" not in SOURCE
    assert "[OptionalRe(" not in SOURCE  # typed SchFilterResultSet; no reverse-engineered access


def test_schematic_expression_is_assigned_only_inside_the_dialog_policy():
    """Live 2026-10-04: assigning SchFilterResultSet.Expression already parses it and can raise the
    X2 parser prompt; it must happen inside Evaluate's ActionDialogPolicy scope."""
    source = (POC / "QueryActions.cs").read_text()
    evaluate = source[source.index("private static void Evaluate(SchFilterResultSet results, string expression)"):]
    evaluate = evaluate[:evaluate.index("events = policy.Complete(")]
    assert evaluate.index("ActionDialogPolicy.Start(") < evaluate.index("results.Expression = expression;") < evaluate.index("results.Refresh(false);")
    assert "{ Expression = expression }" not in source


# R15-QUERY-GUARD1: AD26's validator accepts Pad_JumperID, then HighlightByExpression loops modal
# "Error" boxes (par3 job 8a8130fe). pcb.query and the PCB render highlight refuse such fields before
# any Altium call, from config/pcb-query-dialect.json, with close known names as the hint.
PCB_TABLE_PATH = ROOT / "config/pcb-query-dialect.json"


def _pcb_refused(expression: str) -> list[str]:
    table = json.loads(PCB_TABLE_PATH.read_text(encoding="utf-8"))
    names = {entry["identifier"].lower() for entry in table["refused"]}
    return [name for name in re.findall(r"[A-Za-z_][A-Za-z0-9_]*", _strip_quotes(expression)) if name.lower() in names]


def test_pcb_field_table_refuses_pad_jumper_id_with_known_name_hint():
    table = json.loads(PCB_TABLE_PATH.read_text(encoding="utf-8"))
    assert table["schema"] == "org.etch.pcb-query-dialect" and table["version"] == "1.0.0"
    names = [entry["identifier"] for entry in table["refused"]]
    assert len({name.lower() for name in names}) == len(names)
    by_name = {entry["identifier"]: entry for entry in table["refused"]}
    assert "IsJumperComponent" in by_name["Pad_JumperID"]["suggestions"]
    assert all(entry["suggestions"] and entry["reason"] for entry in table["refused"])
    # Known names (live-valid on par3, qB/qC) still pass through to the native validator.
    assert _pcb_refused("Pad_JumperID <> 0") == ["Pad_JumperID"]
    assert _pcb_refused("pad_jumperid = 7 and IsPad") == ["pad_jumperid"]
    assert _pcb_refused("IsJumperComponent or IsSubnetJumper or InNet('Pad_JumperID')") == []


def test_pcb_query_checks_fields_before_any_altium_call():
    pcb = _section("internal static object Pcb(IClient client, JsonElement parameters)", "private static void RestoreSelection(")
    guard = pcb.index("RequirePcbQueryFields(expression);")
    assert guard < pcb.index("LeaseDocumentPaths") < pcb.index("IsExpressionValid")
    assert '"PCB_QUERY_FIELD_UNKNOWN"' in SOURCE and "new ApiException(400, \"PCB_QUERY_FIELD_UNKNOWN\"" in SOURCE
    assert '"Etch.PcbQueryDialect.json"' in SOURCE
    render = (POC / "RenderHighlight.cs").read_text(encoding="utf-8")
    assert "QueryActions.RequirePcbQueryFields(expression);" in render
    for project in ("Etch.Plugin/Etch.Plugin.csproj", "Etch.Worker/Etch.Worker.csproj"):
        text = (POC.parent / project).read_text(encoding="utf-8")
        assert 'config\\pcb-query-dialect.json" LogicalName="Etch.PcbQueryDialect.json"' in text
