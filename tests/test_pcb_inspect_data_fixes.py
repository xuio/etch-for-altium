"""Source assertions for U3 PCB inspect data fixes (pcb.advanced.inspect, pcb.routing.inspect alias,
pcb.routing.topology.inspect, pcb.connectivity.inspect) and the shared field-error helper."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
ADVANCED = (POC / "PcbAdvancedActions.cs").read_text()
ROOM = (POC / "RoomActions.cs").read_text()
CONNECTIVITY = (POC / "ConnectivityActions.cs").read_text()
TOPOLOGY = (POC / "PcbTopologyActions.cs").read_text()
CATALOG = (POC / "CapabilityCatalog.cs").read_text()


def between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


INSPECT = between(ADVANCED, "internal static object Inspect(", "private static object[] XSignalClasses(")


def test_d1_via_layers_use_board_layer_names():
    assert "internal static string? ViaLayerName(PCB.IPCB_Board board, PCB.V7_LayerBase? layer) => layer is null ? null : board.LayerName(layer);" in ROOM
    assert "low_layer = RoomActions.ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_LowLayer(via))" in INSPECT
    assert "high_layer = RoomActions.ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_HighLayer(via))" in INSPECT
    assert "GetState_LowLayer(via)?.ToString()" not in ADVANCED and "GetState_HighLayer(via)?.ToString()" not in ADVANCED


def test_d2_unset_hole_tolerance_sentinel_maps_to_null_with_reason():
    assert "internal const int UnsetHoleTolerance = int.MaxValue;" in ADVANCED
    # sessionC3 fix 7: int.MaxValue seen live; int.MinValue / -int.MaxValue are the plausible negative-side sentinels.
    assert "value is UnsetHoleTolerance or int.MinValue or -int.MaxValue;" in ADVANCED
    assert "IsUnsetHoleTolerance(negative) ? null : NativeUnits.CoordToMillimeters(negative)" in ADVANCED
    assert "IsUnsetHoleTolerance(positive) ? null : NativeUnits.CoordToMillimeters(positive)" in ADVANCED
    assert 'IsUnsetHoleTolerance(negative) || IsUnsetHoleTolerance(positive) ? "unset" : null' in ADVANCED
    for owner in ("pad", "via"):
        assert f"hole_tolerance_mm = HoleTolerance({owner}.GetState_HoleNegativeTolerance(), {owner}.GetState_HolePositiveTolerance())" in INSPECT
        assert f"hole_tolerance_reason = HoleToleranceReason({owner}.GetState_HoleNegativeTolerance(), {owner}.GetState_HolePositiveTolerance())" in INSPECT
    assert "new[] { NativeUnits.CoordToMillimeters(pad.GetState_HoleNegativeTolerance())" not in ADVANCED


CONNECTIVITY_INSPECT = between(CONNECTIVITY, "internal static object InspectPcb(", "internal static object Plan(")


def test_d4_polygon_area_and_connectivity_lengths_in_millimetres():
    assert "area_mm2 = NativeUnits.CoordAreaToSquareMillimeters((long)Math.Round(polygon.GetState_AreaSize()))" in INSPECT
    assert "area = polygon.GetState_AreaSize()" not in INSPECT
    assert 'schema = "org.etch.pcb-native-advanced",\n            version = "2.0.0",' in INSPECT
    # recheck 2026-12-03 D4/N4: internal units only on request; a native 0 next to tracks is null + reason; track_length_mm beside it
    assert '"include_internal_units"' in CONNECTIVITY_INSPECT and "NetRow(net, copper, includeInternal)" in CONNECTIVITY_INSPECT
    assert 'if (includeInternal)\n            row["routed_length_internal"] = internalLength;' in CONNECTIVITY
    assert '["routed_length_reason"] = reason,' in CONNECTIVITY and '["track_length_mm"]' in CONNECTIVITY
    assert "ProviderData.RecheckMathCore.RoutedLength(nativeMm," in CONNECTIVITY   # values: test_recheck_math_core.py
    assert "!value.GetState_InPolygon()" in CONNECTIVITY
    assert 'schema = "org.etch.pcb-connectivity-inspect",' in CONNECTIVITY_INSPECT


TOPOLOGY_INSPECT = between(TOPOLOGY, "internal static object RoutingInspect(", "internal static object RoutingApply(")
LAYER_KIND = between(ROOM, "internal static string LayerKind(PCB.IPCB_Primitive primitive)", "internal static string? LayerName(")


def test_d6_routing_topology_layer_kind_and_copper_only():
    assert '"path", "managed_prefix", "copper_only", "artifact_path"' in TOPOLOGY_INSPECT
    assert 'JsonFields.Bool(parameters, "copper_only", false)' in TOPOLOGY_INSPECT
    assert '!copperOnly || value.Kind == "copper"' in TOPOLOGY_INSPECT
    assert "layer_kind_counts" in TOPOLOGY_INSPECT and 'schema = "org.etch.pcb-routing-topology"' in TOPOLOGY_INSPECT
    assert 'record["layer_kind"] = layerKind;' in TOPOLOGY
    # V7 predicates returned "other" for every primitive live (2026-12-03); classification uses the V6 layer id.
    assert "id = primitive.Internal_GetState_Layer();" in LAYER_KIND
    assert "IsSignalLayer" not in LAYER_KIND and "is not PCB.V7_Layer" not in LAYER_KIND
    for value in [
        '(id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"))',
        '(id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16"))',
        'id == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"))\n            return "copper";',
        '(id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical16")))\n            return "mechanical";',
        '"eV6_BottomOverlay"))\n            return "overlay";',
        '"eV6_BottomPaste"))\n            return "paste";',
        '"eV6_BottomSolder"))\n            return "solder";',
    ]:
        assert value in LAYER_KIND, value
    assert "copper_only (default false)" in CATALOG


def test_d9_board_origin_in_inspect_headers():
    assert "internal static long[] BoardOriginNm(PCB.IPCB_Board board) => [NativeUnits.CoordToNanometers(board.GetState_XOrigin()), NativeUnits.CoordToNanometers(board.GetState_YOrigin())];" in ROOM
    assert "board_origin_nm = RoomActions.BoardOriginNm(board)," in INSPECT
    assert "board_origin_nm = RoomActions.BoardOriginNm(context.Board)," in TOPOLOGY_INSPECT
    assert "board_origin_nm = RoomActions.BoardOriginNm(board)," in CONNECTIVITY_INSPECT
    for action in ["pcb.advanced.inspect", "pcb.connectivity.inspect", "pcb.routing.topology.inspect"]:
        line = next(line for line in CATALOG.splitlines() if f'new("{action}",' in line)
        assert "Coordinates are absolute; the header reports board_origin_nm." in line


def test_d5_routing_inspect_is_a_documented_alias():
    managed = (POC / "ManagedActions.cs").read_text()
    assert '"pcb.routing.inspect" => PcbAdvancedActions.Inspect(client, parameters),' in managed
    assert '"pcb.advanced.inspect" => PcbAdvancedActions.Inspect(client, parameters),' in managed
    line = next(line for line in CATALOG.splitlines() if 'new("pcb.routing.inspect",' in line)
    assert '"Alias of pcb.advanced.inspect (identical payload): ' in line


def test_d3_unique_id_reason_and_ownership_index():
    assert 'internal static string? UniqueIdReason(string? uniqueId) => string.IsNullOrEmpty(uniqueId) ? "altium-none" : null;' in ROOM
    assert INSPECT.count("unique_id_reason = RoomActions.UniqueIdReason(id),") == 7
    assert INSPECT.count("ownership_index = primitive.GetState_UnionIndex(),") == 7
    assert "unique_id_reason = RoomActions.UniqueIdReason(net.GetState_UniqueId())," in INSPECT
    assert 'record["unique_id_reason"] = reason;' in TOPOLOGY
    assert '["unique_id_reason"] = RoomActions.UniqueIdReason(net.GetState_UniqueId()),' in CONNECTIVITY
    # D3 (recheck 2026-12-03): a deterministic stable_id beside the honest unique_id
    assert INSPECT.count("stable_id = RoomActions.StableId(primitive),") == 2
    assert 'record["stable_id"] = RoomActions.StableId(value);' in TOPOLOGY
    assert "ProviderData.RecheckMathCore.StableId(parts)" in ROOM   # values: test_recheck_math_core.py
    stable = ROOM[ROOM.index("internal static string? StableId("):ROOM.index("internal static string StableIdOf(")]
    assert "GetState_Name" not in stable and "Internal_GetState_Net" not in stable   # net renames keep ids (review 7)
    assert "ePadObject" in stable and "GetMainContour" in stable and "GetState_Segments" in stable


def test_d8_connectivity_refresh_is_evidenced_non_mutating():
    refresh = between(CONNECTIVITY, "internal static object RefreshConnectivity(", "internal static object Plan(")
    assert "board.ConnectivelyValidateNets();" in refresh
    for field in ["invalid_before_refresh", "invalid_after_refresh", "modified_flag_before", "modified_flag_after_refresh", "on_disk_file_unchanged = hashBefore == hashAfter"]:
        assert field in refresh
    assert "file_unchanged = " not in refresh.replace("on_disk_file_unchanged = ", "")
    assert "var connectivityState = RefreshConnectivity(document, board, Nets(objects), path);" in CONNECTIVITY_INSPECT
    assert "connectivity_state = connectivityState," in CONNECTIVITY_INSPECT
    # the refresh never hides a flag flip: the shared guard fails the read instead of resetting the flag
    assert "ReadOnlyDocumentGuard.Begin(document, path," in CONNECTIVITY_INSPECT and "SetModified" not in CONNECTIVITY_INSPECT


JSON_FIELDS = (POC / "JsonFields.cs").read_text()


def test_f8_unknown_field_lists_valid_fields_and_required_reports_all():
    only = between(JSON_FIELDS, "internal static void Only(", "internal static int Int(")
    assert "throw UnknownFields(context, unknown, allowed);" in only
    assert '. Valid fields: {(valid.Length == 0 ? "(none)" : string.Join(", ", valid))}.' in only
    assert "unknown_fields = unknown," in only and "valid_fields = valid" in only
    assert 'new(400, "FIELD_REQUIRED", string.Join(", ", names), new { missing_fields = names })' in only
    assert "if (missing.Length > 0)\n            throw Missing(missing);" in only
    assert 'throw new ApiException(400, "FIELD_REQUIRED", name)' not in JSON_FIELDS
    assert JSON_FIELDS.count("return fallback ?? throw Missing(name);") == 2
    schema = (POC / "LibrarySchemaActions.cs").read_text()
    assert "throw JsonFields.UnknownFields(context, unknown, names);" in schema
    state = (POC / "DesignStateActions.cs").read_text()
    # SCHIR2: desired_state_path is optional when a change_set is given (change-set-only plan); checked in Plan.
    assert 'JsonFields.Require(parameters, "project_path", "expected_plan_hash");' in state
    assert 'JsonFields.Require(parameters, "before_path", "after_path");' in state
    assert "throw JsonFields.Missing(n);" in state
    assert 'JsonFields.Require(parameters, "path", "expected_sha256", "operation");' in ADVANCED
    assert ADVANCED.index('JsonFields.Require(parameters, "path", "expected_sha256", "operation");') < ADVANCED.index('var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));')


STATE = (POC / "DesignStateActions.cs").read_text()


def test_c3_fix1_connectivity_observation_fields_excluded_from_design_state_hash():
    observation = between(STATE, "internal static readonly string[] ObservationOnly = [", "];")
    for field in ["invalid_before_refresh", "modified_flag_before", "modified_flag_after_refresh", "on_disk_file_unchanged", "refresh_error"]:
        assert f'"{field}"' in observation and f"{field} = " in CONNECTIVITY
    semantic = between(STATE, "private static JsonElement SemanticValue(", "private static JsonElement Read(")
    assert '"unique_id", .. ObservationOnly], StringComparer.OrdinalIgnoreCase);' in semantic
    assert "!observedOnly.Contains(p.Name)" in semantic
    assert "var scopeValues = observed.ToDictionary(p => p.Key, p => SemanticValue(p.Value), StringComparer.Ordinal);" in STATE


def test_c3_fix2_design_state_version_bumped_and_mismatch_is_a_clear_error():
    assert 'internal const string StateVersion = "2.4.0";' in STATE
    assert "version = StateVersion," in STATE and 'version = "2.1.0",' not in STATE
    assert 'KnownStateVersions = ["2.0.0", "2.1.0", "2.2.0", "2.3.0", StateVersion];' in STATE
    assert '"DESIGN_STATE_VERSION_MISMATCH"' in STATE
    diff = between(STATE, "internal static object Diff(", "internal static object Plan(")
    assert 'RequireSameVersion(before.GetProperty("version").GetString(), after.GetProperty("version").GetString(), "before", "after");' in diff
    assert diff.index("RequireSameVersion(") < diff.index('Walk("", before.GetProperty("scope_values")')
    plan = between(STATE, "internal static object Plan(", "internal static object Apply(")
    assert 'RequireSameVersion(StateVersion, desired.GetProperty("version").GetString(), "current", "desired");' in plan
    assert plan.index("RequireSameVersion(") < plan.index("var current = ")
    assert "DESIGN_STATE_VERSION_MISMATCH" in CATALOG


def v7_kind(layer_id: int) -> str:
    """Python mirror of RoomActions.LayerKindFromV7Id (kept in sync by the source asserts below)."""
    family, index = (layer_id >> 16) & 0xFFFF, layer_id & 0xFFFF
    if family in (0x0100, 0x0101):
        return "copper"
    if family == 0x0102:
        return "mechanical"
    if family == 0x0103:
        return {6: "overlay", 7: "overlay", 8: "paste", 9: "paste", 10: "solder", 11: "solder", 15: "copper"}.get(index, "other")
    return "other"


def test_c3_fix3_extended_mechanical_layers_classify_via_v7_id():
    v7 = between(ROOM, "internal static string LayerKindFromV7Id(long id)", "internal static string? LayerName(")
    for snippet in ['0x0100 or 0x0101 => "copper"', '0x0102 => "mechanical"', '0x06 or 0x07 => "overlay"',
                    '0x08 or 0x09 => "paste"', '0x0A or 0x0B => "solder"', '0x0F => "copper"']:
        assert snippet in v7, snippet
    assert 'if (kind != "other")\n            return kind;' in LAYER_KIND
    assert "LayerKindFromV7Id(layer.GetID())" in LAYER_KIND
    # Real AD26 V7 ids from a 4-layer test board record (V9_CACHE_LAYERn_LAYERID): L1, L4, plane 1, Mech1, Mech17, Mech70,
    # Top Overlay, TopPaste, Top Solder, MultiLayer, KeepOutLayer, Dielectric 1.
    four_layer = {16777217: "copper", 16842751: "copper", 16842753: "copper", 16908289: "mechanical", 16908305: "mechanical",
            16908358: "mechanical", 16973830: "overlay", 16973832: "paste", 16973834: "solder", 16973839: "copper",
            16973837: "other", 17039361: "other"}
    for layer_id, kind in four_layer.items():
        assert v7_kind(layer_id) == kind, (hex(layer_id), kind)
    assert "Mechanical 1..n incl." in ROOM and "typed V7 layer predicates" not in ROOM


def test_c3_fix4_copper_only_excludes_keepouts():
    assert 'Kind: PcbKeepoutState.IsKeepout(value) ? "keepout" : RoomActions.LayerKind(value)' in TOPOLOGY_INSPECT
    assert "keepout|other" in CATALOG


def test_c3_fix5_refresh_failure_is_reported_and_reading_continues():
    refresh = between(CONNECTIVITY, "internal static object RefreshConnectivity(", "internal static object Plan(")
    assert "try { board.ConnectivelyValidateNets(); }" in refresh
    assert "refreshError = error.GetType().Name" in refresh and "refresh_error = refreshError," in refresh
    assert "on_disk_file_unchanged proves only that the saved" in CONNECTIVITY
