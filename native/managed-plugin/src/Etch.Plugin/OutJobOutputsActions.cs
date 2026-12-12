using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// outjob.outputs.plan / outjob.outputs.apply: make an OutJob of a project carry a set of named outputs
/// (schematic PDF, board STEP, pick and place, Gerber, Gerber X2, NC drill, ODB++, IPC-2581, Simple BOM, assembly BOM report
/// in CSV or Excel). A missing OutJob is created by Altium itself
/// (IClient.OpenNewDocument + native save-as) and attached to the project; each missing output is created with the
/// registered outputer factory (IWSM_OutputJobDocument.CreateOutputer), bound to its source and enabled in its output
/// container; the output group is bound to the project. Native save, close, reopen, then every requested output is read
/// back by generator, name, source and container. The plan lists exactly the operations apply performs; a second apply
/// finds nothing to do and writes nothing. A new Gerber output plots the board's own copper layers. IPC-2581 is created
/// with a warning: outjob.run skips it while Altium's installed exporter cannot run.
/// </summary>
internal static class OutJobOutputsActions
{
    internal const string PlanAction = "outjob.outputs.plan";
    internal const string ApplyAction = "outjob.outputs.apply";

    internal sealed record Preset(string Kind, string Category, string Generator, string View, string Source, string MediumKind, string Medium, string? Configuration = null, BomReport? Report = null);

    /// <summary>The report settings of an assembly BOM (Altium's BOM_PartType report): one file format, grouped and
    /// shown with the columns of <see cref="Etch.ProviderData.BomReportCore.Columns"/>. Without these settings a new BOM_PartType outputer
    /// writes no file.</summary>
    internal sealed record BomReport(string Format, int BatchMode);

    /// <summary>Supported output kinds: registration category, native generator, default output name, source, container.</summary>
    internal static readonly Preset[] Presets =
    [
        new("schematic-pdf", "Documentation", "Schematic Print", "Schematic Prints", "schematics", "PDF", "PDF"),
        new("step", "Export", "ExportSTEP", "Export STEP", "pcb", "Generate Files", "Folder Structure", StepRecord),
        new("pick-place", "Assembly", "Pick Place", "Generates pick and place files", "pcb", "Generate Files", "Folder Structure", PickPlaceRecord),
        new("gerber", "Fabrication", "Gerber", "Gerber Files", "pcb", "Generate Files", "Folder Structure", GerberRecord),
        new("gerber-x2", "Fabrication", "Gerber X2", "Gerber X2 Files", "pcb", "Generate Files", "Folder Structure"),
        new("nc-drill", "Fabrication", "NC Drill", "NC Drill Files", "pcb", "Generate Files", "Folder Structure"),
        new("odb", "Fabrication", "ODB", "ODB++ Files", "pcb", "Generate Files", "Folder Structure"),
        new("ipc-2581", "Fabrication", "IPC2581", "IPC-2581 Files", "pcb", "Generate Files", "Folder Structure", Ipc2581Record),
        // Altium's Simple BOM generator (text and CSV). It stays the fallback of the assembly BOM below.
        new("bom", "Report", "SimpleBOM", "Simple BOM", "pcb", "Generate Files", "Folder Structure", "Record=SimpleBOMView|SimpleBOMMode=0"),
        // The assembly BOM (Altium's BOM_PartType report, ActiveBOM data when the project has a BomDoc): a new
        // BOM_PartType outputer has no report settings and writes nothing (26.12: "Files Generated: 0"), so etch
        // writes them (BomReportParameters): one line per value, footprint and part number.
        new("bom-report", "Report", "BOM_PartType", "Bill of Materials", "project", "Generate Files", "Folder Structure", null, new BomReport("csv", BomCsvBatchMode)),
        new("bom-report-xlsx", "Report", "BOM_PartType", "Bill of Materials (Excel)", "project", "Generate Files", "Folder Structure", null, new BomReport("xlsx", BomXlsxBatchMode)),
    ];

    // A new outputer has no configuration record, and Altium then generates nothing useful (Gerber: no layer plotted,
    // only an empty aperture file; STEP: pcb.mcad.export_step needs the record). These are Altium's own stock records
    // (a stock Assembly OutJob's ExportSTEP, a stock fabrication Gerber setup plotting copper, mask, paste, silk and
    // outline layers) and a pick and place setup writing CSV in mm.
    private const string StepRecord = "Record=ExportSTEPView|ExportComponentOptions=0|ExportModelsOption=2|ExportHolesOption=0|CanSelectPrimitives=False|IncludeMechanicalPadHoles=False|IncludeElectricalPadHoles=False|IncludeFreePadHoles=False|ExportFoldedBoard=True|ExportFoldedBoardRate=100|ComponentSuffixType=0|ComponentSuffix= |ExportCopperOption=0|ExportCopperLayer=1|ExportPadAndViaBarrelsOnly=False|IgnoreBoardCopperLayerColors=False|ExportAsSinglePart=False";
    private const string PickPlaceRecord = "Record=PickPlaceView|Units=Metric|GenerateCSVFormat=True|GenerateTextFormat=False";
    private const string GerberRecord = "AddToAllLayerClasses.Set= |AddToAllPlots.Set=SerializeLayerHash.Version~2,ClassName~TLayerToBoolean|CentrePlots=False|DrillDrawingSymbol=GraphicsSymbol|DrillDrawingSymbolSize=500000|EmbeddedApertures=True|FilmBorderSize=10000000|FilmXSize=200000000|FilmYSize=160000000|FlashAllFills=False|FlashPadShapes=True|G54OnApertureChange=False|GenerateDRCRulesFile=True|GenerateReliefShapes=True|GerberUnit=Imperial|IncludeUnconnectedMidLayerPads=False|LayerClassesMirror.Set= |LayerClassesPlot.Set= |LeadingAndTrailingZeroesMode=SuppressLeadingZeroes|MaxApertureSize=2500000|MinusApertureTolerance=50|Mirror.Set=SerializeLayerHash.Version~2,ClassName~TLayerToBoolean|MirrorDrillDrawingPlots=False|MirrorDrillGuidePlots=False|NumberOfDecimals=5|OptimizeChangeLocationCommands=True|OriginPosition=Absolute|Panelize=False|Plot.Set=SerializeLayerHash.Version~2,ClassName~TLayerToBoolean,16973830~1,16973832~1,16973834~1,16777217~1,16777218~1,16777219~1,16842751~1,16973835~1,16973833~1,16973831~1,16908289~1,16908295~1,16908301~1,16908303~1,16908304~1,16973837~1,16973848~1,16973849~1|PlotPositivePlaneLayers=False|PlotUsedDrillDrawingLayerPairs=False|PlotUsedDrillGuideLayerPairs=False|PlusApertureTolerance=50|Record=GerberView|SoftwareArcs=False|Sorted=False";
    // Altium's stock Fabrication OutJob IPC-2581 record (revision B, metric).
    private const string Ipc2581Record = "Record=IPC2581View|IPC2581Version=B|MeasurementSystem=Metric|FloatingPointPrecision=6|IsWiseSupport=False";
    private const string ConfigurationParameter = "OutputConfigurationParameter1";

    // BOM_PartType report settings (the named parameters of Altium's own BOM outputs: Filter, General, GroupOrder,
    // SortOrder, VisibleOrder; rules in Etch.ProviderData.BomReportCore). BatchMode selects the file format.
    internal const int BomCsvBatchMode = Etch.ProviderData.BomReportCore.CsvBatchMode;
    internal const int BomXlsxBatchMode = Etch.ProviderData.BomReportCore.XlsxBatchMode;

    /// <summary>The named parameters of a new BOM_PartType outputer for one file format (never opens the file, never asks).</summary>
    internal static (string Name, string Value)[] BomReportParameters(BomReport report) => Etch.ProviderData.BomReportCore.Parameters(report.BatchMode);

    /// <summary>The report's named parameters (first value per name).</summary>
    private static Dictionary<string, string> ReportValues(WS_Interfaces.IWSM_Outputer outputer) =>
        Enumerable.Range(0, outputer.DM_ParameterCount()).Select(index => outputer.DM_Parameters(index)).Where(value => value is not null)
            .GroupBy(value => value!.DM_Name() ?? "", StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First()!.DM_Value() ?? "", StringComparer.OrdinalIgnoreCase);

    /// <summary>Owned General fields of an existing BOM report that differ from the preset (format, open, ask).</summary>
    private static (string Field, string Expected, string Actual)[] ReportDrift(WS_Interfaces.IWSM_Outputer outputer, BomReport report) =>
        Etch.ProviderData.BomReportCore.GeneralDrift(ReportValues(outputer).GetValueOrDefault("General"), report.BatchMode);

    /// <summary>Sets the owned General fields of an existing BOM report; every other parameter and General field is
    /// written back unchanged, in order.</summary>
    private static void PatchReport(WS_Interfaces.IWSM_Outputer outputer, BomReport report)
    {
        var parameters = Enumerable.Range(0, outputer.DM_ParameterCount()).Select(index => outputer.DM_Parameters(index)).Where(value => value is not null)
            .Select(value => (Name: value!.DM_Name() ?? "", Value: value.DM_Value() ?? "")).ToList();
        var general = parameters.FindIndex(item => item.Name.Equals("General", StringComparison.OrdinalIgnoreCase));
        if (general >= 0) parameters[general] = ("General", Etch.ProviderData.BomReportCore.PatchGeneral(parameters[general].Value, report.BatchMode));
        else parameters.Add(("General", Etch.ProviderData.BomReportCore.PatchGeneral(null, report.BatchMode)));
        outputer.DM_ClearParameters();
        foreach (var (name, value) in parameters)
            outputer.DM_AddParameter(name, value);
    }

    private const string SchematicSource = "[Project Physical Documents]";
    private const string PcbSource = "[PCB Document]";
    private const string ProjectSource = "[Project]";

    internal sealed record Wanted(Preset Preset, string View, string Medium, string? Board = null, Etch.ProviderData.OutputFamilyCore.Member? Member = null, SortedDictionary<string, string>? Fields = null);

    /// <summary>The preset of a family member (netlist, report, validation, print): its factory identity, source and container.</summary>
    private static Preset FamilyPreset(Etch.ProviderData.OutputFamilyCore.Member member) =>
        new(member.Family, member.Category, member.Generator, member.View, member.Source, member.MediumKind, member.Medium, member.Record);

    /// <summary>Settings of a family output as record field values (empty without settings).</summary>
    private static SortedDictionary<string, string> FamilyFields(Etch.ProviderData.OutputFamilyCore.Member member, JsonElement item)
    {
        var settings = new Dictionary<string, object>(StringComparer.Ordinal);
        if (item.TryGetProperty("settings", out var raw) && raw.ValueKind != JsonValueKind.Null)
        {
            if (raw.ValueKind != JsonValueKind.Object) throw new ApiException(400, "OUTPUT_SETTING_INVALID", "outputs[].settings must be an object.");
            foreach (var property in raw.EnumerateObject())
                settings[property.Name] = property.Value.ValueKind switch
                {
                    // Untyped members refuse every setting by name (OUTPUT_SETTINGS_NOT_TYPED), whatever its value.
                    _ when member.Untyped is not null => property.Value.GetRawText(),
                    JsonValueKind.String => property.Value.GetString()!,
                    JsonValueKind.Array when property.Value.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String) => property.Value.EnumerateArray().Select(value => value.GetString()!).ToArray(),
                    _ => throw new ApiException(400, "OUTPUT_SETTING_INVALID", $"{member.Family}/{member.Type}: '{property.Name}' must be text or a list of texts."),
                };
        }
        var (fields, error, message) = Etch.ProviderData.OutputFamilyCore.Fields(member, settings);
        if (error is not null) throw new ApiException(400, error, message!, new { settings = (member.Settings ?? []).Select(spec => new { name = spec.Name, multi = spec.Multi, values = spec.Values.Keys.ToArray() }).ToArray() });
        if (fields.Count > 0 && member.Record is null) throw new ApiException(400, "OUTPUT_SETTING_UNSUPPORTED", $"{member.Family}/{member.Type} takes no settings.");
        return fields;
    }

    /// <summary>The outputer's configuration record (the first parameter value holding Record=).</summary>
    private static string? CurrentRecord(WS_Interfaces.IWSM_Outputer outputer) =>
        Enumerable.Range(0, outputer.DM_ParameterCount()).Select(index => outputer.DM_Parameters(index)?.DM_Value()).FirstOrDefault(value => value is not null && value.Contains("Record=", StringComparison.Ordinal));

    /// <summary>Writes the wanted setting fields into an existing outputer's record; other fields are kept.</summary>
    private static void PatchSettings(WS_Interfaces.IWSM_Outputer outputer, Wanted want)
    {
        var current = CurrentRecord(outputer) ?? want.Member!.Record ?? "";
        outputer.DM_ClearParameters();
        outputer.DM_AddParameter(ConfigurationParameter, Etch.ProviderData.OutputFamilyCore.Patch(current, want.Fields!));
    }

    private static object? SettingsView(Wanted want) => want.Fields is { Count: > 0 } fields ? fields : null;

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, PlanAction + " params", "project_path", "path", "outputs");
        var (project, path, wanted, warnings) = Inputs(parameters);
        var plan = BuildPlan(client, project, path, wanted, out _);
        return Result("planned", project, path, plan, warnings, null);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, ApplyAction + " params", "project_path", "path", "outputs", "expected_project_sha256", "expected_sha256", "expected_plan_sha256");
        var (project, path, wanted, warnings) = Inputs(parameters);
        var projectPath = project.DM_ProjectFullPath();
        var projectBefore = Sha256File(projectPath);
        if (JsonFields.String(parameters, "expected_project_sha256") is { Length: > 0 } expectedProject && !Etch.ProviderData.FileSha256.Matches(expectedProject, projectBefore))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project changed after inspection.", new { expected = expectedProject, actual = projectBefore });
        var exists = File.Exists(path);
        var outjobBefore = exists ? Sha256File(path) : null;
        var expectedOutJob = JsonFields.String(parameters, "expected_sha256");
        if (exists && string.IsNullOrEmpty(expectedOutJob)) throw new ApiException(400, "FIELD_REQUIRED", "expected_sha256 (the OutJob exists)");
        if (exists && !Etch.ProviderData.FileSha256.Matches(expectedOutJob, outjobBefore))
            throw new ApiException(409, "NATIVE_STATE_STALE", "OutJob changed after inspection.", new { expected = expectedOutJob, actual = outjobBefore });
        var plan = BuildPlan(client, project, path, wanted, out _);
        var planSha = PlanSha(plan);
        if (JsonFields.String(parameters, "expected_plan_sha256") is { Length: > 0 } expectedPlan && !Etch.ProviderData.FileSha256.Matches(expectedPlan, planSha))
            throw new ApiException(409, "OUTJOB_OUTPUTS_PLAN_STALE", "The plan differs from the planned one.", new { expected = expectedPlan, actual = planSha });
        if (plan.Count == 0)
        {
            var unchanged = Readback(client, project, path, wanted);
            return Result("unchanged", project, path, plan, warnings, new { outjob_sha256 = outjobBefore, project_sha256 = projectBefore, outputs = unchanged });
        }
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path, "OUTPUTJOB");   // CLOSEAUDIT3: a rollback reopens/re-shows an operator-open OutJob
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var projectBackup = projectPath + "." + stamp + ".bak";
        { File.Copy(projectPath, projectBackup, false); Etch.ProviderData.RestartRollbackCore.Track(projectPath, projectBackup); }
        var outjobBackup = exists ? path + "." + stamp + ".bak" : null;
        if (outjobBackup is not null) { File.Copy(path, outjobBackup, false); Etch.ProviderData.RestartRollbackCore.Track(path, outjobBackup); }
        AutomationModule.LeaseDocumentPaths([path]);
        // Altium's native project save (after attaching the OutJob) opens the project's .Annotation sidecar;
        // it is a job side effect, not an operator document, so the lifecycle may close it as job-owned.
        var annotationPath = Path.ChangeExtension(projectPath, ".Annotation");
        if (File.Exists(annotationPath)) AutomationModule.LeaseDocumentPaths([annotationPath]);
        try
        {
            object? created = null;
            if (!exists) created = NativeNewDocument.Create(client, path, null);
            if (project.DM_IndexOfSourceDocument(path) < 0)
            {
                project.DM_AddSourceDocument(path);
                var server = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
                server.SetModified(true);
                PcbPreSave.Clear(server);
                if (!Etch.ProviderData.RestartRollbackCore.Sealed(server.DoSafeFileSave(""))) throw new ApiException(422, "PROJECT_SAVE_REJECTED", projectPath);
                if (project.DM_IndexOfSourceDocument(path) < 0) throw new ApiException(422, "OUTJOB_PROJECT_ATTACH_READBACK_MISMATCH", path);
            }
            var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", path) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", path);
            if (document.GetModified()) throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
            var model = Model(path);
            var media = Media(model);
            var group = media.Values.FirstOrDefault()?.OutputGroup() ?? throw new ApiException(422, "OUTPUT_GROUP_MODEL_UNAVAILABLE", path);
            group.SetProject((WS_Interfaces.IWSM_Project)(object)project);
            var outputers = Outputers(model);
            foreach (var want in wanted)
            {
                if (!media.TryGetValue(want.Medium, out var medium))
                {
                    var seed = media.Values.FirstOrDefault(value => ((IOutputMedium)(object)value).GetState_TypeString() == want.Preset.MediumKind)
                        ?? throw new ApiException(409, "OUTJOB_MEDIUM_CREATE_SEED_MISSING", "Creating a container needs an existing native container of the same kind.", new { want.Medium, kind = want.Preset.MediumKind });
                    medium = seed.Clone();
                    medium.SetName(want.Medium);
                    group.AddOutputMedium(medium);
                    media[want.Medium] = medium;
                }
                var match = Match(outputers, want);
                if (match is null)
                {
                    var raw = IWSM_OutputJobDocumentHelper.CreateOutputer(model, want.Preset.Category, want.Preset.Generator, want.View)
                        ?? throw new ApiException(422, "OUTJOB_GENERATOR_CREATE_FAILED", want.View, new { want.Preset.Category, want.Preset.Generator });
                    match = (WS_Interfaces.IWSM_Outputer)(object)raw;
                    group.AddConfiguration(match);
                    outputers.Add(match);
                    match.SetDocumentPath(StoredSource(project, want));
                    if (want.Preset.Report is { } report)
                    {
                        match.DM_ClearParameters();
                        foreach (var (name, value) in BomReportParameters(report))
                            match.DM_AddParameter(name, value);
                    }
                    else if (ConfigurationRecord(client, project, want) is { } record)
                    {
                        match.DM_ClearParameters();
                        match.DM_AddParameter(ConfigurationParameter, record);
                    }
                }
                else if (StaleBoardSource(project, want, match) is not null)
                    match.SetDocumentPath(StoredSource(project, want));
                if (want.Fields is { Count: > 0 } wantedFields && Etch.ProviderData.OutputFamilyCore.Drift(CurrentRecord(match), wantedFields).Length > 0)
                    PatchSettings(match, want);
                if (want.Preset.Report is { } wantedReport && ReportDrift(match, wantedReport).Length > 0)
                    PatchReport(match, wantedReport);
                if (!match.GetEnabledForOutputMedium(want.Medium))
                {
                    if (!match.CanEnableForOutputMedium(medium)) throw new ApiException(422, "OUTPUT_CONTAINER_INCOMPATIBLE", want.View, new { medium = want.Medium });
                    match.EnableForOutputMedium(want.Medium);
                }
            }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave(""))) throw new ApiException(422, "NATIVE_SAVE_FAILED", path);
            IClientHelper.CloseDocument(client, document);
            if (IClientHelper.OpenDocument(client, "OUTPUTJOB", path) is null) throw new ApiException(422, "OUTJOB_REOPEN_FAILED", path);
            var outputs = Readback(client, project, path, wanted);
            var remaining = BuildPlan(client, project, path, wanted, out _);
            if (remaining.Count != 0) throw new ApiException(422, "OUTJOB_OUTPUTS_READBACK_MISMATCH", "After save and reopen the plan is not empty.", new { remaining });
            var bound = Media(Model(path)).Values.FirstOrDefault()?.OutputGroup()?.ProjectPath() ?? "";
            if (string.IsNullOrWhiteSpace(bound) || !Path.GetFullPath(bound).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "OUTJOB_PROJECT_BINDING_WRITE_FAILED", "The output group did not keep the project binding after save/reopen.", new { requested = projectPath, actual = bound });
            Close(client, path);
            return Result("applied", project, path, plan, warnings, new
            {
                created,
                outjob_before_sha256 = outjobBefore,
                outjob_sha256 = Sha256File(path),
                project_before_sha256 = projectBefore,
                project_sha256 = Sha256File(projectPath),
                plan_sha256 = planSha,
                project_backup = projectBackup,
                outjob_backup = outjobBackup,
                outputs,
                gerber_copper_layers = LastCopperLayers.ToArray(),
                authority = "IClient.OpenNewDocument (new OutJob), IProject.DM_AddSourceDocument, IWSM_OutputJobDocument.CreateOutputer, IWSM_OutputJob.AddConfiguration/SetProject, IWSM_Outputer.SetDocumentPath/EnableForOutputMedium, native safe-save, close/reopen readback and an empty re-plan"
            });
        }
        catch (Exception error)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                Close(client, path);
                WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
                File.Copy(projectBackup, projectPath, true);
                if (outjobBackup is not null) File.Copy(outjobBackup, path, true);
                else if (File.Exists(path)) File.Delete(path);
                _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
                reloaded &= priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "OutJob outputs apply and rollback failed.", new { error = error.Message, rollback = rollback.Message, projectBackup, outjobBackup }); }
            throw new ApiException(422, "OUTJOB_OUTPUTS_APPLY_ROLLED_BACK", "OutJob outputs apply failed; the project and OutJob were restored.", new { rollback_verified = rollbackVerified, reloaded, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details });
        }
    }

    /// <summary>The configuration record of a new outputer: the preset's stock record; for Gerber the plot set carries
    /// the board's own copper layers (signal layers and internal planes, read from its native layer stack) instead of
    /// the stock record's four.</summary>
    private static string? ConfigurationRecord(IClient client, IProject project, Wanted want)
    {
        if (want.Member is not null && want.Preset.Configuration is { } familyRecord)
            return Etch.ProviderData.OutputFamilyCore.Patch(familyRecord, want.Fields ?? new SortedDictionary<string, string>());
        if (want.Preset.Configuration is not { } record || want.Preset.Kind != "gerber")
            return want.Preset.Configuration;
        var board = want.Board ?? ProjectBoard(project);
        var copper = CopperLayerIds(client, board);
        return Etch.ProviderData.OutputerGenerationCore.GerberRecordWithCopper(record, copper) ?? record;
    }

    /// <summary>The copper layers of the last Gerber record built (V6 id, native V7 id, plot-set id), for the apply result.</summary>
    [ThreadStatic] private static List<object>? lastCopperLayers;
    private static List<object> LastCopperLayers => lastCopperLayers ??= [];

    /// <summary>The V7 ids of the board's copper layers (top, mid signal layers, internal planes, bottom) in stack order.</summary>
    internal static long[] CopperLayerIds(IClient client, string boardPath)
    {
        var opened = IClientHelper.GetDocumentByPath(client, boardPath) is null;
        if (opened)
        {
            AutomationModule.LeaseDocumentPaths([boardPath]);
            if (IClientHelper.OpenDocument(client, "PCB", boardPath) is null) throw new ApiException(422, "PCBDOC_OPEN_FAILED", boardPath);
        }
        try
        {
            var board = McadActions.Board(boardPath);
            var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", boardPath);
            int top = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"), bottom = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");
            int plane1 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1"), plane16 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16");
            var ids = new List<long>();
            LastCopperLayers.Clear();
            for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            {
                var v6 = (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
                var copper = (v6 >= top && v6 <= bottom) || (v6 >= plane1 && v6 <= plane16);
                if (!copper)
                    continue;
                // Every stack layer object is a legacy layer object (as in DesignPcbStateActions); its native V7 id is
                // used when it is already a plot-set id, else the stock numbering below.
                long? native = Convert.ToInt64(PCB.IPCB_LayerObjectHelper.V7_LayerID((PCB.IPCB_LayerObject)(object)layer).GetID());
                var id = Etch.ProviderData.OutputerGenerationCore.GerberLayerId(v6, top, bottom, plane1, native);
                LastCopperLayers.Add(new { v6, native_id = native, plot_id = id });
                ids.Add(id);
            }
            if (ids.Count < 2) throw new ApiException(422, "BOARD_COPPER_LAYERS_UNREADABLE", boardPath, new { ids });
            return [.. ids];
        }
        finally { if (opened) Close(client, boardPath); }
    }

    /// <summary>The operations apply performs, in order; empty when the OutJob already carries every output.</summary>
    private static List<object> BuildPlan(IClient client, IProject project, string path, Wanted[] wanted, out bool opened)
    {
        var operations = new List<object>();
        RefuseSharedValidationContainers(wanted.Where(want => want.Member?.Family == "validation").Select(want => (want.Medium, want.View)));
        RefuseSharedOutputFiles(wanted.Where(want => want.Member?.Writes is { Length: > 0 }).Select(want => (want.Medium, want.View, (string?)null, (IReadOnlyList<string>)want.Member!.Writes!)));
        opened = false;
        if (!File.Exists(path))
        {
            operations.Add(new { op = "create-outjob", path });
            operations.Add(new { op = "attach", path });
            operations.Add(new { op = "bind-project", project = project.DM_ProjectFullPath() });
            foreach (var want in wanted)
                operations.Add(new { op = "add-output", kind = want.Preset.Kind, type = want.Member?.Type, name = want.View, generator = want.Preset.Generator, category = want.Preset.Category, container = want.Medium, source = Source(project, want), settings = SettingsView(want) });
            return operations;
        }
        if (project.DM_IndexOfSourceDocument(path) < 0) operations.Add(new { op = "attach", path });
        var existing = IClientHelper.GetDocumentByPath(client, path);
        if (existing is null) { if (IClientHelper.OpenDocument(client, "OUTPUTJOB", path) is null) throw new ApiException(422, "OUTJOB_OPEN_FAILED", path); opened = true; }
        try
        {
            var model = Model(path);
            var media = Media(model);
            var bound = media.Values.FirstOrDefault()?.OutputGroup()?.ProjectPath() ?? "";
            if (string.IsNullOrWhiteSpace(bound) || !Path.GetFullPath(bound).Equals(Path.GetFullPath(project.DM_ProjectFullPath()), StringComparison.OrdinalIgnoreCase))
                operations.Add(new { op = "bind-project", project = project.DM_ProjectFullPath(), current = bound });
            var outputers = Outputers(model);
            // Existing validation outputs enabled in a wanted container count too: one validation output per container.
            var validationContainers = wanted.Where(want => want.Member?.Family == "validation").Select(want => want.Medium).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            // Keyed by outputer identity, not view name: two existing outputs of one name are two outputs, and a wanted
            // output that matches an existing one is that output.
            RefuseSharedValidationContainers(wanted.Where(want => want.Member?.Family == "validation")
                .Select(want => (want.Medium, want.View, (string?)(Match(outputers, want) is { } hit ? "outputer:" + outputers.IndexOf(hit) : "wanted:" + want.View)))
                .Concat(outputers.Select((value, index) => (value, index))
                    .Where(row => Etch.ProviderData.OutputFamilyCore.Members.Any(member => member.Family == "validation" && Etch.ProviderData.OutputFamilyCore.SameGenerator(member, row.value.DM_GeneratorName())))
                    .SelectMany(row => validationContainers.Where(row.value.GetEnabledForOutputMedium).Select(container => (container, row.value.DM_ViewName(), (string?)("outputer:" + row.index))))));
            // Outputs writing <project>.<ext>: wanted ones plus existing ones enabled in a wanted container, keyed like validation.
            var fileContainers = wanted.Where(want => want.Member?.Writes is { Length: > 0 }).Select(want => want.Medium).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            RefuseSharedOutputFiles(wanted.Where(want => want.Member?.Writes is { Length: > 0 })
                .Select(want => (want.Medium, want.View, (string?)(Match(outputers, want) is { } hit ? "outputer:" + outputers.IndexOf(hit) : "wanted:" + want.View), (IReadOnlyList<string>)want.Member!.Writes!))
                .Concat(outputers.Select((value, index) => (value, index, writes: WritesOf(value.DM_GeneratorName())))
                    .Where(row => row.writes.Length > 0)
                    .SelectMany(row => fileContainers.Where(row.value.GetEnabledForOutputMedium).Select(container => (container, row.value.DM_ViewName(), (string?)("outputer:" + row.index), (IReadOnlyList<string>)row.writes)))));
            // One add-container per missing container, however many wanted outputs go into it.
            var toAdd = new HashSet<string>(Etch.ProviderData.OutJobOutputPlanCore.ContainersToAdd(media.Keys, wanted.Select(want => want.Medium)), StringComparer.OrdinalIgnoreCase);
            foreach (var want in wanted)
            {
                if (toAdd.Remove(want.Medium)) operations.Add(new { op = "add-container", name = want.Medium, kind = want.Preset.MediumKind });
                var match = Match(outputers, want);
                if (match is null)
                {
                    operations.Add(new { op = "add-output", kind = want.Preset.Kind, type = want.Member?.Type, name = want.View, generator = want.Preset.Generator, category = want.Preset.Category, container = want.Medium, source = Source(project, want), settings = SettingsView(want) });
                    continue;
                }
                if (StaleBoardSource(project, want, match) is { } stale)
                    operations.Add(new { op = "set-source", kind = want.Preset.Kind, name = want.View, current = stale, source = Source(project, want) });
                // An existing BOM report of this name must write the preset's format without opening or asking.
                if (want.Preset.Report is { } report && ReportDrift(match, report) is { Length: > 0 } drift)
                    operations.Add(new { op = "set-report", kind = want.Preset.Kind, name = want.View, format = report.Format, changes = drift.Select(row => new { field = row.Field, expected = row.Expected, current = row.Actual }).ToArray() });
                if (want.Fields is { Count: > 0 } wantedFields && Etch.ProviderData.OutputFamilyCore.Drift(CurrentRecord(match), wantedFields) is { Length: > 0 } settingsDrift)
                    operations.Add(new { op = "set-settings", kind = want.Preset.Kind, type = want.Member?.Type, name = want.View, changes = settingsDrift.Select(row => new { field = row.Field, expected = row.Expected, current = row.Actual }).ToArray() });
                if (!match.GetEnabledForOutputMedium(want.Medium))
                    operations.Add(new { op = "enable-output", kind = want.Preset.Kind, name = want.View, container = want.Medium });
            }
        }
        finally { if (opened) Close(client, path); }
        return operations;
    }

    private static object[] Readback(IClient client, IProject project, string path, Wanted[] wanted)
    {
        var existing = IClientHelper.GetDocumentByPath(client, path);
        var opened = existing is null && IClientHelper.OpenDocument(client, "OUTPUTJOB", path) is not null;
        try
        {
            var outputers = Outputers(Model(path));
            return wanted.Select(want =>
            {
                var match = Match(outputers, want) ?? throw new ApiException(422, "OUTJOB_OUTPUT_NOT_READ_BACK", want.View, new { outputs = outputers.Select(value => new { name = value.DM_ViewName(), generator = value.DM_GeneratorName() }).ToArray() });
                if (want.Fields is { Count: > 0 } readFields && Etch.ProviderData.OutputFamilyCore.Drift(CurrentRecord(match), readFields) is { Length: > 0 } settingsDrift)
                    throw new ApiException(422, "OUTJOB_OUTPUT_SETTINGS_READBACK_MISMATCH", "The output settings did not read back as written.", new { name = match.DM_ViewName(), changes = settingsDrift.Select(row => new { field = row.Field, expected = row.Expected, actual = row.Actual }).ToArray() });
                return (object)new { kind = want.Preset.Kind, type = want.Member?.Type, settings = SettingsView(want), stored_parameters = want.Member is { ReadbackParameters: true } ? StoredParameters(match) : null, name = match.DM_ViewName(), generator = match.DM_GeneratorName(), container = want.Medium, enabled = match.GetEnabledForOutputMedium(want.Medium), source = match.DM_GetDocumentPath(), raw_source = match.DM_GetRawDocumentPath(), configuration_record = Enumerable.Range(0, match.DM_ParameterCount()).Select(index => match.DM_Parameters(index)?.DM_Value()).FirstOrDefault(value => value is not null && value.Contains("Record=", StringComparison.Ordinal))?.Split('|').FirstOrDefault(field => field.StartsWith("Record=", StringComparison.Ordinal)), report = want.Preset.Report is { } report ? ReportReadback(match, report) : null };
            }).ToArray();
        }
        finally { if (opened) Close(client, path); }
    }

    /// <summary>The outputer's stored parameters, bounded (Etch.ProviderData.OutputFamilyCore.StoredParameters): how
    /// Altium stores a choice etch does not type (the Save As/Export format).</summary>
    private static object[] StoredParameters(WS_Interfaces.IWSM_Outputer outputer) =>
        Etch.ProviderData.OutputFamilyCore.StoredParameters(Enumerable.Range(0, outputer.DM_ParameterCount()).Select(index => outputer.DM_Parameters(index))
                .Where(value => value is not null).Select(value => (value!.DM_Name() ?? "", value.DM_Value() ?? "")))
            .Select(row => (object)new { name = row.Name, length = row.Length, fields = row.Fields, text = row.Text, truncated = row.Truncated }).ToArray();

    /// <summary>The BOM report settings read back by name: format, batch mode, grouped and shown columns.</summary>
    private static object ReportReadback(WS_Interfaces.IWSM_Outputer outputer, BomReport report)
    {
        var values = ReportValues(outputer);
        string Field(string parameter, string field) => Etch.ProviderData.BomReportCore.Field(values.GetValueOrDefault(parameter), field);
        string[] Columns(string parameter) => (values.GetValueOrDefault(parameter) ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries).Select(item => item.Split('=', 2)[0]).ToArray();
        var drift = ReportDrift(outputer, report);
        if (drift.Length > 0)
            throw new ApiException(422, "OUTJOB_BOM_REPORT_READBACK_MISMATCH", "The BOM report settings did not read back as written.", new { name = outputer.DM_ViewName(), changes = drift.Select(row => new { field = row.Field, expected = row.Expected, actual = row.Actual }).ToArray() });
        return new { format = report.Format, batch_mode = Field("General", "BatchMode"), open_exported = Field("General", "OpenExported"), show_export_options = Field("General", "ShowExportOptions"), group_columns = Columns("GroupOrder"), columns = Columns("VisibleOrder"), parameters = values.Keys.ToArray() };
    }

    private static (IProject Project, string Path, Wanted[] Wanted, string[] Warnings) Inputs(JsonElement parameters)
    {
        var project = WorkspaceActions.ResolveProject(parameters);
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") is { Length: > 0 } value ? value : throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase)) throw new ApiException(400, "OUTJOB_EXTENSION_INVALID", path);
        if (!parameters.TryGetProperty("outputs", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            throw new ApiException(400, "OUTPUTS_REQUIRED", "outputs must be a non-empty array of {kind, name?, container?}.");
        var wanted = new List<Wanted>();
        var warnings = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            JsonFields.Only(item, "output", "kind", "type", "name", "container", "source", "settings");
            var kind = JsonFields.String(item, "kind") ?? throw new ApiException(400, "FIELD_REQUIRED", "outputs[].kind");
            Etch.ProviderData.OutputFamilyCore.Member? member = null;
            SortedDictionary<string, string>? fields = null;
            var preset = Presets.FirstOrDefault(value => value.Kind == kind);
            if (preset is not null)
            {
                if (item.TryGetProperty("type", out _) || item.TryGetProperty("settings", out _)) throw new ApiException(400, "OUTPUT_FIELD_UNSUPPORTED", $"{kind}: type and settings belong to the output families ({string.Join(", ", Etch.ProviderData.OutputFamilyCore.Families)}).");
            }
            else
            {
                var (resolved, error, supported) = Etch.ProviderData.OutputFamilyCore.Resolve(kind, JsonFields.String(item, "type"));
                if (error == "OUTJOB_OUTPUT_NOT_RUNNABLE")
                    throw new ApiException(400, error, Etch.ProviderData.OutputFamilyCore.NotRunnableMessage(kind, JsonFields.String(item, "type"))!, new { type = JsonFields.String(item, "type") });
                if (resolved is null) throw new ApiException(400, error!, kind, new { supported = error == "OUTPUT_KIND_UNSUPPORTED" ? Presets.Select(value => value.Kind).Concat(supported).ToArray() : supported });
                member = resolved;
                preset = FamilyPreset(member);
                fields = FamilyFields(member, item);
            }
            if (kind == "ipc-2581")
                warnings.Add("ipc-2581: while Altium's installed IPC-2581 exporter cannot run, outjob.run skips this output with a loud IPC2581_EXPORTER_BROKEN warning (and refuses boards with negative planes); keep it in its own container so it never stops the other outputs");
            var view = JsonFields.String(item, "name") is { Length: > 0 } name ? name : preset.View;
            var medium = JsonFields.String(item, "container") is { Length: > 0 } container ? container : preset.Medium;
            if (wanted.Any(value => value.View.Equals(view, StringComparison.OrdinalIgnoreCase))) throw new ApiException(400, "OUTPUT_NAME_DUPLICATE", view);
            string? board = null;
            if (JsonFields.String(item, "source") is { Length: > 0 } sourceText)
            {
                if (preset.Source != "pcb") throw new ApiException(400, "OUTPUT_SOURCE_UNSUPPORTED", $"{kind}: only PCB outputs take a source.");
                // (document outputs such as harness prints read the project's one document of their kind)
                var full = Path.GetFullPath(ServerConfig.Load().RequireAllowedPath(sourceText));
                board = ProjectBoards(project).FirstOrDefault(value => string.Equals(Path.GetFullPath(value), full, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ApiException(404, "OUTPUT_SOURCE_NOT_IN_PROJECT", full, new { boards = ProjectBoards(project) });
            }
            wanted.Add(new Wanted(preset, view, medium, board, member, fields));
        }
        if (wanted.Count == 0) throw new ApiException(400, "OUTPUTS_REQUIRED", "No creatable output was requested.", new { warnings });
        return (project, path, wanted.ToArray(), warnings.ToArray());
    }

    /// <summary>A PCB output's source is Altium's own project-relative "[PCB Document]" (stored as an empty document path,
    /// as in Altium's stock OutJobs): it resolves to the project's one PcbDoc when the outputs are generated, so the OutJob
    /// keeps working after the project folder moves. A bare file name made the generators plot a new, empty document of
    /// that name, and a full path keeps pointing at the old folder. Schematic prints take every physical sheet.</summary>
    private static string Source(IProject project, Wanted want)
    {
        var preset = want.Preset;
        if (preset.Source == "schematics") return SchematicSource;
        if (preset.Source == "project") return ProjectSource;
        if (preset.Source.StartsWith('.')) return ProjectDocument(project, preset.Source);
        if (want.Board is not null) return want.Board;
        _ = ProjectBoard(project);
        return PcbSource;
    }

    /// <summary>The document path written through IWSM_Outputer.SetDocumentPath ("" is Altium's "[PCB Document]").</summary>
    private static string StoredSource(IProject project, Wanted want)
    {
        var preset = want.Preset;
        if (preset.Source == "schematics") return SchematicSource;
        // A project report (the assembly BOM) reads the whole project, as in Altium's stock OutJobs.
        if (preset.Source == "project") return "";
        // A document output (harness prints, BOM checks) reads the project's one document of its kind, stored by full path.
        if (preset.Source.StartsWith('.')) return ProjectDocument(project, preset.Source);
        // An explicit board (a project with more than one PcbDoc, e.g. a board and its panel) is stored as its full path.
        if (want.Board is not null) return want.Board;
        _ = ProjectBoard(project);
        return "";
    }

    private static string[] ProjectBoards(IProject project) =>
        Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(value => value is not null && value.DM_FullPath().EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase)).Select(value => value!.DM_FullPath()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>The project's one document with this extension (.WirDoc, .LdrDoc, .BomDoc).</summary>
    private static string ProjectDocument(IProject project, string extension)
    {
        var documents = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(value => value is not null && value.DM_FullPath().EndsWith(extension, StringComparison.OrdinalIgnoreCase)).Select(value => value!.DM_FullPath()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return documents.Length == 1 ? documents[0] : throw new ApiException(409, documents.Length == 0 ? "OUTPUT_SOURCE_DOCUMENT_MISSING" : "OUTPUT_SOURCE_DOCUMENT_AMBIGUOUS", $"This output needs exactly one {extension} in the project.", new { extension, documents });
    }

    private static string ProjectBoard(IProject project)
    {
        var boards = ProjectBoards(project);
        return boards.Length == 1 ? boards[0] : throw new ApiException(409, "PROJECT_PCB_AMBIGUOUS", "A PCB output needs exactly one PcbDoc in the project, or an explicit outputs[].source.", new { boards });
    }

    /// <summary>A PCB output whose stored source names the project's board by file name or by a full path (also a stale
    /// path of a moved project folder) is re-pointed to "[PCB Document]"; any other stored source is left alone.</summary>
    private static string? StaleBoardSource(IProject project, Wanted want, WS_Interfaces.IWSM_Outputer outputer)
    {
        var preset = want.Preset;
        if (preset.Source != "pcb") return null;
        var raw = outputer.DM_GetRawDocumentPath() ?? "";
        if (want.Board is not null)
            return string.Equals(raw.Replace('/', '\\'), want.Board, StringComparison.OrdinalIgnoreCase) ? null : raw;
        if (raw.Length == 0) return null;
        return NamesBoard(raw, ProjectBoard(project)) ? raw : null;
    }

    /// <summary>True when a stored document path names the board file (bare name, relative or full path, any folder).</summary>
    internal static bool NamesBoard(string raw, string board) =>
        !raw.StartsWith('[') && string.Equals(raw.Replace('/', '\\').Split('\\')[^1], board.Replace('/', '\\').Split('\\')[^1], StringComparison.OrdinalIgnoreCase);

    private static void RefuseSharedValidationContainers(IEnumerable<(string Container, string Output)> validationOutputs) =>
        RefuseSharedValidationContainers(validationOutputs.Select(row => (row.Container, row.Output, (string?)null)));

    private static void RefuseSharedValidationContainers(IEnumerable<(string Container, string Output, string? Identity)> validationOutputs)
    {
        var shared = Etch.ProviderData.OutJobOutputPlanCore.SharedValidationContainers(validationOutputs);
        if (shared.Count > 0)
            throw new ApiException(422, "OUTJOB_VALIDATION_CONTAINER_SHARED", "One validation output per container: Altium's validation outputs in one folder overwrite each other's <project>.html report.", new { containers = shared });
    }

    private static void RefuseSharedOutputFiles(IEnumerable<(string Container, string Output, string? Identity, IReadOnlyList<string> Writes)> outputs)
    {
        var shared = Etch.ProviderData.OutJobOutputPlanCore.SharedOutputFiles(outputs);
        if (shared.Count > 0)
            throw new ApiException(422, "OUTJOB_OUTPUT_FILE_SHARED", "Outputs in one container that write the same <project>.<ext> file overwrite each other; give each its own container.", new { containers = shared });
    }

    /// <summary>The extensions an existing outputer writes, from the family member with its generator (none when unknown).</summary>
    private static string[] WritesOf(string? generator) =>
        Etch.ProviderData.OutputFamilyCore.Members.FirstOrDefault(member => member.Writes is { Length: > 0 } && Etch.ProviderData.OutputFamilyCore.SameGenerator(member, generator))?.Writes ?? [];

    private static WS_Interfaces.IWSM_Outputer? Match(List<WS_Interfaces.IWSM_Outputer> outputers, Wanted want)
    {
        var hits = outputers.Where(value => (want.Member is { } member ? Etch.ProviderData.OutputFamilyCore.SameGenerator(member, value.DM_GeneratorName()) : Same(value.DM_GeneratorName(), want.Preset.Generator)) && value.DM_ViewName().Equals(want.View, StringComparison.OrdinalIgnoreCase)).ToArray();
        return hits.Length > 1 ? throw new ApiException(409, "OUTJOB_OUTPUT_AMBIGUOUS", want.View) : hits.FirstOrDefault();
    }

    /// <summary>Generator identity ignoring case and spaces (the factory takes "Gerber X2"; readback may spell it without the space).
    /// The BOM report is created as "BOM_PartType" and reads back as generator "BOM".</summary>
    private static bool Same(string? native, string preset) =>
        string.Equals((native ?? "").Replace(" ", ""), preset.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)
        || preset == BomReportGenerator && string.Equals(native, "BOM", StringComparison.OrdinalIgnoreCase);
    private const string BomReportGenerator = "BOM_PartType";

    private static IWSM_OutputJobDocument Model(string path)
    {
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        return IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, path) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", path);
    }

    private static Dictionary<string, WS_Interfaces.IWSM_OutputMedium> Media(IWSM_OutputJobDocument model) =>
        Enumerable.Range(0, model.GetState_OutputMediumCount()).Select(index => IWSM_OutputJobDocumentHelper.GetState_OutputMedium(model, index)).Where(value => value is not null)
            .ToDictionary(value => value!.GetState_Name(), value => (WS_Interfaces.IWSM_OutputMedium)(object)value!, StringComparer.OrdinalIgnoreCase);

    private static List<WS_Interfaces.IWSM_Outputer> Outputers(IWSM_OutputJobDocument model) =>
        Enumerable.Range(0, model.GetState_OutputerCount()).Select(index => IWSM_OutputJobDocumentHelper.GetState_Outputer(model, index)).Where(value => value is not null)
            .Select(value => (WS_Interfaces.IWSM_Outputer)(object)value!).ToList();

    private static void Close(IClient client, string path)
    {
        var open = IClientHelper.GetDocumentByPath(client, path);
        if (open is null) return;
        open.SetModified(false);
        IClientHelper.CloseDocument(client, open);
    }

    private static object Result(string status, IProject project, string path, List<object> plan, string[] warnings, object? applied) => new
    {
        status,
        project_path = project.DM_ProjectFullPath(),
        path,
        outjob_exists = File.Exists(path),
        operations = plan,
        plan_sha256 = PlanSha(plan),
        warnings,
        applied
    };

    private static string PlanSha(List<object> plan) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(plan, JsonOptions.Default)))).ToLowerInvariant();
    private static string Sha256File(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
}
