using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// outjob.outputs.plan / outjob.outputs.apply: make an OutJob of a project carry a set of named outputs
/// (schematic PDF, board STEP, pick and place, Gerber, NC drill). A missing OutJob is created by Altium itself
/// (IClient.OpenNewDocument + native save-as) and attached to the project; each missing output is created with the
/// registered outputer factory (IWSM_OutputJobDocument.CreateOutputer), bound to its source and enabled in its output
/// container; the output group is bound to the project. Native save, close, reopen, then every requested output is read
/// back by generator, name, source and container. The plan lists exactly the operations apply performs; a second apply
/// finds nothing to do and writes nothing. IPC-2581 is not created (skipped with a warning).
/// </summary>
internal static class OutJobOutputsActions
{
    internal const string PlanAction = "outjob.outputs.plan";
    internal const string ApplyAction = "outjob.outputs.apply";

    internal sealed record Preset(string Kind, string Category, string Generator, string View, string Source, string MediumKind, string Medium, string? Configuration = null);

    /// <summary>Supported output kinds: registration category, native generator, default output name, source, container.</summary>
    internal static readonly Preset[] Presets =
    [
        new("schematic-pdf", "Documentation", "Schematic Print", "Schematic Prints", "schematics", "PDF", "PDF"),
        new("step", "Export", "ExportSTEP", "Export STEP", "pcb", "Generate Files", "Folder Structure", StepRecord),
        new("pick-place", "Assembly", "Pick Place", "Generates pick and place files", "pcb", "Generate Files", "Folder Structure", PickPlaceRecord),
        new("gerber", "Fabrication", "Gerber", "Gerber Files", "pcb", "Generate Files", "Folder Structure", GerberRecord),
        new("gerber-x2", "Fabrication", "Gerber X2", "Gerber X2 Files", "pcb", "Generate Files", "Folder Structure"),
        new("nc-drill", "Fabrication", "NC Drill", "NC Drill Files", "pcb", "Generate Files", "Folder Structure"),
    ];

    // A new outputer has no configuration record, and Altium then generates nothing useful (Gerber: no layer plotted,
    // only an empty aperture file; STEP: pcb.mcad.export_step needs the record). These are Altium's own stock records
    // (a stock Assembly OutJob's ExportSTEP, a stock fabrication Gerber setup plotting copper, mask, paste, silk and
    // outline layers) and a pick and place setup writing CSV in mm.
    private const string StepRecord = "Record=ExportSTEPView|ExportComponentOptions=0|ExportModelsOption=2|ExportHolesOption=0|CanSelectPrimitives=False|IncludeMechanicalPadHoles=False|IncludeElectricalPadHoles=False|IncludeFreePadHoles=False|ExportFoldedBoard=True|ExportFoldedBoardRate=100|ComponentSuffixType=0|ComponentSuffix= |ExportCopperOption=0|ExportCopperLayer=1|ExportPadAndViaBarrelsOnly=False|IgnoreBoardCopperLayerColors=False|ExportAsSinglePart=False";
    private const string PickPlaceRecord = "Record=PickPlaceView|Units=Metric|GenerateCSVFormat=True|GenerateTextFormat=False";
    private const string GerberRecord = "AddToAllLayerClasses.Set= |AddToAllPlots.Set=SerializeLayerHash.Version~2,ClassName~TLayerToBoolean|CentrePlots=False|DrillDrawingSymbol=GraphicsSymbol|DrillDrawingSymbolSize=500000|EmbeddedApertures=True|FilmBorderSize=10000000|FilmXSize=200000000|FilmYSize=160000000|FlashAllFills=False|FlashPadShapes=True|G54OnApertureChange=False|GenerateDRCRulesFile=True|GenerateReliefShapes=True|GerberUnit=Imperial|IncludeUnconnectedMidLayerPads=False|LayerClassesMirror.Set= |LayerClassesPlot.Set= |LeadingAndTrailingZeroesMode=SuppressLeadingZeroes|MaxApertureSize=2500000|MinusApertureTolerance=50|Mirror.Set=SerializeLayerHash.Version~2,ClassName~TLayerToBoolean|MirrorDrillDrawingPlots=False|MirrorDrillGuidePlots=False|NumberOfDecimals=5|OptimizeChangeLocationCommands=True|OriginPosition=Absolute|Panelize=False|Plot.Set=SerializeLayerHash.Version~2,ClassName~TLayerToBoolean,16973830~1,16973832~1,16973834~1,16777217~1,16777218~1,16777219~1,16842751~1,16973835~1,16973833~1,16973831~1,16908289~1,16908295~1,16908301~1,16908303~1,16908304~1,16973837~1,16973848~1,16973849~1|PlotPositivePlaneLayers=False|PlotUsedDrillDrawingLayerPairs=False|PlotUsedDrillGuideLayerPairs=False|PlusApertureTolerance=50|Record=GerberView|SoftwareArcs=False|Sorted=False";
    private const string ConfigurationParameter = "OutputConfigurationParameter1";

    private const string SchematicSource = "[Project Physical Documents]";
    private const string PcbSource = "[PCB Document]";
    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal) { "ipc-2581" };

    internal sealed record Wanted(Preset Preset, string View, string Medium, string? Board = null);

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
        if (JsonFields.String(parameters, "expected_project_sha256") is { Length: > 0 } expectedProject && !expectedProject.Equals(projectBefore, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project changed after inspection.", new { expected = expectedProject, actual = projectBefore });
        var exists = File.Exists(path);
        var outjobBefore = exists ? Sha256File(path) : null;
        var expectedOutJob = JsonFields.String(parameters, "expected_sha256");
        if (exists && string.IsNullOrEmpty(expectedOutJob)) throw new ApiException(400, "FIELD_REQUIRED", "expected_sha256 (the OutJob exists)");
        if (exists && !expectedOutJob!.Equals(outjobBefore, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", "OutJob changed after inspection.", new { expected = expectedOutJob, actual = outjobBefore });
        var plan = BuildPlan(client, project, path, wanted, out _);
        var planSha = PlanSha(plan);
        if (JsonFields.String(parameters, "expected_plan_sha256") is { Length: > 0 } expectedPlan && !expectedPlan.Equals(planSha, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "OUTJOB_OUTPUTS_PLAN_STALE", "The plan differs from the planned one.", new { expected = expectedPlan, actual = planSha });
        if (plan.Count == 0)
        {
            var unchanged = Readback(client, project, path, wanted);
            return Result("unchanged", project, path, plan, warnings, new { outjob_sha256 = outjobBefore, project_sha256 = projectBefore, outputs = unchanged });
        }
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var projectBackup = projectPath + "." + stamp + ".bak";
        File.Copy(projectPath, projectBackup, false);
        var outjobBackup = exists ? path + "." + stamp + ".bak" : null;
        if (outjobBackup is not null) File.Copy(path, outjobBackup, false);
        AutomationModule.LeaseDocumentPaths([path]);
        try
        {
            object? created = null;
            if (!exists) created = NativeNewDocument.Create(client, path, null);
            if (project.DM_IndexOfSourceDocument(path) < 0)
            {
                project.DM_AddSourceDocument(path);
                var server = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
                server.SetModified(true);
                if (!server.DoSafeFileSave("")) throw new ApiException(422, "PROJECT_SAVE_REJECTED", projectPath);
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
                    if (want.Preset.Configuration is { } record)
                    {
                        match.DM_ClearParameters();
                        match.DM_AddParameter(ConfigurationParameter, record);
                    }
                }
                else if (StaleBoardSource(project, want, match) is not null)
                    match.SetDocumentPath(StoredSource(project, want));
                if (!match.GetEnabledForOutputMedium(want.Medium))
                {
                    if (!match.CanEnableForOutputMedium(medium)) throw new ApiException(422, "OUTPUT_CONTAINER_INCOMPATIBLE", want.View, new { medium = want.Medium });
                    match.EnableForOutputMedium(want.Medium);
                }
            }
            document.SetModified(true);
            if (!document.DoSafeFileSave("")) throw new ApiException(422, "NATIVE_SAVE_FAILED", path);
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
                authority = "IClient.OpenNewDocument (new OutJob), IProject.DM_AddSourceDocument, IWSM_OutputJobDocument.CreateOutputer, IWSM_OutputJob.AddConfiguration/SetProject, IWSM_Outputer.SetDocumentPath/EnableForOutputMedium, native safe-save, close/reopen readback and an empty re-plan"
            });
        }
        catch (Exception error)
        {
            try
            {
                Close(client, path);
                WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
                File.Copy(projectBackup, projectPath, true);
                if (outjobBackup is not null) File.Copy(outjobBackup, path, true);
                else if (File.Exists(path)) File.Delete(path);
                _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "OutJob outputs apply and rollback failed.", new { error = error.Message, rollback = rollback.Message, projectBackup, outjobBackup }); }
            throw new ApiException(422, "OUTJOB_OUTPUTS_APPLY_ROLLED_BACK", "OutJob outputs apply failed; the project and OutJob were restored.", new { error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details });
        }
    }

    /// <summary>The operations apply performs, in order; empty when the OutJob already carries every output.</summary>
    private static List<object> BuildPlan(IClient client, IProject project, string path, Wanted[] wanted, out bool opened)
    {
        var operations = new List<object>();
        opened = false;
        if (!File.Exists(path))
        {
            operations.Add(new { op = "create-outjob", path });
            operations.Add(new { op = "attach", path });
            operations.Add(new { op = "bind-project", project = project.DM_ProjectFullPath() });
            foreach (var want in wanted)
                operations.Add(new { op = "add-output", kind = want.Preset.Kind, name = want.View, generator = want.Preset.Generator, category = want.Preset.Category, container = want.Medium, source = Source(project, want) });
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
            foreach (var want in wanted)
            {
                if (!media.ContainsKey(want.Medium)) operations.Add(new { op = "add-container", name = want.Medium, kind = want.Preset.MediumKind });
                var match = Match(outputers, want);
                if (match is null)
                {
                    operations.Add(new { op = "add-output", kind = want.Preset.Kind, name = want.View, generator = want.Preset.Generator, category = want.Preset.Category, container = want.Medium, source = Source(project, want) });
                    continue;
                }
                if (StaleBoardSource(project, want, match) is { } stale)
                    operations.Add(new { op = "set-source", kind = want.Preset.Kind, name = want.View, current = stale, source = Source(project, want) });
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
                return (object)new { kind = want.Preset.Kind, name = match.DM_ViewName(), generator = match.DM_GeneratorName(), container = want.Medium, enabled = match.GetEnabledForOutputMedium(want.Medium), source = match.DM_GetDocumentPath(), raw_source = match.DM_GetRawDocumentPath(), configuration_record = Enumerable.Range(0, match.DM_ParameterCount()).Select(index => match.DM_Parameters(index)?.DM_Value()).FirstOrDefault(value => value is not null && value.Contains("Record=", StringComparison.Ordinal))?.Split('|').FirstOrDefault(field => field.StartsWith("Record=", StringComparison.Ordinal)) };
            }).ToArray();
        }
        finally { if (opened) Close(client, path); }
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
            JsonFields.Only(item, "output", "kind", "name", "container", "source");
            var kind = JsonFields.String(item, "kind") ?? throw new ApiException(400, "FIELD_REQUIRED", "outputs[].kind");
            if (Skipped.Contains(kind)) { warnings.Add($"{kind}: not created (IPC-2581 stays skipped; use Gerber X2 or ODB++ outputs)"); continue; }
            var preset = Presets.FirstOrDefault(value => value.Kind == kind) ?? throw new ApiException(400, "OUTPUT_KIND_UNSUPPORTED", kind, new { supported = Presets.Select(value => value.Kind).Concat(Skipped).ToArray() });
            var view = JsonFields.String(item, "name") is { Length: > 0 } name ? name : preset.View;
            var medium = JsonFields.String(item, "container") is { Length: > 0 } container ? container : preset.Medium;
            if (wanted.Any(value => value.View.Equals(view, StringComparison.OrdinalIgnoreCase))) throw new ApiException(400, "OUTPUT_NAME_DUPLICATE", view);
            string? board = null;
            if (JsonFields.String(item, "source") is { Length: > 0 } sourceText)
            {
                if (preset.Source != "pcb") throw new ApiException(400, "OUTPUT_SOURCE_UNSUPPORTED", $"{kind}: only PCB outputs take a source.");
                var full = Path.GetFullPath(ServerConfig.Load().RequireAllowedPath(sourceText));
                board = ProjectBoards(project).FirstOrDefault(value => string.Equals(Path.GetFullPath(value), full, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ApiException(404, "OUTPUT_SOURCE_NOT_IN_PROJECT", full, new { boards = ProjectBoards(project) });
            }
            wanted.Add(new Wanted(preset, view, medium, board));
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
        if (want.Board is not null) return want.Board;
        _ = ProjectBoard(project);
        return PcbSource;
    }

    /// <summary>The document path written through IWSM_Outputer.SetDocumentPath ("" is Altium's "[PCB Document]").</summary>
    private static string StoredSource(IProject project, Wanted want)
    {
        var preset = want.Preset;
        if (preset.Source == "schematics") return SchematicSource;
        // An explicit board (a project with more than one PcbDoc, e.g. a board and its panel) is stored as its full path.
        if (want.Board is not null) return want.Board;
        _ = ProjectBoard(project);
        return "";
    }

    private static string[] ProjectBoards(IProject project) =>
        Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(value => value is not null && value.DM_FullPath().EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase)).Select(value => value!.DM_FullPath()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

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

    private static WS_Interfaces.IWSM_Outputer? Match(List<WS_Interfaces.IWSM_Outputer> outputers, Wanted want)
    {
        var hits = outputers.Where(value => Same(value.DM_GeneratorName(), want.Preset.Generator) && value.DM_ViewName().Equals(want.View, StringComparison.OrdinalIgnoreCase)).ToArray();
        return hits.Length > 1 ? throw new ApiException(409, "OUTJOB_OUTPUT_AMBIGUOUS", want.View) : hits.FirstOrDefault();
    }

    /// <summary>Generator identity ignoring case and spaces (the factory takes "Gerber X2"; readback may spell it without the space).</summary>
    private static bool Same(string? native, string preset) => string.Equals((native ?? "").Replace(" ", ""), preset.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);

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
