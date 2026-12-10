namespace Etch.ProviderData;

/// <summary>
/// Pure table of the OutJob output families etch creates through Altium's registered outputer factory (no Altium
/// types): netlists, reports, validation reports and prints. A family entry <c>{kind: family, type, settings}</c>
/// resolves to one member: the factory's registration category, generator and default output name (the values of
/// Altium's own .OUT registrations), the source it reads, the container it goes to, and the typed settings it takes.
/// Settings map onto fields of the outputer's configuration record; the plugin writes and reads them back, and
/// ProviderDataCli exposes the mapping to the tests.
/// </summary>
public static class OutputFamilyCore
{
    /// <summary>A typed setting: allowed values (lower case) and the record field each one writes.
    /// <paramref name="Multi"/> settings take a list and switch every listed field to True and the others to False.</summary>
    public sealed record Setting(string Name, bool Multi, IReadOnlyDictionary<string, (string Field, string Value)[]> Values);

    /// <summary>One family member. <paramref name="Source"/>: pcb, project, schematics or a document extension
    /// (".WirDoc", ".LdrDoc", ".BomDoc"). <paramref name="Aliases"/>: generator names Altium reports back for the
    /// created outputer when they differ from the factory name. <paramref name="Writes"/>: the extensions of the
    /// <c>&lt;project&gt;.&lt;ext&gt;</c> files the member writes into a folder container (two members that write the same
    /// extension in one container overwrite each other's file); null when the file name is the member's own.
    /// <paramref name="Untyped"/>: why the member takes no settings at all (any setting is refused with
    /// <c>OUTPUT_SETTINGS_NOT_TYPED</c> and this reason); null for members whose settings are named one by one.
    /// <paramref name="ReadbackParameters"/>: the apply readback lists the outputer's stored parameters
    /// (<see cref="StoredParameters"/>), to show how Altium stores a choice etch does not type.</summary>
    public sealed record Member(string Family, string Type, string Category, string Generator, string View, string Source,
        string MediumKind, string Medium, string? Record = null, string[]? Aliases = null, Setting[]? Settings = null, string[]? Writes = null,
        string? Untyped = null, bool ReadbackParameters = false);

    private const string Files = "Generate Files";
    private const string Folder = "Folder Structure";
    private const string Pdf = "PDF";

    // Altium's stock "Test Points For Assembly" record (CSV, imperial, both sides).
    public const string TestPointRecord = "AssyAdjacencyDistance=250000|AssyGenerateCSVFormat=True|AssyGenerateIPCFormat=False|AssyGenerateSpreadSheetFormat=False|AssyGenerateTextFormat=False|AssyOriginPosition=Relative|AssyOutlineLayer=56|AssyOutputAdjancencies=False|AssyOutputBoardOutline=False|AssyOutputTraces=False|AssyReportBottomLayerTestpoints=True|AssyReportTopLayerTestpoints=True|AssyUnits=Imperial|Record=TestPointView";

    private static readonly Setting[] TestPointSettings =
    [
        new("units", false, new Dictionary<string, (string, string)[]> { ["metric"] = [("AssyUnits", "Metric")], ["imperial"] = [("AssyUnits", "Imperial")] }),
        new("formats", true, new Dictionary<string, (string, string)[]>
        {
            ["csv"] = [("AssyGenerateCSVFormat", "True")], ["text"] = [("AssyGenerateTextFormat", "True")],
            ["ipc"] = [("AssyGenerateIPCFormat", "True")], ["spreadsheet"] = [("AssyGenerateSpreadSheetFormat", "True")],
        }),
        new("sides", true, new Dictionary<string, (string, string)[]>
        {
            ["top"] = [("AssyReportTopLayerTestpoints", "True")], ["bottom"] = [("AssyReportBottomLayerTestpoints", "True")],
        }),
    ];

    private static Member Net(string type, string generator, string view, params string[] writes) =>
        new("netlist", type, "Netlist", generator, view, "project", Files, Folder, Writes: writes);

    /// <summary>Every family member etch can create, in catalogue order.</summary>
    public static readonly Member[] Members =
    [
        Net("edif", "EDIF", "EDIF for PCB", "EDF"),
        Net("pads", "PADSNetlist", "PADS", "NET", "PRT"),
        Net("orcad-pcb2", "OrCadPCB2Netlist", "OrCad/PCB2", "NET"),
        Net("protel", "ProtelNetlist", "Protel", "NET"),
        Net("protel2", "Protel2Netlist", "Protel2", "NET"),
        Net("multiwire", "MultiWire", "MultiWire", "NET"),
        Net("wirelist", "WireListNetlist", "WireList", "NET"),
        Net("cadnetix", "CadnetixNetlist", "Cadnetix", "NET"),
        Net("calay", "CalayNetlist", "Calay", "NET", "PRT"),
        Net("eesof", "EESofNetlist", "EESof", "CKT"),
        Net("intergraph", "IntergraphNetlist", "Intergraph", "NET"),
        Net("mentor-boardstation", "MentorBoardStationNetlist", "Mentor BoardStation", "NET", "PRT"),
        Net("pcad", "PCADNetlist", "PCAD", "NET"),
        Net("pcadnlt", "PCADnltNetlist", "PCADnlt", "NET"),
        Net("pcad-pcb", "Pcad", "Pcad for PCB", "NET"),
        Net("rinf", "RINFNetlist", "RINF", "FRP"),
        Net("scicards", "SciCardsNetlist", "SciCards", "NET"),
        Net("tango", "TangoNetlist", "Tango", "NET"),
        Net("telesis", "TelesisNetlist", "Telesis", "NET"),

        new("report", "single-pin-nets", "Report", "SinglePinNetReporter", "Report Single Pin Nets", "project", Files, Folder, Writes: ["REP"]),
        new("report", "hierarchy", "Report", "ReportHierarchy", "Report Project Hierarchy", "project", Files, Folder, Writes: ["REP"]),
        // Not offered (live 26.12, 0 files): ComponentCrossReference (native error, generator unavailable on this install) and
        // BOM_ReportManufacturing (Files Generated 0 on PCB and harness projects). BOM_Violations is BOMViolations.OUT (DocumentKind BOM).
        // Altium 26.12's factory refuses the "Report Board Stack" registration under both of its names, so it is not offered.
        new("report", "test-points", "Assembly", "Test Points For Assembly", "Test Point Report", "pcb", Files, Folder, TestPointRecord, ["Test Points"], TestPointSettings),
        // GOST BOM (GOSTBOM.OUT, OUT_GOSTBOM) is not offered: run live its output batch failed with COMException
        // "Interface not supported" (see NotRunnable).

        new("validation", "drc", "Validation", "Design Rules Check", "Design Rules Check", "pcb", Files, Folder, Aliases: ["DRC"]),
        new("validation", "erc", "Validation", "Electrical Rules Check", "Electrical Rules Check", "project", Files, Folder, Aliases: ["ERC"]),
        new("validation", "differences", "Validation", "Differences Report", "Differences Report", "pcb", Files, Folder, Aliases: ["DiffReport"]),
        new("validation", "footprint-comparison", "Validation", "Footprint Comparison Report", "Footprint Comparison Report", "pcb", Files, Folder, Aliases: ["FootprintComparison"]),
        new("validation", "bom-checks", "Validation", "BOM_Violations", "BOM Checks", ".BomDoc", Files, Folder, Aliases: ["BOM", "BOM Checks"]),
        new("validation", "configuration-compliance", "Validation", "Configuration compliance", "Configuration compliance", "project", Files, Folder, Aliases: ["ECCC"]),
        new("validation", "component-states", "Validation", "Component states check", "Components states", "project", Files, Folder, Aliases: ["ComponentState"]),

        new("print", "assembly-drawings", "Assembly", "Assembly", "Assembly Drawings", "pcb", Pdf, Pdf, Aliases: ["PCB Print"]),
        new("print", "pcb-prints", "Documentation", "PCB Print", "PCB Prints", "pcb", Pdf, Pdf),
        new("print", "composite", "Documentation", "PCB Print", "Composite", "pcb", Pdf, Pdf, Aliases: ["Composite"]),
        new("print", "drill-drawings", "Fabrication", "Drill", "Drill Drawing/Guides", "pcb", Pdf, Pdf, Aliases: ["PCB Print"]),
        new("print", "composite-drill-guide", "Fabrication", "CompositeDrill", "Composite Drill Drawing", "pcb", Pdf, Pdf, Aliases: ["PCB Print"]),
        new("print", "final", "Fabrication", "Final", "Final Artwork Prints", "pcb", Pdf, Pdf, Aliases: ["PCB Print"]),
        new("print", "mask-set", "Fabrication", "Mask", "Solder/Paste Mask Prints", "pcb", Pdf, Pdf, Aliases: ["PCB Print"]),
        new("print", "pcb-3d-print", "Documentation", "PCB 3D Print", "PCB 3D Print", "pcb", Pdf, Pdf),
        new("print", "harness-wiring-diagram", "Documentation", "Harness Wiring Diagram Print", "Harness Wiring Diagram Prints", ".WirDoc", Pdf, Pdf),
        // PDF3D (EXPORT3D extension, OUT_Job3D) is not offered: run in a PDF container on 26.12 it raised a blocking
        // Altium "Error" box (see NotRunnable).
        // MCAD exchange outputers (ExportSTEP.OUT, ExportIDF.OUT and SaveDXF.out on 26.12). A new outputer runs with
        // Altium's own defaults. Altium reads Parasolid and VRML
        // back as their parent generator ExportSTEP and the DXF/DWG output as AutoCAD PCB (26.12 readback).
        new("mcad", "parasolid", "Export", "ExportPARASOLID", "Export PARASOLID", "pcb", Files, Folder, Aliases: ["ExportSTEP"]),
        new("mcad", "vrml", "Export", "ExportVRML", "Export VRML", "pcb", Files, Folder, Aliases: ["ExportSTEP"]),
        new("mcad", "idf", "Export", "ExportIDF", "Export IDF", "pcb", Files, Folder),
        new("mcad", "dxf", "Export", "AutoCAD dwg/dxf PCB", "AutoCAD dwg/dxf File PCB", "pcb", Files, Folder, Aliases: ["AutoCAD PCB"]),
        // Schematic DWG/DXF (SchDwgUtility.out, registered as "AutoCAD SCH"); every physical sheet. Not yet proven live.
        new("mcad", "schematic-dxf", "Export", "AutoCAD dwg/dxf Schematic", "AutoCAD dwg/dxf File Schematic", "schematics", Files, Folder, Aliases: ["AutoCAD SCH"]),

        // Save As/Export PCB / Schematic (Altium's Universal Exporter, UniExporterPCBSaveAS.OUT / UniExporterSCHSaveAs.OUT)
        // are not offered: a new one stores no export format (Altium's properties form chooses it), and run live it
        // generated no file and raised a native error (see NotRunnable).
        // Ansys EDB (OUT_AnsysEDB) is not offered: run live it opened a modal "Select Folder" window (see NotRunnable).
    ];

    public static readonly string[] Families = Members.Select(member => member.Family).Distinct().ToArray();

    /// <summary>The member of a family entry, or an error code with the supported types.</summary>
    public static (Member? Member, string? Error, string[] Supported) Resolve(string family, string? type)
    {
        if (NotRunnableMessage(family, type) is not null) return (null, "OUTJOB_OUTPUT_NOT_RUNNABLE", []);
        var members = Members.Where(member => member.Family == family).ToArray();
        if (members.Length == 0) return (null, "OUTPUT_KIND_UNSUPPORTED", Families);
        if (string.IsNullOrWhiteSpace(type)) return (null, "OUTPUT_TYPE_REQUIRED", members.Select(member => member.Type).ToArray());
        var hit = members.FirstOrDefault(member => member.Type.Equals(type, StringComparison.OrdinalIgnoreCase));
        return hit is null ? (null, "OUTPUT_TYPE_UNSUPPORTED", members.Select(member => member.Type).ToArray()) : (hit, null, []);
    }

    /// <summary>Validated settings as record field values (ordinal field order), or the first error (code, message).
    /// Settings are lower-case text (single) or a non-empty list of distinct lower-case texts (multi).</summary>
    public static (SortedDictionary<string, string> Fields, string? Error, string? Message) Fields(Member member, IReadOnlyDictionary<string, object> settings)
    {
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (member.Untyped is { } why && settings.Count > 0)
            return (fields, "OUTPUT_SETTINGS_NOT_TYPED", $"{member.Family}/{member.Type} takes no settings ({string.Join(", ", settings.Keys.OrderBy(key => key, StringComparer.Ordinal))} refused): {why}.");
        var specs = member.Settings ?? [];
        foreach (var (name, raw) in settings)
        {
            var spec = specs.FirstOrDefault(item => item.Name == name);
            if (spec is null) return (fields, "OUTPUT_SETTING_UNSUPPORTED", $"{member.Family}/{member.Type}: '{name}' is not a setting (settings: {string.Join(", ", specs.Select(item => item.Name))}).");
            var values = raw switch { string text => [text], IEnumerable<string> list => list.ToArray(), _ => null };
            if (values is null || values.Length == 0 || (!spec.Multi && values.Length != 1) || values.Distinct(StringComparer.Ordinal).Count() != values.Length)
                return (fields, "OUTPUT_SETTING_INVALID", $"{member.Family}/{member.Type}: '{name}' takes {(spec.Multi ? "a non-empty list of distinct values" : "one value")} of {string.Join(", ", spec.Values.Keys)}.");
            var unknown = values.FirstOrDefault(value => !spec.Values.ContainsKey(value));
            if (unknown is not null) return (fields, "OUTPUT_SETTING_INVALID", $"{member.Family}/{member.Type}: '{name}' value '{unknown}' is not one of {string.Join(", ", spec.Values.Keys)}.");
            if (spec.Multi)
                foreach (var pair in spec.Values)
                    foreach (var (field, _) in pair.Value) fields[field] = values.Contains(pair.Key) ? "True" : "False";
            else
                foreach (var (field, value) in spec.Values[values[0]]) fields[field] = value;
        }
        return (fields, null, null);
    }

    /// <summary>The record with the given fields set (fields missing from the record are appended before Record=).</summary>
    public static string Patch(string record, IReadOnlyDictionary<string, string> fields)
    {
        var parts = record.Split('|').ToList();
        foreach (var (field, value) in fields)
        {
            var index = parts.FindIndex(part => part.Split('=', 2)[0] == field);
            if (index >= 0) parts[index] = field + "=" + value;
            else
            {
                var at = parts.FindIndex(part => part.StartsWith("Record=", StringComparison.Ordinal));
                parts.Insert(at < 0 ? parts.Count : at, field + "=" + value);
            }
        }
        return string.Join("|", parts);
    }

    /// <summary>Fields of a record that differ from the wanted values: (field, expected, actual; "" when missing).</summary>
    public static (string Field, string Expected, string Actual)[] Drift(string? record, IReadOnlyDictionary<string, string> fields)
    {
        var current = (record ?? "").Split('|').Where(part => part.Contains('=')).GroupBy(part => part.Split('=', 2)[0], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Split('=', 2)[1], StringComparer.Ordinal);
        return fields.Where(pair => !string.Equals(current.GetValueOrDefault(pair.Key) ?? "", pair.Value, StringComparison.OrdinalIgnoreCase))
            .Select(pair => (pair.Key, pair.Value, current.GetValueOrDefault(pair.Key) ?? "")).ToArray();
    }

    /// <summary>True when a generator name read back from Altium is this member's (ignoring case and spaces).</summary>
    public static bool SameGenerator(Member member, string? native)
    {
        static string Key(string? value) => (value ?? "").Replace(" ", "");
        return new[] { member.Generator }.Concat(member.Aliases ?? []).Any(name => Key(name).Equals(Key(native), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>At most this many fields per stored parameter, each value cut to <see cref="StoredValueLength"/> characters.</summary>
    public const int StoredFieldLimit = 40;
    public const int StoredValueLength = 120;

    /// <summary>An outputer's stored parameters, bounded for a reply: name, full value length, the first
    /// <see cref="StoredFieldLimit"/> <c>key=value</c> fields of a record value (values cut to <see cref="StoredValueLength"/>),
    /// or the cut text of a value without fields; <c>Truncated</c> when anything was left out.</summary>
    public static StoredParameter[] StoredParameters(IEnumerable<(string Name, string Value)> parameters) =>
        parameters.Select(parameter =>
        {
            var value = parameter.Value ?? "";
            var pairs = value.Split('|').Where(item => item.Contains('=')).Select(item => item.Split('=', 2)).ToArray();
            if (pairs.Length == 0)
                return new StoredParameter(parameter.Name, value.Length, new SortedDictionary<string, string>(StringComparer.Ordinal),
                    value.Length > StoredValueLength ? value[..StoredValueLength] : value, value.Length > StoredValueLength);
            var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var truncated = false;
            foreach (var pair in pairs)
            {
                if (fields.ContainsKey(pair[0])) continue;
                if (fields.Count == StoredFieldLimit) { truncated = true; break; }
                truncated |= pair[1].Length > StoredValueLength;
                fields[pair[0]] = pair[1].Length > StoredValueLength ? pair[1][..StoredValueLength] : pair[1];
            }
            return new StoredParameter(parameter.Name, value.Length, fields, null, truncated);
        }).ToArray();

    /// <summary>One stored outputer parameter as <see cref="StoredParameters"/> returns it.</summary>
    public sealed record StoredParameter(string Name, int Length, SortedDictionary<string, string> Fields, string? Text, bool Truncated);

    private const string ErrorBox = "raised a blocking Altium Error message box live";
    private const string SaveAsExport = "stores no export format (Altium's properties form chooses it): run live it generated no file (Status Report \"Files Generated : 0\") and raised a native error";
    private const string GostBom = "failed live in Altium's output batch with COMException \"Interface not supported\"";

    /// <summary>An output <c>outjob.run</c> never runs: its etch type and why (what the output did when run live).</summary>
    public sealed record NotRunnableOutput(string Type, string Reason);

    /// <summary>Outputs <c>outjob.run</c> never runs (native OutputType -> etch type and reason): run live, each blocked
    /// Altium or failed the run. Not offered by plan/apply either.</summary>
    public static readonly IReadOnlyDictionary<string, NotRunnableOutput> NotRunnable = new Dictionary<string, NotRunnableOutput>(StringComparer.OrdinalIgnoreCase)
    {
        ["Plane"] = new("power-plane-set", ErrorBox),
        ["Harness Layout Drawing Print"] = new("harness-layout-drawing", ErrorBox),
        ["PDF3D"] = new("pdf3d", ErrorBox),
        ["GOSTBOM"] = new("gost-bom", GostBom),
        ["GOST BOM"] = new("gost-bom", GostBom),
        ["Save As/Export PCB"] = new("save-as-export-pcb", SaveAsExport),
        ["Save As/Export Schematic"] = new("save-as-export-schematic", SaveAsExport),
        ["AnsysEDB"] = new("ansys-edb", "opened Altium's modal \"Select Folder\" window live, which blocks an unattended run"),
    };

    /// <summary>Why plan/apply refuse <paramref name="family"/>/<paramref name="type"/> when the type is a
    /// <see cref="NotRunnable"/> output (any family), else null.</summary>
    public static string? NotRunnableMessage(string family, string? type) =>
        string.IsNullOrWhiteSpace(type) ? null
        : NotRunnable.Values.FirstOrDefault(item => item.Type.Equals(type.Trim(), StringComparison.OrdinalIgnoreCase)) is { } hit
            ? $"{family}/{hit.Type} is not offered because outjob.run never runs it: it {hit.Reason}."
            : null;

    /// <summary>One <see cref="NotRunnable"/> output found in a container: its OutJob index, name, native type, etch type and reason.</summary>
    public sealed record BlockedOutput(int Index, string Name, string NativeType, string Type, string Reason);

    /// <summary>The <see cref="NotRunnable"/> outputs of the saved OutJob text that the container <paramref name="medium"/>
    /// holds (<c>OutputEnabled{n}_OutputMedium{m}</c> not 0, whatever <c>OutputEnabled{n}</c> says), per
    /// <c>[OutputGroup]</c> section. Medium names compare ignoring case, as outjob.run resolves them.</summary>
    public static BlockedOutput[] BlockedInMedium(string outjobText, string medium)
    {
        var found = new List<BlockedOutput>();
        foreach (var section in System.Text.RegularExpressions.Regex.Split(outjobText, @"(?m)^\[[^\]\r\n]*\]\r?$"))
        {
            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in section.Split('\n'))
                if (line.TrimEnd('\r') is var text && text.IndexOf('=') is > 0 and var at)
                    keys.TryAdd(text[..at].Trim(), text[(at + 1)..].Trim());
            var mediumIndex = keys.Where(pair => System.Text.RegularExpressions.Regex.IsMatch(pair.Key, @"^OutputMedium\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    && pair.Value.Equals(medium.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key["OutputMedium".Length..]).FirstOrDefault();
            if (mediumIndex is null)
                continue;
            foreach (var (key, nativeType) in keys)
            {
                if (!key.StartsWith("OutputType", StringComparison.OrdinalIgnoreCase) || !int.TryParse(key["OutputType".Length..], out var index)
                    || !NotRunnable.TryGetValue(nativeType, out var blocked))
                    continue;
                if (keys.GetValueOrDefault($"OutputEnabled{index}_OutputMedium{mediumIndex}") is { Length: > 0 } order && order != "0")
                    found.Add(new BlockedOutput(index, keys.GetValueOrDefault($"OutputName{index}") ?? "", nativeType, blocked.Type, blocked.Reason));
            }
        }
        return found.OrderBy(item => item.Index).ToArray();
    }
}
