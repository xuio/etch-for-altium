"""design.annotation_swap routed_copper=unroute and sync_preflight scoping; schematic.pin_swap_groups guards.

Source-level contracts (the native paths need a live Altium instance)."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SWAP = (PLUGIN / "AnnotationSwapActions.cs").read_text()
ECO = (PLUGIN / "PcbEcoActions.cs").read_text()
GROUPS = (PLUGIN / "SchematicPinSwapGroupActions.cs").read_text()
LINKS = (PLUGIN / "SchematicComponentLinkActions.cs").read_text()


def _body(source, start, end):
    body = source[source.index(start):]
    return body[:body.index(end)]


def test_routed_copper_policy_blockers_are_named():
    assert 'Blocker("ROUTED_COPPER_POLICY_INVALID", routedCopper)' in SWAP
    assert re.search(r'routedCopper == "unroute" && .*!= "typed-pad-net"\)\s*\n\s*blockers\.Add\(Blocker\("ROUTED_COPPER_UNROUTE_ROUTE_UNSUPPORTED"', SWAP)


def test_plan_lists_unroute_copper_and_blocks_what_apply_would_refuse():
    plan = SWAP[SWAP.index("private static JsonObject BuildPlan("):]
    census = plan.index("NetCopperCensus(board, unrouteNets)")
    assert census < plan.index('plan["content_hash"] = ProviderDocuments.QualifiedHash(plan);')
    assert 'plan["unroute_copper"] = rows;' in plan
    # Same code as the apply-time refusal, so a 0-blocker plan does not fail at apply on poured nets.
    assert 'Blocker("TYPED_PAD_NET_CONNECTED_COPPER_UNSUPPORTED"' in plan
    assert 'Blocker("PCB_SWAP_UNROUTE_LOCKED_ROUTING"' in plan


def test_census_classifies_fixed_and_locked_copper():
    census = _body(SWAP, "private static Dictionary<string, NetCopper> NetCopperCensus(", "\n    }\n")
    for kind in ('"fill"', '"region"', '"polygon"'):
        assert kind in census
    assert "GetState_InPolygon() || primitive.GetState_InComponent()" in census
    assert "!primitive.GetState_Moveable()" in census
    assert "internal int Fixed => Fill + Region + Polygon + Owned;" in SWAP


def test_exec_validates_every_target_before_unrouting():
    body = _body(SWAP, "private static JsonObject ExecuteTypedPadNets(", "private static PinSwapCommandScope BeginPinSwapCommandScope(")
    unroute = body.index("UnrouteDeclaredNets(server, board, context, operations)")
    assert body.index("targets.Add(") < unroute < body.index("SetState_Net(")
    assert body.index('"PCB_SWAP_TARGET_LINK_INVALID"') < unroute
    assert body.index('"PCB_SWAP_PAD_NET_INVALID"') < unroute
    assert body.count("UnrouteDeclaredNets(") == 1


def test_unroute_removes_only_free_unlocked_routing_and_verifies():
    body = _body(SWAP, "private static JsonObject UnrouteDeclaredNets(", "private static Dictionary<string, int> DrcRuleProfile(")
    assert "Removable((PCB.IPCB_Primitive)value)" in body
    assert '"PCB_UNROUTE_INCOMPLETE"' in body
    assert "!value.GetState_InPolygon() && !value.GetState_InComponent() && value.GetState_Moveable()" in SWAP


def test_drc_gate_exempts_only_unrouted_rows_between_declared_pads():
    assert "VerifyDrcNonRegression(preflightDrc, drcJson, DeclaresUnroute(operations) ? UnrouteDrcExemption(saved, PlannedUnrouteNets(operations, saved)) : null)" in SWAP
    gate = _body(SWAP, "private static JsonObject VerifyDrcNonRegression(", "private static IEnumerable<JsonObject> Rows(")
    assert "unroutedIdentities" not in gate
    assert "DeclaredUnroutedRow(row, exemption.PadIds, exemption.Nets)" in gate
    row = _body(SWAP, "internal static bool DeclaredUnroutedRow(", "/// <summary>Board pads")
    # net first (never by pad set alone), then both primitives must be authorized pads (never by net alone)
    assert row.index("!nets.Contains(net)") < row.index("ids.Length == 2 && ids.All(")
    exemption = _body(SWAP, "private static UnrouteExemption UnrouteDrcExemption(", "internal static string SyncPreflightPolicy(")
    assert 'nets.Contains(value["net"]' in exemption and "unroute_copper" not in exemption


def test_unrouted_rule_kind_is_the_native_enum_name():
    # live AD26 readback (PINSWAP7): Un-Routed Net rows carry rule_kind eRule_BrokenNets
    assert 'rule_kind"]?.GetValue<string>() == "eRule_BrokenNets"' in SWAP
    assert '"eRule_UnRoutedNet"' not in SWAP
    parse = _body(SWAP, "internal static string? UnroutedRowNet(", "/// <summary>An un-routed-net row")
    assert '" Between "' in parse and '"Net "' in parse and 'LastIndexOf' in parse
    # the native Description may lack the report's "Un-Routed Net Constraint:" prefix; short_descriptor is the fallback
    assert '"short_descriptor"' in parse
    gate = _body(SWAP, "private static JsonObject VerifyDrcNonRegression(", "private static bool IsUnroutedRow(")
    assert 'result["unroute_exemption"]' in gate and '"exempted_rows"' in gate


def test_sync_preflight_policy_is_plan_bound_and_scoped():
    assert '"sync_preflight", "plan_path", "artifact_path");' in SWAP
    assert 'plan["sync_preflight"] = syncPreflight;' in SWAP
    assert 'SyncPreflightPolicy(saved["sync_preflight"]?.GetValue<string>())' in SWAP
    policy = _body(SWAP, "internal static string SyncPreflightPolicy(", "};")
    assert '"refuse"' in policy and '"keep-unrelated"' in policy and '"SYNC_PREFLIGHT_POLICY_INVALID"' in policy
    assert '"SYNC_PREFLIGHT_POLICY_ROUTE_UNSUPPORTED"' in SWAP
    # Missing impact data counts as connectivity (conservative): such a difference still refuses.
    assert ")?.Any(value => string.Equals(value?.GetValue<string>(), \"connectivity\", StringComparison.OrdinalIgnoreCase)) != false;" in SWAP
    assert "ApplyCompiledAllToSchematic(client, afterContext.Project, projectPath, pcbPath, keptDifferenceIds, preexistingTargetOnlyIds, normalizePinSwaps: true)" in SWAP
    # Board-only differences the preflight already held (no schematic action) do not refuse Update Schematics.
    assert 'syncPreflight == "keep-unrelated" ? PreexistingTargetOnlyIds(preflightArtifact)' in SWAP
    assert "UnrelatedSourceDifferenceIds(syncArtifact, keptDifferenceIds)" in SWAP


def test_update_schematics_skips_kept_differences():
    body = _body(ECO, "internal static NativeSyncApplyResult ApplyCompiledAllToSchematic(", "private static object SyncCheckCore(")
    assert "IReadOnlySet<string>? keptDifferenceIds = null" in body
    assert "foreach (var index in unsupported.Concat(kept))" in body
    assert "ReverseSyncKeepCore.Blocking(" in body and "preexistingTargetOnlyIds);" in body
    assert "var expectedActionCount = count - unsupported.Length - kept.Length;" in body


def test_pcb_uid_is_memoized_per_mirror():
    assert "PcbUidCache.GetOrCreateValue(mirror).GetOrAdd(uid" in SWAP


def test_pin_swap_group_keys_and_filters():
    assert "var key = (uid.ToUpperInvariant(), Required(pin, \"designator\"));" in GROUPS
    assert "component.GetState_UniqueId()!.ToUpperInvariant()" in GROUPS
    assert 'JsonFields.Strings(parameters, "stable_ids")' in GROUPS


def test_rollback_clears_modified_before_close():
    for source in (GROUPS, LINKS):
        catch = source[source.index("catch (Exception error)"):]
        assert catch.index("SetModified(false)") < catch.index("Close(client, path);")


def test_failed_run_after_compile_records_the_sheet_as_etchs_own():
    """A run that fails after etch's compile must not leave the compiled sheet looking like a user edit."""
    state = (PLUGIN / "AnnotationSwapSheetState.cs").read_text()
    start = SWAP.index("private static NativeContext Context(")
    context = SWAP[start:SWAP.index("\n    private static ", start)]
    # The effect is recorded right after the post-compile readback, before the compile-failure throw.
    compile_at = context.index("compileStarted = true;")
    assert compile_at < context.index("WorkspaceActions.Compile(client") < context.index("CompileEffect(modifiedBefore")
    # The guarded project.compile route (transient flag cleared only for volatile parameters), never a bare compile.
    assert "project.DM_Compile()" not in context
    assert 'load_mode = "loaded"' in context and '"candidate_compile_transient_cleanup"' in context
    assert context.index("CompileEffect(modifiedBefore") < context.index('"PROJECT_COMPILE_FAILED"')
    # Any other throw after the compile reaches the finally path, which registers the sheets.
    finally_block = context[context.index("finally", compile_at):]
    finally_block = finally_block[:finally_block.index("var flat =")]
    assert "if (compileStarted && compileEffect is null)" in finally_block
    assert "RecordInterruptedCompile(client, modifiedBefore, preSheets);" in finally_block
    record = state[state.index("private static void RecordInterruptedCompile("):]
    record = record[:record.index("private static void RequireUserClean(")]
    # Documents dirty before etch opened the project stay user work; only sheets this compile dirtied register.
    assert record.index("if (modifiedBefore.Contains(path))") < record.index("continue;") < record.index("EtchCompileDirty[path]")
    assert "if (!after.Modified)" in record
    # No synthetic change entry: the stored changes are only the object diff (a marker would fake a real change).
    assert "EtchCompileDirty[path] = (after.Hash, before.Loaded ? SheetDiff(before, after) : new JsonArray(new JsonObject" in record
    # The pre-compile readback never opens a sheet (an open marks it modified and the guarded compile refuses it).
    assert "ReadSheets(client, sheetPaths, true)" not in context and "preSheets = ReadSheets(client, sheetPaths, false);" in context
    assert "pair.Value.Loaded ? pair.Value : postSheets[pair.Key]" in context


def test_swap_metadata_skips_pads_without_a_schematic_pin():
    """Live 12-08 (wifi canary, U2 pad 62): a footprint pad with no schematic pin is not ambiguous."""
    body = SWAP[SWAP.index("private static JsonArray ConfigurePcbSwapMetadata("):]
    body = body[:body.index('"PCB_SWAP_PIN_PAD_MAP_AMBIGUOUS"')]
    assert body.rstrip().endswith("throw new ApiException(422,")
    assert "if (matches.Length == 0)\n                        continue;\n                    if (matches.Length != 1)" in body


def test_fixture_health_exempts_only_planned_unroute_copper():
    health = _body(SWAP, "private static JsonObject SwapFixtureHealth(", "private static JsonArray PcbDifferentialPairEvidence(")
    assert "DeclaresUnroute(operations) ||" not in health  # no blanket exemption
    assert "PlannedUnrouteNets(operations, plan)" in health
    assert 'plannedUnrouteNets.Contains(value["net"]' in health
    assert "planned_unroute_nets" in health
    planned = _body(SWAP, "internal static HashSet<string> PlannedUnrouteNets(", "private static bool DeclaresUnroute(")
    assert "if (!DeclaresUnroute(operations))" in planned
    assert 'plan["unroute_copper"]' in planned
    for key in ("locked_routing", "fill", "region", "polygon", "polygon_or_component_owned"):
        assert f'Count("{key}")' in planned


def test_cold_replan_closes_job_reopened_sheets_after_hash_check():
    cold = _body(SWAP, "private static JsonObject ColdReplan(", "private static string ProjectLogsPath(")
    assert cold.index("CloseRestoredSheets(client, restored)") < cold.index("DM_OpenProject")
    assert cold.index("DM_OpenProject") < cold.index("Context(client")
    assert '"closed_restored_sheets"' in cold
    close = _body(SWAP, "private static JsonArray CloseRestoredSheets(", "private static void Rollback(")
    assert close.index("Hash(entry.Path)") < close.index("SetModified(false)") < close.index("Close(client, entry.Path)")
    assert '"cold-replan-close"' in close and ".SchDoc" in close
    assert len(re.findall(r"ColdReplan\(client, backups, ", SWAP)) == 3


def test_rollback_failure_keeps_apply_code_and_details():
    assert 'failure = "rollback-exception", apply_code = (error as ApiException)?.Code, apply_details = (error as ApiException)?.Details' in SWAP


def test_fixture_health_maps_target_uids_to_pcb_like_the_plan():
    health = _body(SWAP, "private static JsonObject SwapFixtureHealth(", "private static JsonArray PcbDifferentialPairEvidence(")
    assert "var pcbUids = uids.Select(uid => PcbUid(context.Mirror, uid))" in health
    assert 'pcbUids.Contains(PcbKey(context.Mirror, value["owner_source_unique_id"]' in health
    assert 'uids.Contains(StableUid(value["owner_source_unique_id"]' not in health
    assert "target_pad_rows" in health and "pcb_target_uids" in health


def test_swap_metadata_keys_pins_by_schematic_uid():
    body = _body(SWAP, "private static JsonArray ConfigurePcbSwapMetadata(", "return changes;")
    assert 'schematicUidByPcb[PcbUid(context.Mirror, Required(operation, "source_unique_id"))]' in body
    assert "var uid = schematicUidByPcb[PcbKey(context.Mirror, component.GetState_SourceUniqueId())];" in body
    assert body.index("PCB_SWAP_TARGET_PINS_MISSING") < body.index("foreach (var pad in pads)")


def test_reopen_leaves_sheets_to_the_guarded_compile():
    body = _body(SWAP, "private static void Reopen(", "private static JsonArray CloseRestoredSheets(")
    assert 'OpenDocument(client, "PCB", path)' in body and '"SCH"' not in body
    assert body.index("GetModified() == true") < body.index("Close(client, path)")
    assert "UNSAVED_DOCUMENT_CHANGES" in body


def test_drc_regression_reports_row_identities():
    gate = _body(SWAP, "private static JsonObject VerifyDrcNonRegression(", "private static bool IsUnroutedRow(")
    assert gate.index('result["after_rows"]') < gate.index('"NATIVE_DRC_REGRESSION"')
    assert 'result["exempt_pad_ids"]' in gate


def test_sheet_readback_pairs_only_reidentified_templates():
    # live AD26 (PINSWAP8): the sheet template comes back under a new unique id with the same path after save/reopen
    sheet = (PLUGIN / "AnnotationSwapSheetState.cs").read_text()
    assert 'ReidentifiableSheetKinds = ["template"]' in sheet
    diff = _body(sheet, "private static JsonArray SheetDiff(", "/// <summary>Compile effect")
    # paired only on equal kind, fingerprint and text, each object at most once
    assert "pair.Value.Fingerprint == old.Fingerprint && pair.Value.Text == old.Text" in diff
    assert "!paired.Contains(pair.Key)" in diff and '"reidentified"' in diff
    readback = _body(sheet, "private static JsonObject SheetReadback(", "ANNOTATION_SWAP_UNINTENDED_SHEET_CHANGE")
    assert '!= "reidentified" && !allowed.Contains(' in readback


def test_pair_mode_runs_on_the_typed_writer_with_the_pair_contract():
    assert 'executionRoute == "typed-pad-net" && mode is not ("pin" or "pair")' in SWAP
    # the pair contract (two compiled pairs, one Pair Group, polarity kept) still gates the typed route
    assert 'if (mode == "pair")\n                    ValidateDifferentialPairSwap(' in SWAP
    # the typed executor exchanges every declared pad pair, independent of mode
    body = _body(SWAP, "private static JsonObject ExecuteTypedPadNets(", "private static PinSwapCommandScope BeginPinSwapCommandScope(")
    assert '"mode"' not in body


def test_receipt_carries_a_top_level_unroute_block():
    assert 'var unrouteSummary = UnrouteSummary(routeEvidence);' in SWAP
    assert 'receipt["unroute"] = unrouteSummary.DeepClone();' in SWAP
    assert "unroute = unrouteSummary," in SWAP
    body = _body(SWAP, "internal static JsonObject? UnrouteSummary(", "private static Dictionary<string, int> DrcRuleProfile(")
    assert 'routeEvidence["unrouted_copper"]' in body and "nets.Count == 0" in body
    assert '{ "removed_total", total }' in body
