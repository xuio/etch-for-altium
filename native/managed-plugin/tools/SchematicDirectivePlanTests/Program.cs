using System.Text.Json;
using Etch.Plugin;
using static Etch.Plugin.SchematicDirectivePlan;

var passed = new List<string>();
var failed = new List<string>();
void Case(string name, Func<bool> check)
{
    try { (check() ? passed : failed).Add(name); }
    catch (Exception error) { failed.Add(name + ": " + error.Message); }
}
string Code(Action action)
{
    try { action(); return "none"; }
    catch (ApiException error) { return error.Code; }
}

// Re-plan states: (action, exists, matches) -> state.
(string, bool, bool, string)[] states =
[
    ("create", false, false, "pending"), ("create", true, true, "noop"), ("create", true, false, "conflict"),
    ("update", false, false, "missing"), ("update", true, true, "noop"), ("update", true, false, "pending"),
    ("delete", true, false, "pending"), ("delete", false, false, "noop"),
];
Case("operation_state_table", () => states.All(row => OperationState(row.Item1, row.Item2, row.Item3) == row.Item4));
Case("unknown_action_refused", () => Code(() => OperationState("move", true, true)) == "INVALID_OPERATION");
Case("converged_only_when_all_noop", () => Converged(["noop", "noop"]) && !Converged(["noop", "pending"]) && Converged([]));

Case("alignment_round_trip", () => new[] { "left", "center", "right" }.All(name => AlignmentName(AlignmentEnumName(name)) == name));
Case("alignment_native_names", () => AlignmentEnumName("center") == "eHorizontalCentreAlign" && AlignmentEnumName("left") == "eLeftAlign" && AlignmentEnumName("right") == "eRightAlign");
Case("alignment_unknown_refused", () => Code(() => AlignmentEnumName("justify")) == "INVALID_TEXT_ALIGNMENT" && AlignmentName("eOther") == "unknown");

Case("diff_pair_adds_marker", () =>
{
    var result = DifferentialPairParameters(new Dictionary<string, string>());
    return result.Count == 1 && result["DifferentialPair"] == "True";
});
Case("diff_pair_keeps_rule_parameters", () =>
{
    var result = DifferentialPairParameters(new Dictionary<string, string> { ["ClassName"] = "USB", ["differentialpair"] = "true" });
    return result.Count == 2 && result["ClassName"] == "USB" && result["DifferentialPair"] == "True";
});
Case("diff_pair_false_refused", () => Code(() => DifferentialPairParameters(new Dictionary<string, string> { ["DifferentialPair"] = "False" })) == "DIFFERENTIAL_PAIR_PARAMETER_FIXED");

Case("no_erc_suppress_all", () => Code(() => ValidateNoErc(true, "", "")) == "none");
Case("no_erc_subset", () => Code(() => ValidateNoErc(false, "kinds", null)) == "none" && Code(() => ValidateNoErc(false, null, "pairs")) == "none");
Case("no_erc_all_with_subset_refused", () => Code(() => ValidateNoErc(true, "kinds", null)) == "NO_ERC_SUPPRESSION_CONFLICT");
Case("no_erc_empty_subset_refused", () => Code(() => ValidateNoErc(false, "", "")) == "NO_ERC_SUPPRESSION_REQUIRED");
Case("no_erc_symbol_round_trip", () => NoErcSymbols.All(name => NoErcSymbolName(NoErcSymbolEnumName(name)) == name) && NoErcSymbolName("eOther") == "unknown");
Case("no_erc_symbol_unknown_refused", () => Code(() => NoErcSymbolEnumName("star")) == "INVALID_NO_ERC_SYMBOL");
Case("rotation_quarter_turns", () => QuarterTurns(0) == 0 && QuarterTurns(270) == 3 && Code(() => QuarterTurns(45)) == "INVALID_ROTATION");

// Compare reads the open sheet: refuse unsaved edits and a file that moved away from the plan.
Case("compare_gate_clean", () => Code(() => CompareGate(false, "sha256:" + new string('A', 64), new string('a', 64))) == "none");
Case("compare_gate_unsaved_refused", () => Code(() => CompareGate(true, new string('a', 64), new string('a', 64))) == "UNSAVED_DOCUMENT_CHANGES");
Case("compare_gate_stale_refused", () => Code(() => CompareGate(false, new string('d', 64), new string('a', 64))) == "NATIVE_STATE_STALE");

// Omitted bool fields: apply writes the table default, compare expects that same default.
Case("omitted_field_non_default_is_pending", () =>
    !BoolFieldMatches("text", "clip_to_rect", null, true) && !BoolFieldMatches("rectangle", "solid", null, true)
    && !BoolFieldMatches("note", "collapsed", null, true) && !BoolFieldMatches("blanket", "collapsed", null, true)
    && !BoolFieldMatches("compile-mask", "collapsed", null, true) && !BoolFieldMatches("image", "keep_aspect", null, false));
Case("omitted_field_default_is_noop", () =>
    BoolFieldMatches("text", "clip_to_rect", null, false) && BoolFieldMatches("text", "word_wrap", null, true) && BoolFieldMatches("note", "collapsed", null, false));
Case("apply_writes_what_compare_expects", () =>
    new[] { ("rectangle", "solid"), ("text", "transparent"), ("text", "word_wrap"), ("text", "show_border"), ("text", "clip_to_rect"),
            ("note", "collapsed"), ("compile-mask", "collapsed"), ("blanket", "collapsed"), ("image", "keep_aspect"), ("image", "embedded") }
    .All(f => BoolFieldMatches(f.Item1, f.Item2, null, WrittenBool(f.Item1, f.Item2, null)) && !BoolFieldMatches(f.Item1, f.Item2, null, !WrittenBool(f.Item1, f.Item2, null))));
Case("requested_field_wins", () => BoolFieldMatches("text", "clip_to_rect", true, true) && !BoolFieldMatches("text", "clip_to_rect", true, false) && WrittenBool("note", "collapsed", true));
Case("note_fill_not_written", () => WrittenBoolDefault("note", "solid") is null && WrittenBoolDefault("note", "transparent") is null
    && Code(() => WrittenBool("note", "solid", null)) == "UNDECLARED_FIELD_DEFAULT");
Case("unwritten_field_not_compared", () => BoolFieldMatches("port", "auto_size", null, true) && BoolFieldMatches("port", "auto_size", null, false));

Case("no_erc_whitespace_subset_is_empty", () => Code(() => ValidateNoErc(false, "   ", " ")) == "NO_ERC_SUPPRESSION_REQUIRED" && Code(() => ValidateNoErc(true, "  ", null)) == "none");
Case("no_erc_kinds_without_suppress_all_conflict", () => Code(() => ValidateNoErc(true, "Floating net labels", null)) == "NO_ERC_SUPPRESSION_CONFLICT");

Case("port_cross_ref_repeat_add_after_reload_counts_every_port", () =>
    // session-only (live 26.12): a later job's before-read is empty, so a repeated add reports every referenced port
    ChangedPortCount([("s1", "CLK", ""), ("s2", "CLK", ""), ("s1", "LONE", "")], [("s1", "CLK", "T[3C]"), ("s2", "CLK", "T[3B]"), ("s1", "LONE", "")]) == 2
    && PortCrossRefScope == "session" && PortCrossRefSessionNote.Contains("session-only"));
Case("port_cross_ref_process_parameters", () => PortCrossRefProcessParameters("add") == "Action=AddToProject" && PortCrossRefProcessParameters("remove") == "Action=RemoveFromProject"
    && Code(() => PortCrossRefProcessParameters("toggle")) == "INVALID_PORT_CROSS_REF_MODE");
Case("port_cross_ref_persisted_table", () =>
    // persisted = native project save + readback after a project close/reopen: add needs the project flag and > 0 ports
    PortCrossRefPersisted("add", projectSaved: true, addedAfterReload: true, withCrossRefAfterReload: 81)
    && !PortCrossRefPersisted("add", projectSaved: false, addedAfterReload: true, withCrossRefAfterReload: 81)
    && !PortCrossRefPersisted("add", projectSaved: true, addedAfterReload: true, withCrossRefAfterReload: 0)
    && !PortCrossRefPersisted("add", projectSaved: true, addedAfterReload: false, withCrossRefAfterReload: 81)
    && !PortCrossRefPersisted("add", projectSaved: true, addedAfterReload: null, withCrossRefAfterReload: 81)
    && PortCrossRefPersisted("remove", projectSaved: true, addedAfterReload: false, withCrossRefAfterReload: 0)
    && !PortCrossRefPersisted("remove", projectSaved: true, addedAfterReload: true, withCrossRefAfterReload: 0)
    && !PortCrossRefPersisted("remove", projectSaved: true, addedAfterReload: false, withCrossRefAfterReload: 3)
    && !PortCrossRefPersisted("remove", projectSaved: false, addedAfterReload: false, withCrossRefAfterReload: 0)
    && PortCrossRefScopeFor(true) == "project" && PortCrossRefScopeFor(false) == "session"
    && Code(() => PortCrossRefPersisted("toggle", true, true, 1)) == "INVALID_PORT_CROSS_REF_MODE"
    // the note follows the proof: add and remove differ, not persisted = session note
    && PortCrossRefNoteFor("add", true) == PortCrossRefProjectNote && PortCrossRefNoteFor("remove", true) == PortCrossRefRemovedNote
    && PortCrossRefNoteFor("add", false) == PortCrossRefSessionNote && PortCrossRefNoteFor("remove", false) == PortCrossRefSessionNote);
Case("port_cross_ref_restore_project_table", () =>
    // a project save that carries no persisted change is undone: restore only when not persisted and the file changed
    PortCrossRefRestoreProject(persisted: false, projectHashBefore: "ab", projectHashAfter: "CD")
    && !PortCrossRefRestoreProject(persisted: false, projectHashBefore: "ab", projectHashAfter: "AB")
    && !PortCrossRefRestoreProject(persisted: true, projectHashBefore: "ab", projectHashAfter: "cd")
    && !PortCrossRefRestoreProject(persisted: true, projectHashBefore: "ab", projectHashAfter: "ab")
    // the project auto cross reference setting follows the mode (add = 1, remove = 0)
    && PortCrossRefAutoTarget("add") == 1 && PortCrossRefAutoTarget("remove") == 0
    && Code(() => PortCrossRefAutoTarget("toggle")) == "INVALID_PORT_CROSS_REF_MODE");
Case("sheet_set_digest_order_and_case_free", () => SheetSetDigest([("C:\\a.SchDoc", "AB"), ("C:\\b.SchDoc", "cd")]) == SheetSetDigest([("c:\\B.schdoc", "CD"), ("c:\\A.schdoc", "ab")])
    && SheetSetDigest([("C:\\a.SchDoc", "ab")]) != SheetSetDigest([("C:\\a.SchDoc", "ac")]));
Case("port_cross_ref_readback_table", () =>
    PortCrossRefReadback("add", [("s1", "CLK", "[2A3]"), ("s2", "clk", "[1B2]"), ("s1", "LONE", "")]) == "ok"
    && PortCrossRefReadback("add", [("s1", "CLK", "[2A3]"), ("s2", "CLK", " ")]) == "PORT_CROSS_REF_MISSING"
    && PortCrossRefReadback("add", [("s1", "CLK", ""), ("s1", "CLK", "")]) == "ok"
    && PortCrossRefReadback("remove", [("s1", "CLK", ""), ("s2", "CLK", "")]) == "ok"
    && PortCrossRefReadback("remove", [("s1", "CLK", "[2A3]")]) == "PORT_CROSS_REF_NOT_REMOVED"
    && Code(() => PortCrossRefReadback("toggle", [])) == "INVALID_PORT_CROSS_REF_MODE");

Case("changed_port_count_table", () =>
    ChangedPortCount([("s1", "A", ""), ("s2", "B", "")], [("s2", "B", ""), ("s1", "A", "")]) == 0
    && ChangedPortCount([("s1", "A", ""), ("s2", "B", "")], [("s1", "A", "x[1A]"), ("s2", "B", "")]) == 1
    && ChangedPortCount([("s1", "A", "x[1A]")], [("s1", "A", " x[1A] ")]) == 0
    && ChangedPortCount([("s1", "A", ""), ("s1", "A", "")], [("s1", "A", "")]) == 1);
string[] sheetsInProject = [@"C:\w\Power.SchDoc", @"C:\w\b\adc.SchDoc", @"C:\w\Top.SchDoc"];
Case("sheet_order_project_keeps_project_order", () => OrderSheets("project", sheetsInProject, null).SequenceEqual(sheetsInProject));
Case("sheet_order_name_sorts_file_names_case_free", () => OrderSheets("name", sheetsInProject, []).SequenceEqual([sheetsInProject[1], sheetsInProject[0], sheetsInProject[2]]));
Case("sheet_order_explicit_table", () => OrderSheets("explicit", sheetsInProject, ["top.schdoc", "Power.SchDoc", " adc.SchDoc"]).SequenceEqual([sheetsInProject[2], sheetsInProject[0], sheetsInProject[1]]));
Case("sheet_order_explicit_mismatch_refused", () =>
    Code(() => OrderSheets("explicit", sheetsInProject, ["Top.SchDoc", "Power.SchDoc"])) == "SHEET_ORDER_MISMATCH"
    && Code(() => OrderSheets("explicit", sheetsInProject, ["Top.SchDoc", "Power.SchDoc", "adc.SchDoc", "x.SchDoc"])) == "SHEET_ORDER_MISMATCH"
    && Code(() => OrderSheets("explicit", sheetsInProject, ["Top.SchDoc", "Top.SchDoc", "Power.SchDoc", "adc.SchDoc"])) == "SHEET_ORDER_MISMATCH"
    && Code(() => OrderSheets("explicit", [@"C:\a\x.SchDoc", @"C:\b\x.SchDoc"], ["x.SchDoc", "x.SchDoc"])) == "SHEET_ORDER_MISMATCH");
Case("sheet_order_unknown_or_conflict_refused", () => Code(() => OrderSheets("hierarchy", sheetsInProject, null)) == "INVALID_SHEET_ORDER"
    && Code(() => OrderSheets("project", sheetsInProject, ["Top.SchDoc"])) == "SHEET_ORDER_CONFLICT");
Case("sheet_parameters_numbering", () =>
{
    var desired = DesiredSheetParameters(new Dictionary<string, string> { ["Title"] = "Level", [" Revision "] = "2" }, 2, 5, "SL-{n}");
    return desired["SheetNumber"] == "2" && desired["SheetTotal"] == "5" && desired["DocumentNumber"] == "SL-2" && desired["Title"] == "Level" && desired["revision"] == "2" && desired.Count == 5;
});
Case("sheet_parameters_without_numbering", () => DesiredSheetParameters(new Dictionary<string, string> { ["Title"] = "T" }, null, 0, null).Count == 1);
Case("sheet_parameters_conflicts_refused", () =>
    Code(() => DesiredSheetParameters(new Dictionary<string, string> { ["sheetnumber"] = "1" }, 1, 2, null)) == "NUMBERING_FIELD_CONFLICT"
    && Code(() => DesiredSheetParameters(new Dictionary<string, string> { ["DocumentNumber"] = "D" }, 1, 2, "X{n}")) == "NUMBERING_FIELD_CONFLICT"
    && Code(() => DesiredSheetParameters(new Dictionary<string, string>(), null, 0, "X{n}")) == "DOCUMENT_NUMBER_NEEDS_ORDER"
    && Code(() => DesiredSheetParameters(new Dictionary<string, string> { [" "] = "x" }, null, 0, null)) == "INVALID_PARAMETER_NAME");
Case("sheet_parameter_state_table", () =>
{
    var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["SheetNumber"] = "1", ["Title"] = "" };
    return SheetParameterState(actual, "sheetnumber", "1") == "noop" && SheetParameterState(actual, "SheetNumber", "2") == "update"
        && SheetParameterState(actual, "SheetTotal", "3") == "create" && SheetParameterState(actual, "Title", "") == "noop";
});
Case("template_state_table", () =>
    TemplateState(@"C:\w\ISO A3.SchDot", "c:/w/iso a3.schdot") == "noop" && TemplateState("", @"C:\w\A.SchDot") == "update"
    && TemplateState(@"C:\w\A.SchDot", "") == "remove" && TemplateState("", "") == "noop" && TemplateState(@"C:\w\A.SchDot", null) == "noop");
Case("sheet_template_redraw_needs_field_and_drawn_object", () =>
    TemplateRedrawState(@"C:\w\A.SchDot", [@"C:\w\A.SchDot"], "c:/w/a.schdot") == "noop"
    && TemplateRedrawState(@"C:\w\A.SchDot", [], @"C:\w\A.SchDot") == "update"
    && TemplateRedrawState(@"C:\w\A.SchDot", [@"C:\w\B.SchDot"], @"C:\w\A.SchDot") == "update"
    && TemplateRedrawState(@"C:\w\A.SchDot", [@"C:\w\A.SchDot", @"C:\w\A.SchDot"], @"C:\w\A.SchDot") == "update"
    && TemplateRedrawState(@"C:\w\A.SchDot", ["A.SchDot"], @"C:\w\A.SchDot") == "noop"
    && TemplateRedrawState("", [], @"C:\w\A.SchDot") == "update"
    && TemplateRedrawState("", [], "") == "noop" && TemplateRedrawState("", [@"C:\w\A.SchDot"], "") == "remove"
    && TemplateRedrawState(@"C:\w\A.SchDot", [], "") == "remove" && TemplateRedrawState(@"C:\w\A.SchDot", [], null) == "noop");
Case("sheet_template_mode_default_reference_and_refusal", () =>
    RequireTemplateMode(null) == "reference" && RequireTemplateMode("redraw") == "redraw"
    && ((Func<bool>)(() => { try { RequireTemplateMode("Redraw"); return false; } catch (ApiException e) { return e.Code == "INVALID_TEMPLATE_MODE"; } }))());
// Hierarchy blocks (SheetHierarchyPlan): plan states, symbol from ports, ports from entries.
const long M = SheetHierarchyPlan.Mil;
Case("block_instance_states", () => SheetHierarchyPlan.InstanceState(false, false, 0, false) == "create" && SheetHierarchyPlan.InstanceState(true, true, 0, false) == "unchanged"
    && SheetHierarchyPlan.InstanceState(true, true, 2, true) == "update" && SheetHierarchyPlan.InstanceState(true, true, 2, false) == "conflict" && SheetHierarchyPlan.InstanceState(true, false, 0, true) == "conflict");
Case("block_delete_states", () => SheetHierarchyPlan.DeleteState(false, false) == "unchanged" && SheetHierarchyPlan.DeleteState(true, true) == "delete" && SheetHierarchyPlan.DeleteState(true, false) == "conflict");
var derived = SheetHierarchyPlan.SymbolFromPorts("S1", "explicit-instance", "ADC", "ADC.SchDoc", [1000 * M, 5000 * M], [("SDA", 3), ("CLK", 2), ("DOUT", 1), ("CLK", 2)]);
Case("symbol_from_ports_sides_and_grid", () => derived.Entries.Length == 3 && derived.Entries.Single(e => e.Name == "DOUT").Side == "right" && derived.Entries.Single(e => e.Name == "DOUT").AtNm[0] == 1000 * M + derived.SizeNm[0]
    && derived.Entries.Where(e => e.Side == "left").Select(e => e.Name).SequenceEqual(["CLK", "SDA"]) && derived.Entries.All(e => e.AtNm[1] % (100 * M) == 0) && derived.SizeNm.All(v => v % (100 * M) == 0) && derived.SizeNm[1] == 500 * M);
SheetSymbolReadback Readback(InstanceSpec spec) => new(spec.StableId, "hierarchical-sheet", spec.Name, spec.FileName, spec.AtNm[0], spec.AtNm[1], spec.SizeNm[0], spec.SizeNm[1],
    [.. spec.Entries.Select(e => new EntryReadback(e.StableId, e.Name, e.Side == "right" ? 1 : 0, e.IoType, e.AtNm[0], e.AtNm[1], null))], new Dictionary<string, string>());
Case("derived_symbol_readback_is_unchanged", () => SheetHierarchyPlan.Differences(derived, Readback(derived)).Count == 0);
Case("moved_symbol_differs", () => SheetHierarchyPlan.Differences(derived with { AtNm = [1100 * M, 5000 * M] }, Readback(derived)).Count == 1);
Case("device_sheet_expected_mode", () => SheetHierarchyPlan.ExpectedMode("device-sheet") == "device-sheet" && SheetHierarchyPlan.ExpectedMode("explicit-instance") == "hierarchical-sheet"
    && SheetHierarchyPlan.ExpectedMode("reusable-sheet") == "reusable-sheet");
Case("device_sheet_read_as_hierarchical_differs", () => SheetHierarchyPlan.Differences(derived with { Mode = "device-sheet" }, Readback(derived)).Count == 1
    && SheetHierarchyPlan.Differences(derived with { Mode = "device-sheet" }, Readback(derived) with { mode = "device-sheet" }).Count == 0);
Case("readback_mode_from_symbol_type", () => SheetHierarchyPlan.ReadbackMode(false, 0, 1, 2) == "hierarchical-sheet" && SheetHierarchyPlan.ReadbackMode(false, 1, 1, 2) == "device-sheet"
    && SheetHierarchyPlan.ReadbackMode(false, 2, 1, 2) == "design-item" && SheetHierarchyPlan.ReadbackMode(true, -1, 1, 2) == "reusable-sheet");
var ports = SheetHierarchyPlan.PortsFromEntries(Readback(derived).entries);
Case("ports_from_entries_one_per_name", () => ports.Length == 3 && ports.Single(p => p.Name == "DOUT").AtNm[0] == 6000 * M && ports.Single(p => p.Name == "CLK").IoType == 2 && ports.All(p => p.AtNm[1] <= 7000 * M));
Case("port_diff_equal_missing_extra_io", () => SheetHierarchyPlan.PortDifferences(ports, [("CLK", 2), ("SDA", 3), ("DOUT", 1)]).Count == 0
    && SheetHierarchyPlan.PortDifferences(ports, [("CLK", 3), ("SDA", 3), ("X", 0)]).Count == 3);
// Entry/port sync (schematic.block.sync): derived = CLK(in, left), SDA(bidi, left), DOUT(out, right), 1000 x 500 mil at (1000, 5000).
var symbolRb = Readback(derived);
PortReadback P(string name, int io, long yMil) => new(name, io, 1000 * M, yMil * M);
PortReadback[] same = [P("CLK", 2, 7000), P("SDA", 3, 6800), P("DOUT", 1, 6600)];
SyncResult Sync(PortReadback[] p, string direction = "both", string? ioFrom = null, params SyncRename[] renames) => SheetHierarchyPlan.SyncPlan(symbolRb, p, direction, ioFrom, renames);
bool Ops(SyncResult r, params string[] ops) => r.operations.Select(o => o.op + ":" + o.name + (o.to is null ? "" : ">" + o.to)).SequenceEqual(ops);
Case("sync_equal_is_unchanged", () => Sync(same) is { state: "unchanged", operations.Length: 0, new_height_nm: null } && Sync(same, "to_sheet").state == "unchanged");
var both = Sync([P("CLK", 2, 7000), P("SDA", 3, 6800), P("IRQ", 1, 6600)]);
Case("sync_both_adds_port_and_entry", () => both.state == "sync" && Ops(both, "add_port:DOUT", "add_entry:IRQ")
    && both.operations[0].at_nm!.SequenceEqual([6000 * M, 6400 * M]) && both.operations[0].io_type == 1
    && both.operations[1].side == "right" && both.operations[1].at_nm!.SequenceEqual([2000 * M, 4800 * M]) && both.new_height_nm is null);
Case("sync_one_direction_lists_the_other", () => Sync([P("CLK", 2, 7000), P("SDA", 3, 6800), P("IRQ", 1, 6600)], "to_sheet") is var r && Ops(r, "add_port:DOUT") && r.unmatched_ports.SequenceEqual(["IRQ"])
    && Sync([P("CLK", 2, 7000), P("SDA", 3, 6800), P("IRQ", 1, 6600)], "to_symbol") is var s && Ops(s, "add_entry:IRQ") && s.unmatched_entries.SequenceEqual(["DOUT"]));
PortReadback[] io = [P("CLK", 3, 7000), P("SDA", 3, 6800), P("DOUT", 1, 6600)];
Case("sync_io_mismatch_needs_a_winner", () => Sync(io).state == "conflict" && Ops(Sync(io, "both", "entry"), "set_port_io:CLK") && Sync(io, "both", "entry").operations[0].io_type == 2
    && Sync(io, "to_symbol").operations.Single() is { op: "set_entry_io", io_type: 3 } && Sync(io, "to_sheet").operations.Single().op == "set_port_io");
PortReadback[] renamed = [P("CLK", 2, 7000), P("SDA", 3, 6800), P("DO", 1, 6600)];
Case("sync_rename_keep_entry_then_noop", () => Ops(Sync(renamed, "both", null, new SyncRename("DOUT", "DO", "entry")), "rename_port:DO>DOUT")
    && Sync(same, "both", null, new SyncRename("DOUT", "DO", "entry")).state == "unchanged");
Case("sync_rename_keep_port_then_noop", () => Ops(Sync(renamed, "both", null, new SyncRename("DOUT", "DO", "port")), "rename_entry:DOUT>DO")
    && SheetHierarchyPlan.SyncPlan(symbolRb with { entries = [.. symbolRb.entries.Select(e => e.name == "DOUT" ? e with { name = "DO" } : e)] }, renamed, "both", null, [new SyncRename("DOUT", "DO", "port")]).state == "unchanged");
Case("sync_rename_conflicts", () => Sync(same, "both", null, new SyncRename("NOPE", "DOUT", "entry")).conflicts.Length == 1
    && Sync([.. same, P("DO", 1, 6400)], "both", null, new SyncRename("DOUT", "DO", "entry")).state == "conflict");
var grow = Sync([.. same, P("A", 2, 6400), P("B", 2, 6200), P("C", 2, 6000), P("D", 2, 5800)]);
Case("sync_new_entries_grow_the_symbol", () => grow.operations.Length == 4 && grow.operations.Last().at_nm!.SequenceEqual([1000 * M, 4400 * M]) && grow.new_height_nm == 700 * M);
Case("sync_full_sheet_refused_per_port", () => Sync([P("CLK", 2, 7000), P("SDA", 3, 300)], "to_sheet").conflicts.Length == 1);
Case("sync_invalid_direction_and_io_from", () => Code(() => Sync(same, "sideways")) == "INVALID_SYNC_DIRECTION" && Code(() => Sync(same, "both", "wire")) == "INVALID_SYNC_IO_FROM"
    && Code(() => Sync(same, "both", null, new SyncRename("A", "B", "both"))) == "INVALID_SYNC_RENAME_KEEP");

// Ports (PORTFIX): a width without auto_size is a fixed width; fixed ports default to the native
// auto-size height (1,000,000), never 100; an auto-size seed above that floor is refused at plan time.
Case("port_width_without_auto_size_is_fixed", () => PortGeometry(null, 30_000_000, null) == (false, 30_000_000, 1_000_000));
Case("port_fixed_size_defaults_native_height", () => PortGeometry(false, 3_000_000, null) == (false, 3_000_000, 1_000_000)
    && PortGeometry(false, null, null) == (false, 1_000_000, 1_000_000) && PortGeometry(false, 3_000_000, 2_000_000).height == 2_000_000);
Case("port_auto_size_default_and_floor_seed", () => PortGeometry(null, null, null).autoSize && PortGeometry(true, 1_000_000, 1_000_000).autoSize);
Case("port_auto_size_wide_seed_refused", () => Code(() => PortGeometry(true, 30_000_000, null)) == "PORT_WIDTH_IGNORED_BY_AUTO_SIZE");
Case("port_dimension_positive", () => Code(() => PortGeometry(false, 0, null)) == "INVALID_PRIMITIVE_DIMENSION" && Code(() => PortGeometry(null, 5, -1)) == "INVALID_PRIMITIVE_DIMENSION");

// APPLY-KEEPLOC: component `update` keeps every field it does not name (SchematicComponentUpdate).
JsonElement Props(string json) => JsonDocument.Parse(json).RootElement.Clone();
var keepText = new SchematicComponentUpdate.Text(6300, 4200, 0, true, false);
var keepComment = new SchematicComponentUpdate.Text(6290, 4350, 0, false, true);
var placed = new SchematicComponentUpdate.Existing(6000, 4000, 90, true, "R9", "10k", 1, keepText, keepComment);
Case("keeploc_update_without_at_keeps_place", () =>
{
    var merged = SchematicComponentUpdate.Merge(Props("""{"comment":"22k"}"""), placed);
    return merged.GetProperty("at_internal")[0].GetInt32() == 6000 && merged.GetProperty("at_internal")[1].GetInt32() == 4000
        && merged.GetProperty("rotation").GetInt32() == 90 && merged.GetProperty("mirrored").GetBoolean()
        && merged.GetProperty("designator").GetString() == "R9" && merged.GetProperty("comment").GetString() == "22k" && merged.GetProperty("part_id").GetInt32() == 1;
});
Case("keeploc_named_fields_win", () =>
{
    var merged = SchematicComponentUpdate.Merge(Props("""{"at_internal":[100,200],"rotation":0,"mirrored":false,"designator":"R10"}"""), placed);
    return merged.GetProperty("at_internal")[0].GetInt32() == 100 && merged.GetProperty("rotation").GetInt32() == 0 && !merged.GetProperty("mirrored").GetBoolean() && merged.GetProperty("designator").GetString() == "R10";
});
Case("keeploc_text_offset_round_trips", () => new[] { 0, 90, 180, 270 }.All(rotation => new[] { false, true }.All(mirrored =>
{
    var offset = SchematicComponentUpdate.SymbolOffset(SchematicComponentUpdate.Placed(300, 200, rotation, mirrored), rotation, mirrored);
    return offset == (300, 200);
})));
Case("keeploc_placed_matches_schmirror_live", () => SchematicComponentUpdate.Placed(300, 200, 90, true) == (200, 300) && SchematicComponentUpdate.Placed(300, 200, 270, true) == (-200, -300));
Case("keeploc_text_offset_and_flags_kept", () =>
{
    var merged = SchematicComponentUpdate.Merge(Props("""{"comment":"22k"}"""), placed);
    var text = merged.GetProperty("designator_text");
    var offset = text.GetProperty("offset_internal");
    var expected = SchematicComponentUpdate.SymbolOffset((300, 200), 90, true);
    var comment = merged.GetProperty("comment_text");
    return offset[0].GetInt32() == expected.X && offset[1].GetInt32() == expected.Y && !text.GetProperty("autoposition").GetBoolean()
        && text.GetProperty("visible").GetBoolean() && text.GetProperty("rotation").GetInt32() == 0
        && !comment.GetProperty("visible").GetBoolean() && comment.GetProperty("autoposition").GetBoolean();
});
Case("keeploc_named_text_offset_wins", () =>
{
    var merged = SchematicComponentUpdate.Merge(Props("""{"designator_text":{"offset_internal":[10,20]}}"""), placed);
    var text = merged.GetProperty("designator_text");
    return text.GetProperty("offset_internal")[0].GetInt32() == 10 && text.GetProperty("offset_internal")[1].GetInt32() == 20 && !text.TryGetProperty("autoposition", out _) && text.GetProperty("visible").GetBoolean();
});
Case("keeploc_autoposition_text_follows_altium_on_new_transform", () =>
{
    var merged = SchematicComponentUpdate.Merge(Props("""{"rotation":180}"""), placed);
    var manual = merged.GetProperty("designator_text");
    var auto = merged.GetProperty("comment_text");
    return manual.TryGetProperty("offset_internal", out _) && !manual.TryGetProperty("rotation", out _)
        && !auto.TryGetProperty("offset_internal", out _) && !auto.TryGetProperty("rotation", out _) && !auto.GetProperty("visible").GetBoolean();
});
Case("keeploc_library_named_only_when_given", () => !SchematicComponentUpdate.FromLibrary(Props("""{"comment":"x"}""")) && SchematicComponentUpdate.FromLibrary(Props("""{"library_path":"C:\\a.SchLib","lib_reference":"R"}""")));
Case("keeploc_library_path_and_reference_together", () => Code(() => SchematicComponentUpdate.FromLibrary(Props("""{"library_path":"C:\\a.SchLib"}"""))) == "FIELD_REQUIRED" && Code(() => SchematicComponentUpdate.FromLibrary(Props("""{"lib_reference":"R"}"""))) == "FIELD_REQUIRED");
Case("keeploc_explicit_offset_turns_autoposition_off", () => !SchematicComponentUpdate.Autoposition(Props("""{"offset_internal":[1,2]}""")) && SchematicComponentUpdate.Autoposition(Props("""{"offset_internal":[1,2],"autoposition":true}""")));

// The transform plan run on a toggle Mirror reaches every wanted state from every placed state (incl. an already
// mirrored part), and a set-only Mirror (never un-mirrors) is caught by a step's MirroredAfter check.
static (int Rotation, bool Mirrored, bool Failed) RunPlan(int rotation, bool mirrored, IReadOnlyList<SchematicComponentUpdate.TransformStep> steps, bool toggle)
{
    foreach (var step in steps)
    {
        if (step.Kind == "orient") { rotation = step.Rotation; continue; }
        mirrored = toggle ? !mirrored : true;
        if (mirrored != step.MirroredAfter) return (rotation, mirrored, true);
    }
    return (rotation, mirrored, false);
}
Case("keeploc_transform_plan_reaches_every_state", () => new[] { 0, 90, 180, 270 }.All(pr => new[] { false, true }.All(pm =>
    new[] { 0, 90, 180, 270 }.All(wr => new[] { false, true }.All(wm =>
        RunPlan(pr, pm, SchematicComponentUpdate.TransformPlan(pr, pm, wr, wm), toggle: true) == (wr, wm, false))))));
Case("keeploc_transform_plan_unmirrors_a_mirrored_part_first", () =>
{
    var steps = SchematicComponentUpdate.TransformPlan(90, true, 270, true);
    return steps.Count == 4 && steps[0] == new SchematicComponentUpdate.TransformStep("orient", 0, true)
        && steps[1] == new SchematicComponentUpdate.TransformStep("mirror", 0, false)
        && steps[2] == new SchematicComponentUpdate.TransformStep("mirror", 0, true)
        && steps[3] == new SchematicComponentUpdate.TransformStep("orient", 270, true);
});
Case("keeploc_transform_plan_unchanged_is_empty", () => SchematicComponentUpdate.TransformPlan(180, true, 180, true).Count == 0);
Case("keeploc_transform_plan_set_only_mirror_fails_closed", () => RunPlan(90, true, SchematicComponentUpdate.TransformPlan(90, true, 0, false), toggle: false).Failed);

// KEEPLOC-JUST: an update keeps the text justification wherever it keeps the offset and the mirror stays (the
// reset un-mirror/re-mirror and the orient steps must not change it); an update that changes the mirror leaves
// it to Altium's one native Mirror (KEEPLOC-LIVE K3: BottomLeft 0 -> BottomRight 2, the text mirrors with its
// offset); a named justification always wins.
var justText = new SchematicComponentUpdate.Text(6300, 4200, 0, true, false, 2);
var justAuto = new SchematicComponentUpdate.Text(6290, 4350, 0, true, true, 6);
var justPlaced = new SchematicComponentUpdate.Existing(6000, 4000, 90, true, "R9", "10k", 1, justText, justAuto);
int? Just(JsonElement merged, string name) => merged.GetProperty(name).TryGetProperty("justification", out var value) ? value.GetInt32() : null;
Case("keepjust_comment_only_keeps_justification", () =>
{
    var merged = SchematicComponentUpdate.Merge(Props("""{"comment":"22k"}"""), justPlaced);
    return Just(merged, "designator_text") == 2 && Just(merged, "comment_text") == 6;
});
Case("keepjust_rotate_only_keeps_justification", () =>
{
    // Mirrored rot 90 -> mirrored rot 270: the plan un-mirrors and re-mirrors; the manual text keeps its value,
    // the auto-positioned one is placed by Altium (no offset, no justification).
    var merged = SchematicComponentUpdate.Merge(Props("""{"rotation":270}"""), justPlaced);
    return Just(merged, "designator_text") == 2 && Just(merged, "comment_text") is null;
});
Case("keepjust_unmirror_follows_native_mirror", () =>
{
    var merged = SchematicComponentUpdate.Merge(Props("""{"mirrored":false}"""), justPlaced);
    var text = merged.GetProperty("designator_text");
    return text.TryGetProperty("offset_internal", out _) && Just(merged, "designator_text") is null && Just(merged, "comment_text") is null;
});
Case("keepjust_mirror_on_follows_native_mirror", () =>
{
    var flat = justPlaced with { Mirrored = false, Rotation = 0 };
    return Just(SchematicComponentUpdate.Merge(Props("""{"mirrored":true}"""), flat), "designator_text") is null
        && Just(SchematicComponentUpdate.Merge(Props("""{"mirrored":false}"""), flat), "designator_text") == 2;
});
Case("keepjust_named_justification_wins_mirror_on_off", () =>
    Just(SchematicComponentUpdate.Merge(Props("""{"mirrored":false,"designator_text":{"justification":5}}"""), justPlaced), "designator_text") == 5
    && Just(SchematicComponentUpdate.Merge(Props("""{"mirrored":true,"designator_text":{"justification":0}}"""), justPlaced with { Mirrored = false }), "designator_text") == 0
    && Just(SchematicComponentUpdate.Merge(Props("""{"rotation":0,"comment_text":{"justification":8}}"""), justPlaced), "comment_text") == 8);
Case("keepjust_unknown_justification_kept_absent", () =>
    Just(SchematicComponentUpdate.Merge(Props("""{"comment":"x"}"""), justPlaced with { DesignatorText = justText with { Justification = null } }), "designator_text") is null);
Case("keepjust_justification_range", () => SchematicComponentUpdate.Justification(Props("""{"justification":8}"""), "designator_text") == 8
    && SchematicComponentUpdate.Justification(Props("""{"visible":true}"""), "designator_text") is null
    && Code(() => SchematicComponentUpdate.Justification(Props("""{"justification":9}"""), "designator_text")) == "INVALID_ATTACHED_TEXT_JUSTIFICATION"
    && Code(() => SchematicComponentUpdate.Justification(Props("""{"justification":-1}"""), "comment_text")) == "INVALID_ATTACHED_TEXT_JUSTIFICATION"
    && Code(() => SchematicComponentUpdate.Justification(Props("""{"justification":"left"}"""), "comment_text")) == "INVALID_ATTACHED_TEXT_JUSTIFICATION");
Case("keepjust_readback_checks_justification", () =>
{
    var spec = Props("""{"designator_text":{"justification":2},"comment_text":{"visible":false}}""");
    var good = Props("""{"designator_text":{"justification":2},"comment_text":{"justification":7}}""");
    var bad = Props("""{"designator_text":{"justification":0},"comment_text":{"justification":7}}""");
    return SchematicComponentUpdate.JustificationMatches(spec, good) && !SchematicComponentUpdate.JustificationMatches(spec, bad)
        && SchematicComponentUpdate.JustificationMatches(Props("""{}"""), bad);
});

Console.WriteLine(string.Join("\n", failed.Select(f => "FAILED " + f)));
Console.WriteLine(JsonSerializer.Serialize(new { passed, failed }));
return failed.Count == 0 ? 0 : 1;

namespace Etch.Plugin
{
    internal sealed class ApiException(int httpStatus, string code, string message, object? details = null) : Exception(message)
    {
        public int HttpStatus { get; } = httpStatus;
        public string Code { get; } = code;
        public object? Details { get; } = details;
    }
}
