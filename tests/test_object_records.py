"""Source assertions for the shared C6 object record (ObjectRecords.cs)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"


def test_record_and_locator_fields_are_the_documented_contract():
    source = (POC / "ObjectRecords.cs").read_text()
    assert 'Schema = "org.etch.object-record"' in source and 'Version = "1.3.0"' in source
    assert "record Locator(string document_path, string document_sha256, string identity, string? unique_id, string? guid, string? dimension_guid, string fingerprint_sha256)" in source
    assert ("record Record(string document, string kind, int object_id, string? unique_id, string? designator, string? physical_designator, Owner? owner, string? pad,\n"
            "        string? net, string? layer, double[]? bounds_mm, Locator locator, object? mapping, string[] unavailable_fields, string? name = null)") in source


def test_locator_identity_follows_the_s4_save_reopen_results():
    source = (POC / "ObjectRecords.cs").read_text()
    pcb = source[source.index("internal static Record Pcb("):source.index("private static object Geometry(")]
    # NETEDIT4 (live par2 1.8.6): free-primitive GUIDs regenerate per load of a file that stored none -> fingerprint
    assert 'dimensionChild ? dimensionGuid is null ? "fingerprint_only" : "fingerprint"' in pcb
    assert '(component is not null || pad is not null || room) && uniqueId is not null ? "unique_id"' in pcb
    assert 'guid is not null ? "fingerprint"' in pcb
    assert '? "guid"' not in pcb and '"dimension_parent"' not in pcb
    sch = source[source.index("internal static Record Sch("):]
    assert 'uniqueId is null ? "fingerprint_only" : "unique_id"' in sch


def test_records_use_native_units_and_null_not_zero_bounds():
    source = (POC / "ObjectRecords.cs").read_text()
    assert "bounds.Select(NativeUnits.CoordToMillimeters)" in source
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert "ObjectRecords.cs" in worker and "Altium.Sch.DataModel.dll" in worker
    poc = (POC / "Etch.Plugin.csproj").read_text()
    assert "Altium.Sch.DataModel.dll" in poc


def test_drc_violation_primitives_carry_bounds_and_show_helper_can_keep_tabs():
    pcb = (POC / "PcbActions.cs").read_text()
    identity = pcb[pcb.index("private static object PrimitiveIdentity("):]
    assert "bounds_mm = bounds," in identity and "if (rule is null)" in identity
    workspace = (POC / "WorkspaceActions.cs").read_text()
    assert "OpenShownDocument(IClient client, string kind, string path, bool hideOthers = true)" in workspace
    assert "if (hideOthers && currentOwner is not null && !currentOwner.GetModified() &&" in workspace
    assert "internal static void RequireCurrentView(IClient client, string path)" in workspace


def test_pcb_component_records_carry_the_physical_designator_outside_the_fingerprint():
    source = (POC / "ObjectRecords.cs").read_text()
    pcb = source[source.index("internal static Record Pcb("):source.index("private static object Geometry(")]
    assert "PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text()" in pcb
    fingerprint = pcb[pcb.index("var fingerprint = "):]
    assert "physicalDesignator" not in fingerprint[:fingerprint.index(";")]
    sch = source[source.index("internal static Record Sch("):]
    assert 'new Record("sch", kind, id, uniqueId, designator, null, owner,' in sch


def test_pcb_child_records_carry_the_owner_physical_designator():
    """A pad on a multi-channel board names its owner's annotated designator (R4_CHB), not only the source one (R4)."""
    source = (POC / "ObjectRecords.cs").read_text()
    assert "record Owner(string kind, string? designator, string? unique_id, string? physical_designator = null)" in source
    pcb = source[source.index("internal static Record Pcb("):source.index("private static object Geometry(")]
    assert "PCB.IPCB_ComponentHelper.GetState_Name(ownerComponent)?.GetState_Text()" in pcb
    fingerprint = pcb[pcb.index("var fingerprint = "):]
    assert "owner = owner?.designator," in fingerprint[:fingerprint.index(";")]


def test_pcb_records_carry_the_native_name_outside_the_fingerprint():
    """BATCH-FIX8 (B): polygons, regions and rooms carry Altium's own name (GetState_Name) as `name` (1.3.0); the name
    is not in the fingerprint, so 1.2.0 locators still resolve."""
    source = (POC / "ObjectRecords.cs").read_text()
    pcb = source[source.index("internal static Record Pcb("):source.index("private static object Geometry(")]
    for native in ("((PCB.IPCB_Polygon)primitive).GetState_Name()", "((PCB.IPCB_Region)primitive).GetState_Name()",
                   "((PCB.IPCB_ConfinementConstraint)primitive).GetState_Name()"):
        assert native in pcb, native
    fingerprint = pcb[pcb.index("var fingerprint = "):]
    assert "name" not in fingerprint[:fingerprint.index(";")].replace("kind", "")
    assert "Millimetres(bounds),\n" in pcb and "fingerprint), null, [.. unavailable], name);" in pcb
    doc = (ROOT / "docs/MANAGED-API.md").read_text()
    assert "`org.etch.object-record` 1.3.0" in doc and "`name` (1.3.0" in doc
