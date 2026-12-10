"""Source assertions for altium.selection.get / altium.selection.validate (C6 §3.6)."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
ACTIONS = (POC / "SelectionActions.cs").read_text()
MAPPING = (POC / "SelectionMapping.cs").read_text()


def _code(source: str) -> str:
    """Source without comments, so assertions about calls ignore explanatory text."""
    source = re.sub(r"/\*.*?\*/", "", source, flags=re.S)
    return "\n".join(line.split("//", 1)[0] for line in source.splitlines())


def _between(source: str, start: str, end: str) -> str:
    return source[source.index(start):source.index(end, source.index(start))]


def test_parameters_paging_and_snapshot_store_follow_the_contract():
    assert 'JsonFields.Only(parameters, "altium.selection.get", "snapshot_id", "page", "page_size")' in ACTIONS
    assert 'JsonFields.Only(parameters, "altium.selection.validate", "snapshot_id", "objects")' in ACTIONS
    assert "MaxSnapshots = 16" in ACTIONS and "DefaultPageSize = 200" in ACTIONS and "MaxPageSize = 1000" in ACTIONS
    assert "pageSize is < 1 or > MaxPageSize || page < 0" in ACTIONS and '"PAGE_INVALID"' in ACTIONS
    # LRU: lookups touch the entry, eviction removes the least recently touched one.
    store = _between(ACTIONS, "private static void Store(", "private static Snapshot Find(")
    assert "while (Snapshots.Count >= MaxSnapshots)" in store and "MinBy(entry => entry.Value.Touched)" in store
    find = _between(ACTIONS, "private static Snapshot Find(", "// ---- locator")
    assert "entry.Touched = ++_clock" in find and '404, "SNAPSHOT_MISSING"' in find
    for field in ("snapshot_age_s", "next_page", "page_count", "instance = InstanceConfiguration.Id", "record_schema"):
        assert field in ACTIONS


def test_pcb_authority_is_the_native_selected_list_unfiltered():
    pcb = _between(ACTIONS, "private static (ObjectRecords.Record[] records, bool equal) ReadPcb(", "private static (ObjectRecords.Record[] records, bool equal) ReadSch(")
    assert "board.GetState_SelectecObjectCount()" in pcb and "PCB.IPCB_BoardHelper.GetState_SelectecObject(board, index)" in pcb
    assert "IsPcbSelectable" not in pcb and "PcbObjects" not in pcb
    assert "ObjectRecords.Pcb(board, primitive, path, sha)" in pcb
    assert "var first = Read();" in pcb and "var second = Read();" in pcb


def test_schematic_read_uses_selection_flags_and_maps_once_after_the_guard():
    sch = _between(ACTIONS, "private static (ObjectRecords.Record[] records, bool equal) ReadSch(", "private static object Context(")
    assert "ObjectRecords.SchObjects(sheet, owners).Where(ObjectRecords.IsSchSelectable)" in sch
    assert "value.GetState_Selection()" in sch
    assert sch.count("new SelectionMapping(path)") == 1
    assert sch.index("new SelectionMapping(path)") > sch.index("var second = Selected();")
    assert "SelectionMapping.SingleNet(result.logical.nets)" in sch


def test_read_only_guard_and_modified_flag_policy():
    take = _between(ACTIONS, "private static (Snapshot snapshot, object guard) Take(", "/// <summary>PCB authority")
    assert '500, "SELECTION_READ_MUTATED"' in take
    # ReadOnlyDocumentGuard (RO-GUARD-2): bytes/flag verified before the snapshot is stored; the flag is never reset.
    assert "SetModified" not in ACTIONS
    assert take.index('ReadOnlyDocumentGuard.Begin(owner, path, "altium.selection.get"') < take.index("guard.Verify()") < take.index("Store(snapshot)")
    assert "if (!equal)" in take
    resolve = _between(ACTIONS, "internal static Resolved[] Resolve(", "internal static Target[] ParseTargets(")
    assert resolve.index('ReadOnlyDocumentGuard.Begin(document, path, "altium.selection.validate"') < resolve.index("guard.Verify()") < resolve.index("return results;")
    for code in ("ACTIVE_VIEW_MISSING", "ACTIVE_DOCUMENT_MISSING", "SELECTION_DOCUMENT_UNSUPPORTED", "SELECTION_DOCUMENT_UNSAVED"):
        assert f'"{code}"' in take
    assert "RequireAllowedPath(path)" in take and "AutomationModule.LeaseDocumentPaths([path])" in take


def test_reader_is_passive():
    code = _code(ACTIONS) + _code(MAPPING)
    for forbidden in ("StartServer", "OpenDocument", "ShowDocument", "OpenShownDocument", "DM_Compile", "WorkspaceActions.Compile",
                      "ForegroundLease", "SetState_Selection", "ActionDialogPolicy", "research.", "GetID(", "DM_UniqueIdPath",
                      "Zoom", "DoFileSave", "DoSafeFileSave", "CloseDocument"):
        assert forbidden not in code, forbidden
    assert '503, "SCH_SERVER_UNAVAILABLE"' in ACTIONS


def test_mapping_statuses_are_closed_and_fail_closed():
    assert 'Statuses = ["mapped", "unmapped", "ambiguous", "no_pcb", "unannotated"]' in MAPPING
    statuses = set(re.findall(r'Verdict\("([a-z_]+)"', MAPPING))
    assert statuses <= {"mapped", "unmapped", "ambiguous", "no_pcb", "unannotated"}, statuses
    for reason in ("logical_only", "designator_unannotated", "multiple_pcb_unverified", "pcb_not_loaded", "compiled_source_part_missing",
                   "multiple_compiled_source_instances", "ambiguous_pcb_footprint", "pcb_footprint_missing"):
        assert f'"{reason}"' in MAPPING
    rule = _between(MAPPING, "internal Result For(", "private Physical Verdict(")
    # Owner decision 5: physical mapping only for single-PCB designs, decided before any footprint lookup.
    assert rule.index("boards.Length > 1") < rule.index("FootprintIndex()")
    assert "part.DM_UniqueId()" in rule and "Distinct(StringComparer.Ordinal)" in rule
    assert "Known S6 cause" in rule and '"U1"' in rule and '"U1A"' in rule


def test_mapping_indexes_are_built_once_per_snapshot():
    index = _between(MAPPING, "private Dictionary<string, List<Footprint>> FootprintIndex()", "/// <summary>Owning project")
    assert "if (_footprints is not null)" in index and "GetState_SourceUniqueId()" in index
    assert "eComponentObject" in index and "ObjectRecords.PcbObjects" not in index
    parts = _between(MAPPING, "private Dictionary<string, List<IPart>> PartIndex()", "/// <summary>PCB components")
    assert "if (_parts is not null)" in parts and "DM_UniqueId" not in _code(parts)


def test_validate_identity_branches():
    pcb = _between(ACTIONS, "private sealed class PcbResolver(", "private sealed class SchResolver(")
    assert 'locator.identity == "fingerprint_only"' in pcb and '"unverifiable"' in pcb
    assert 'locator.identity == "dimension_parent"' in pcb and "PCB.IPCB_PrimitiveHelper.GetState_Dimension(primitive)" in pcb
    assert '"ambiguous"' in pcb and '"missing"' in pcb
    sch = _between(ACTIONS, "private sealed class SchResolver(", "// ---- shared helpers")
    assert 'locator.identity != "unique_id"' in sch
    assert "SelectionMapping.SingleNet(_mapping.Nets(value))" in sch
    fresh = _between(ACTIONS, "internal static Verdict[] RequireFresh(", "/// <summary>Finds each target")
    assert '409, "SELECTION_STALE"' in fresh
    resolve = _between(ACTIONS, "internal static Resolved[] Resolve(", "internal static Target[] ParseTargets(")
    assert '409, "DOCUMENT_NOT_OPEN"' in resolve
    assert 'Identities = ["unique_id", "fingerprint", "guid", "dimension_parent", "fingerprint_only"]' in ACTIONS
    assert '"fingerprint" => ByFingerprint.GetValueOrDefault(locator.fingerprint_sha256)' in ACTIONS
