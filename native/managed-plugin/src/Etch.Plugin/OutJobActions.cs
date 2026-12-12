using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Text.RegularExpressions;
using EDP;
using DXP;

namespace Etch.Plugin;

internal static class OutJobActions
{
    private static readonly string[] KnownGenerators =
    ["Gerber", "Gerber X2", "ODB++", "NC Drill", "Pick and Place", "Bill of Materials", "PDF", "STEP", "IPC-2581"];

    internal static object Validate(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "outjob.validate params", "project_path", "path", "artifact_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", path) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", path);
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        var model = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, path) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", path);
        var projectMember = project.DM_IndexOfSourceDocument(path) >= 0;
        var modelProjectPaths = Enumerable.Range(0, model.GetState_OutputMediumCount()).Select(index => EDP.IWSM_OutputJobDocumentHelper.GetState_OutputMedium(model, index))
            .Where(value => value is not null).Select(value => ((WS_Interfaces.IWSM_OutputMedium)(object)value!).OutputGroup()?.ProjectPath() ?? "")
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
        var projectBindingValid = modelProjectPaths.Length == 1 && Path.GetFullPath(modelProjectPaths[0]).Equals(Path.GetFullPath(project.DM_ProjectFullPath()), StringComparison.OrdinalIgnoreCase);
        var projectDocuments = new List<string>();
        var pcbDocuments = new List<string>();
        for (var i = 0; i < project.DM_LogicalDocumentCount(); i++)
        {
            var value = IProjectHelper.DM_LogicalDocuments(project, i);
            if (value is null || string.IsNullOrWhiteSpace(value.DM_FullPath()))
                continue;
            projectDocuments.Add(value.DM_FullPath());
            if (value.DM_FullPath().EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
                pcbDocuments.Add(value.DM_FullPath());
        }
        var rows = new List<object>();
        var releaseErrors = new List<object>();
        var editorErrors = new List<object>();
        for (var index = 0; index < model.GetState_OutputerCount(); index++)
        {
            var raw = EDP.IWSM_OutputJobDocumentHelper.GetState_Outputer(model, index);
            if (raw is null)
                continue;
            var native = (WS_Interfaces.IWSM_Outputer)(object)raw;
            var bom = native.DM_GeneratorName().Equals("BOM", StringComparison.OrdinalIgnoreCase) || native.DM_ViewName().Contains("Bill of Materials", StringComparison.OrdinalIgnoreCase);
            string? bomTemplate = null;
            string? bomBatchMode = null;
            var nativeParameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var parameterIndex = 0; parameterIndex < native.DM_ParameterCount(); parameterIndex++)
            {
                var parameter = native.DM_Parameters(parameterIndex);
                if (parameter is null)
                    continue;
                nativeParameters[parameter.DM_Name()] = parameter.DM_Value() ?? "";
                if (bom && parameter.DM_Name().Equals("General", StringComparison.OrdinalIgnoreCase))
                {
                    bomTemplate = RecordField(parameter.DM_Value() ?? "", "TemplateFilename");
                    bomBatchMode = RecordField(parameter.DM_Value() ?? "", "BatchMode");
                }
            }
            var bomTemplateResolved = Etch.ProviderData.PluginReliabilityCore.ResolveBomTemplate(project.DM_ProjectFullPath(), bomTemplate);
            var templateExists = bomTemplateResolved is not null && File.Exists(bomTemplateResolved);
            var nativeDefaultBom = bom && !nativeParameters.ContainsKey("General") && nativeParameters.TryGetValue("ColumnNameFormat", out var columnNameFormat) && columnNameFormat.Equals("CaptionAsName", StringComparison.OrdinalIgnoreCase);
            var nativeCsvBom = bom && bomBatchMode == "1";
            var bomMode = !bom ? null : templateExists ? "template" : nativeCsvBom ? "csv" : nativeDefaultBom ? "native-default-report" : "unconfigured";
            var source = native.DM_GetDocumentPath() ?? "";
            var missing = native.IsMissingFiles();
            var outputCategory = native.DM_GetOutputCategory().ToString();
            var pageOptions = ReadPageOptions(native);
            var compatibility = ProbeCompatibility(native, pageOptions);
            var enabledMedia = new List<string>();
            var incompatibleMedia = new List<string>();
            var bindings = new List<object>();
            var invalidEnabledBinding = false;
            var enabledBindingCount = 0;
            var boundBindingCount = 0;
            for (var mediumIndex = 0; mediumIndex < model.GetState_OutputMediumCount(); mediumIndex++)
            {
                var rawMedium = EDP.IWSM_OutputJobDocumentHelper.GetState_OutputMedium(model, mediumIndex);
                if (rawMedium is null)
                    continue;
                var medium = (WS_Interfaces.IWSM_OutputMedium)(object)rawMedium;
                var name = rawMedium.GetState_Name();
                var mediumKind = DeclaredMediumKind(path, name);
                var enabled = native.GetEnabledForOutputMedium(name);
                var compatible = native.CanEnableForOutputMedium(medium);
                var pageCompatible = pageOptions is null || pageOptions.paper_kind_supported;
                var configurationValid = !bom || templateExists || mediumKind == "folder" && (nativeDefaultBom || nativeCsvBom);
                if (enabled)
                {
                    enabledMedia.Add(name);
                    enabledBindingCount++;
                }
                if (enabled && !compatible)
                    incompatibleMedia.Add(name);
                var bindingCode = enabled && missing ? "SOURCE_FILES_MISSING" : enabled && !compatible ? "OUTPUT_CONTAINER_INCOMPATIBLE" : enabled && !pageCompatible ? "PAGE_SETUP_CONTAINER_MISMATCH" : enabled && !configurationValid ? mediumKind == "pdf" ? "PDF_BOM_TEMPLATE_REQUIRED" : "BOM_CONFIGURATION_REQUIRED" : null;
                if (bindingCode is not null)
                    invalidEnabledBinding = true;
                else if (enabled)
                    boundBindingCount++;
                bindings.Add(new
                {
                    medium = name,
                    medium_kind = mediumKind,
                    enabled,
                    compatible,
                    page_compatible = pageCompatible,
                    source_resolved = !missing,
                    configuration_valid = configurationValid,
                    status = !enabled ? "disabled" : bindingCode is null ? "bound" : "error",
                    code = bindingCode
                });
            }
            var sourceIsProject = source.Equals("[Project]", StringComparison.OrdinalIgnoreCase);
            var sourceIsPcb = source.Equals("[PCB Document]", StringComparison.OrdinalIgnoreCase);
            var sourceIsProjectPhysical = source.Equals("[Project Physical Documents]", StringComparison.OrdinalIgnoreCase);
            var sourceIsActiveBom = source.Equals("[ActiveBOM Document]", StringComparison.OrdinalIgnoreCase);
            var activeBomDocuments = projectDocuments.Where(value => value.EndsWith(".BomDoc", StringComparison.OrdinalIgnoreCase)).ToArray();
            var sourceResolution = sourceIsProject || sourceIsProjectPhysical ? project.DM_ProjectFullPath() : sourceIsPcb ? pcbDocuments.Count == 1 ? pcbDocuments[0] : null : sourceIsActiveBom ? activeBomDocuments.Length == 1 ? activeBomDocuments[0] : null : Path.IsPathRooted(source) ? source : Path.Combine(Path.GetDirectoryName(project.DM_ProjectFullPath())!, source);
            var sourceExists = sourceIsProjectPhysical ? projectDocuments.Count > 0 : sourceResolution is not null && File.Exists(sourceResolution);
            var sourceProjectMember = sourceIsProject || sourceIsProjectPhysical || sourceResolution is not null && project.DM_IndexOfSourceDocument(sourceResolution) >= 0;
            var sourceBindingCode = missing ? "SOURCE_FILES_MISSING" : sourceIsProjectPhysical && projectDocuments.Count == 0 ? "PROJECT_HAS_NO_PHYSICAL_DOCUMENTS" : sourceIsPcb && pcbDocuments.Count == 0 ? "PROJECT_HAS_NO_PCBDOC" : sourceIsPcb && pcbDocuments.Count > 1 ? "PCB_DOCUMENT_SOURCE_AMBIGUOUS" : sourceIsActiveBom && activeBomDocuments.Length == 0 ? "PROJECT_HAS_NO_ACTIVEBOM" : sourceIsActiveBom && activeBomDocuments.Length > 1 ? "ACTIVEBOM_SOURCE_AMBIGUOUS" : !sourceExists ? "OUTPUT_SOURCE_NOT_FOUND" : !sourceProjectMember ? "OUTPUT_SOURCE_NOT_PROJECT_MEMBER" : null;
            var sourceBinding = new
            {
                token = source,
                kind = sourceIsProject ? "project" : sourceIsProjectPhysical ? "project-physical-documents" : sourceIsPcb ? "pcb-document" : sourceIsActiveBom ? "active-bom-document" : "document",
                resolved_path = sourceResolution,
                exists = sourceExists,
                project_member = sourceProjectMember,
                native_missing_files = missing,
                status = sourceBindingCode is null ? "bound" : "error",
                code = sourceBindingCode
            };
            var codes = new List<string>();
            if (!projectMember)
                codes.Add("OUTJOB_NOT_PROJECT_MEMBER");
            if (sourceBindingCode is not null)
                codes.Add(sourceBindingCode);
            if (incompatibleMedia.Count > 0)
                codes.Add("OUTPUT_CONTAINER_INCOMPATIBLE");
            if (enabledMedia.Count > 0 && pageOptions is { paper_kind_supported: false })
                codes.Add("PAGE_SETUP_CONTAINER_MISMATCH");
            if (invalidEnabledBinding)
                codes.Add("OUTPUT_CONFIGURATION_INVALID");
            var row = new
            {
                index,
                view_name = native.DM_ViewName(),
                generator_name = native.DM_GeneratorName(),
                output_category = outputCategory,
                document_path = source,
                resolved_source = sourceResolution,
                source_binding = sourceBinding,
                source_binding_valid = sourceBindingCode is null,
                missing_files = missing,
                bom_mode = bomMode,
                bom_batch_mode = bomBatchMode,
                bom_template = bomTemplate,
                bom_template_resolved = bomTemplateResolved,
                bom_template_exists = templateExists,
                native_default_bom = nativeDefaultBom,
                native_csv_bom = nativeCsvBom,
                native_compatibility = compatibility,
                enabled_media = enabledMedia.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                container_bindings = bindings,
                enabled_binding_count = enabledBindingCount,
                bound_binding_count = boundBindingCount,
                all_enabled_bindings_bound = enabledBindingCount == boundBindingCount,
                incompatible_media = incompatibleMedia.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                ui_indicator = new
                {
                    connector_color_semantics = "native compatibility indicator; never waive a red connection without a matching native-state transition",
                    semantic_status_source = "native_compatibility, source_binding.status, container_bindings[].status and codes"
                },
                status = codes.Count == 0 ? "ok" : "error",
                codes = codes.Distinct(StringComparer.Ordinal).ToArray()
            };
            rows.Add(row);
            if (codes.Count > 0)
                editorErrors.Add(row);
            if (enabledMedia.Count > 0 && codes.Count > 0)
                releaseErrors.Add(row);
        }
        var stalePaths = new List<object>();
        for (var index = 0; index < model.GetState_OutputMediumCount(); index++)
        {
            var raw = EDP.IWSM_OutputJobDocumentHelper.GetState_OutputMedium(model, index);
            if (raw is null)
                continue;
            var value = raw.GetState_OutputPath() ?? "";
            if (value.Contains("Free Documents", StringComparison.OrdinalIgnoreCase))
                stalePaths.Add(new
                {
                    medium = raw.GetState_Name(),
                    output_path = value,
                    code = "STALE_OUTPUT_PATH"
                });
        }
        var globalCodes = new List<string>();
        if (!projectMember)
            globalCodes.Add("OUTJOB_NOT_PROJECT_MEMBER");
        if (!projectBindingValid)
            globalCodes.Add("OUTJOB_PROJECT_BINDING_MISMATCH");
        var result = new
        {
            schema = "org.etch.outjob-validation",
            version = "1.0.0",
            path,
            outjob_sha256 = FileSha256(path),
            project_path = project.DM_ProjectFullPath(),
            project_member = projectMember,
            model_project_paths = modelProjectPaths,
            project_binding_valid = projectBindingValid,
            global_codes = globalCodes,
            project_pcb_documents = pcbDocuments,
            release_ready = releaseErrors.Count == 0 && globalCodes.Count == 0,
            editor_clean = editorErrors.Count == 0 && stalePaths.Count == 0 && globalCodes.Count == 0,
            error_count = editorErrors.Count + globalCodes.Count,
            release_error_count = releaseErrors.Count + globalCodes.Count,
            stale_output_paths = stalePaths,
            ui_indicator_policy = new
            {
                connector_color_semantics = "native compatibility indicator",
                red_connection_requires_investigation = true,
                authoritative_fields = new[] { "project_binding_valid", "outputs[].native_compatibility", "outputs[].codes", "outputs[].source_binding.status", "outputs[].container_bindings[].status", "outputs[].missing_files" }
            },
            outputs = rows,
            authority = "typed project membership and IWSM_OutputJob.ProjectPath binding, exact source-token resolution and project membership, native IWSM_Outputer preprocessing, IsMissingFiles, per-medium CanEnableForOutputMedium and persisted output paths"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal static object CompatibilityProbe(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "outjob.compatibility_probe params", "project_path", "path", "artifact_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", path);
        _ = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", path) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", path);
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        var model = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, path) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", path);
        var media = Enumerable.Range(0, model.GetState_OutputMediumCount()).Select(index => EDP.IWSM_OutputJobDocumentHelper.GetState_OutputMedium(model, index)).Where(value => value is not null).Select(value => (WS_Interfaces.IWSM_OutputMedium)(object)value!).ToArray();
        var rows = new List<object>();
        for (var index = 0; index < model.GetState_OutputerCount(); index++)
        {
            var raw = EDP.IWSM_OutputJobDocumentHelper.GetState_Outputer(model, index);
            if (raw is null)
                continue;
            var native = (WS_Interfaces.IWSM_Outputer)(object)raw;
            var pageOptions = ReadPageOptions(native);
            rows.Add(new
            {
                index,
                view_name = native.DM_ViewName(),
                generator_name = native.DM_GeneratorName(),
                document_path = native.DM_GetDocumentPath(),
                raw_document_path = native.DM_GetRawDocumentPath(),
                default_document_string = native.GetDefaultDocumentString(),
                document_kind = native.DM_GetDocumentKind(),
                missing_files = native.IsMissingFiles(),
                native = ProbeCompatibility(native, pageOptions),
                media = media.Select(value => new { name = ((EDP.IOutputMedium)(object)value).GetState_Name(), enabled = native.GetEnabledForOutputMedium(((EDP.IOutputMedium)(object)value).GetState_Name()), can_enable = native.CanEnableForOutputMedium(value), page_compatible = pageOptions is null || pageOptions.paper_kind_supported, output_path = value.OutputPathForConfiguration(native) }).ToArray()
            });
        }
        var projectDocuments = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).Where(value => value is not null).Select(value => new { path = value!.DM_FullPath(), kind = value.DM_DocumentKind(), exists = File.Exists(value.DM_FullPath()), physical = value.DM_IsPhysicalDocument(), virtual_document = value.DM_IsVirtualDocument(), loaded = value.DM_DocumentIsLoaded() }).ToArray();
        var bomKinds = new[] { "BOM", "BomDoc", "ActiveBOM", "BOM Document", "BOMDOCUMENT" }.Select(kind => { string? extension = null; string? caption = null; string? error = null; try { extension = client.GetDefaultExtensionForDocumentKind(kind); caption = client.GetDocumentCaptionFromDocumentKind(kind); } catch (Exception value) { error = value.GetBaseException().Message; } return new { kind, extension, caption, error }; }).ToArray();
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.outjob-native-compatibility-probe",
            version = "0.1.0",
            path,
            outjob_sha256 = FileSha256(path),
            project_path = project.DM_ProjectFullPath(),
            project_documents = projectDocuments,
            missing_project_documents = projectDocuments.Where(value => !value.exists).ToArray(),
            active_bom_documents = projectDocuments.Where(value => value.path.EndsWith(".BomDoc", StringComparison.OrdinalIgnoreCase)).ToArray(),
            bom_document_kinds = bomKinds,
            outputs = rows,
            authority = "typed IProject logical-document inventory, IClient document-kind registry, IWSM_Outputer source discovery, project-source support and IWSM_OutputMedium compatibility; no output generation and no pixel inference"
        });
    }

    private sealed record PageOptionsSnapshot(string paper_kind, bool paper_kind_supported, string? canonical_paper_kind, int paper_width, int paper_length, string orientation, string print_kind, double print_scale, string print_scale_mode);

    private static PageOptionsSnapshot? ReadPageOptions(WS_Interfaces.IWSM_Outputer native)
    {
        if (native.PageOptions() is not { } options)
            return null;
        var page = options.GetOptions();
        var authored = page.PaperKind ?? "";
        var canonical = Enum.GetNames<System.Drawing.Printing.PaperKind>().SingleOrDefault(value => string.Equals(value, authored, StringComparison.OrdinalIgnoreCase));
        return new(authored, canonical is not null, canonical, page.PaperWidth, page.PaperLength, page.Orientation.ToString(), page.PrintKind.ToString(), page.PrintScale, page.PrintScaleMode.ToString());
    }

    private static object ProbeCompatibility(WS_Interfaces.IWSM_Outputer native, PageOptionsSnapshot? pageOptions)
    {
        var first = native.GetFirstValidDocument();
        var generator = native.GetCurrentOutputGenerator();
        return new
        {
            supports_project_as_data_source = native.SupportsProjectAsDataSource(),
            project_configuration = native.ProjectConfiguration(),
            first_valid_document_returned = first is not null,
            first_valid_document_runtime_type = first?.GetType().FullName,
            current_output_generator_returned = generator is not null,
            current_output_generator_runtime_type = generator?.GetType().FullName,
            page_options = pageOptions,
            authority = "side-effect-free typed IWSM_Outputer source and page-options readback; no preprocessing, generation or pixel inference"
        };
    }

    internal static object CreateActiveBom(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "outjob.activebom.create params", "project_path", "bom_path", "expected_project_sha256");
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        var target = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "bom_path"));
        if (!target.EndsWith(".BomDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "BOMDOC_EXTENSION_REQUIRED", target);
        if (File.Exists(target))
            throw new ApiException(409, "BOMDOC_ALREADY_EXISTS", target);
        var before = FileSha256(projectPath);
        var expected = RequiredString(parameters, "expected_project_sha256");
        if (!Etch.ProviderData.FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", projectPath, new
            {
                expected,
                actual = before
            });
        var backup = projectPath + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".activebom.bak";
        { File.Copy(projectPath, backup, false); Etch.ProviderData.RestartRollbackCore.Track(projectPath, backup); }
        DXP.IServerDocument? created = null;
        var phase = "start";
        var serverStarts = new List<object>();
        try
        {
            phase = "compile-project";
            if (project.DM_NeedsCompile() && !WorkspaceActions.CompileLeased(project, client))
                throw new ApiException(422, "PROJECT_COMPILE_FAILED", projectPath);
            phase = "start-bom-server";
            foreach (var name in new[] { "ActiveBOM", "BOM" })
            {
                try
                {
                    serverStarts.Add(new
                    {
                        name,
                        started = client.StartServer(name),
                        error = (string?)null
                    });
                }
                catch (Exception value) { serverStarts.Add(new { name, started = false, error = value.GetBaseException().Message }); }
            }
            phase = "open-new-bom-document";
            // The new BomDoc is this job's own document: lease it so lifecycle reconciliation closes it as job-owned.
            AutomationModule.LeaseDocumentPaths([target]);
            created = IClientHelper.OpenNewDocument(client, "BOM", Path.GetFileName(target), target, false) ?? throw new ApiException(422, "BOMDOC_CREATE_FAILED", target, new
            {
                server_starts = serverStarts
            });
            phase = "save-bom-document";
            created.SetModified(true);
            PcbPreSave.Clear(created);
            if (!created.DoSafeChangeFileNameAndSave(target, ""))
                throw new ApiException(422, "BOMDOC_SAVE_REJECTED", target, new
                {
                    native_filename = created.GetFileName(),
                    server_starts = serverStarts
                });
            if (!File.Exists(target) || new FileInfo(target).Length == 0)
                throw new ApiException(422, "BOMDOC_SAVE_MISSING", target, new
                {
                    native_filename = created.GetFileName()
                });
            phase = "attach-bom-document";
            if (project.DM_IndexOfSourceDocument(target) < 0)
                project.DM_AddSourceDocument(target);
            var projectDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
            projectDocument.SetModified(true);
            PcbPreSave.Clear(projectDocument);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(projectDocument.DoSafeFileSave("")))
                throw new ApiException(422, "PROJECT_SAVE_REJECTED", projectPath);
            phase = "readback";
            var member = project.DM_IndexOfSourceDocument(target) >= 0;
            var logical = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).SingleOrDefault(value => value is not null && string.Equals(value.DM_FullPath(), target, StringComparison.OrdinalIgnoreCase));
            if (!member || logical is null)
                throw new ApiException(422, "BOMDOC_PROJECT_READBACK_MISMATCH", target, new
                {
                    member,
                    logical_document = logical is not null
                });
            return new
            {
                status = "created",
                project_path = projectPath,
                bom_path = target,
                backup,
                input_project_sha256 = before,
                output_project_sha256 = FileSha256(projectPath),
                bom_sha256 = FileSha256(target),
                bytes = new FileInfo(target).Length,
                native_filename = created.GetFileName(),
                document_kind = logical.DM_DocumentKind(),
                physical = logical.DM_IsPhysicalDocument(),
                virtual_document = logical.DM_IsVirtualDocument(),
                server_starts = serverStarts,
                authority = "DXP.IClient.StartServer/OpenNewDocument(BOM), IServerDocument.DoSafeChangeFileNameAndSave and typed IProject attachment/readback"
            };
        }
        catch (Exception error)
        {
            var rollbackVerified = false;   // CLOSEAUDIT7: ROLLBACKVERIFY pattern
            try
            {
                if (created is not null)
                    ForegroundLease.CloseDocument(client, created);
                WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new
                {
                    project_path = projectPath
                }, JsonOptions.Default));
                File.Copy(backup, projectPath, true);
                if (File.Exists(target))
                    File.Delete(target);
                rollbackVerified = Etch.ProviderData.FileSha256.Matches(before, FileSha256(projectPath)) && !File.Exists(target);   // CLOSEAUDIT7
                _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
                {
                    project_path = projectPath
                }, JsonOptions.Default));
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "ActiveBOM creation and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup, target }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT7 */
            throw new ApiException(422, "ACTIVEBOM_CREATE_ROLLED_BACK", "ActiveBOM creation failed; project and filesystem state restored.", new
            {
                backup_cleanup = backupCleanup,
                backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                phase,
                error = error.ToString(),
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                server_starts = serverStarts,
                backup,
                target
            });
        }
    }

    internal static object Attach(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "outjob.attach params", "project_path", "path", "expected_project_sha256");
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", path);
        var before = FileSha256(projectPath);
        var expected = RequiredString(parameters, "expected_project_sha256");
        if (!Etch.ProviderData.FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project changed after inspection.", new
            {
                expected,
                actual = before
            });
        if (project.DM_IndexOfSourceDocument(path) >= 0)
            return new
            {
                status = "unchanged",
                project_path = projectPath,
                path,
                project_sha256 = before,
                authority = "typed IProject source-document membership"
            };
        var backup = projectPath + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
        { File.Copy(projectPath, backup, false); Etch.ProviderData.RestartRollbackCore.Track(projectPath, backup); }
        try
        {
            project.DM_AddSourceDocument(path);
            var server = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
            server.SetModified(true);
            PcbPreSave.Clear(server);
            { server.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            if (project.DM_IndexOfSourceDocument(path) < 0)
                throw new ApiException(422, "OUTJOB_PROJECT_ATTACH_READBACK_MISMATCH", path);
            return new
            {
                status = "attached",
                project_path = projectPath,
                path,
                backup,
                input_project_sha256 = before,
                output_project_sha256 = FileSha256(projectPath),
                authority = "typed IProject.DM_AddSourceDocument, safe-save and immediate native membership readback"
            };
        }
        catch (Exception error) { try { WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default)); File.Copy(backup, projectPath, true); _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default)); } catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "OutJob attach and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); } throw new ApiException(422, "OUTJOB_ATTACH_ROLLED_BACK", "OutJob project attach failed; original project restored.", new { error = error.Message, code = (error as ApiException)?.Code, backup }); }
    }

    private static readonly HashSet<string> AddableDocumentKinds = new(StringComparer.OrdinalIgnoreCase) { ".PcbDoc", ".OutJob", ".SchDoc", ".Harness", ".PcbDwf", ".WirDoc", ".LdrDoc", ".SchLib", ".PcbLib", ".IntLib", ".DbLib", ".SvnDbLib" };
    // A library that is a project member is a "project library" (Components panel, compile and ECO resolve it);
    // installed libraries are a workspace preference and library search paths a project option, both separate.
    private static readonly HashSet<string> LibraryDocumentKinds = new(StringComparer.OrdinalIgnoreCase) { ".SchLib", ".PcbLib", ".IntLib", ".DbLib", ".SvnDbLib" };

    /// <summary>Add existing documents to a project (e.g. the PcbDoc and OutJob a sheet-book-created
    /// board project still lacks) with the same hash guard, safe-save, readback and rollback as outjob.attach.</summary>
    internal static object AddDocuments(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.documents.add params", "project_path", "paths", "expected_project_sha256");
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        var config = ServerConfig.Load();
        if (!parameters.TryGetProperty("paths", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            throw new ApiException(400, "PATHS_REQUIRED", "project.documents.add needs a non-empty paths array.");
        var paths = list.EnumerateArray().Select(value => config.RequireAllowedPath(value.GetString() ?? "")).ToArray();
        // The lifecycle derives declared documents from a fixed extension list; lease the added paths explicitly so
        // a library or harness document Altium opens while attaching it is a job document, not an unexpected one.
        AutomationModule.LeaseDocumentPaths(paths);
        foreach (var path in paths)
        {
            if (!AddableDocumentKinds.Contains(Path.GetExtension(path)))
                throw new ApiException(400, "DOCUMENT_KIND_NOT_ADDABLE", path);
            if (!File.Exists(path))
                throw new ApiException(404, "DOCUMENT_NOT_FOUND", path);
        }
        var before = FileSha256(projectPath);
        var expected = RequiredString(parameters, "expected_project_sha256");
        if (!Etch.ProviderData.FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project changed after inspection.", new
            {
                expected,
                actual = before
            });
        var missing = paths.Where(path => project.DM_IndexOfSourceDocument(path) < 0).ToArray();
        if (missing.Length == 0)
            return new
            {
                status = "unchanged",
                project_path = projectPath,
                paths,
                project_sha256 = before,
                libraries = LibrarySources(project),
                authority = "typed IProject source-document membership"
            };
        var backup = projectPath + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
        { File.Copy(projectPath, backup, false); Etch.ProviderData.RestartRollbackCore.Track(projectPath, backup); }
        try
        {
            foreach (var path in missing)
                project.DM_AddSourceDocument(path);
            var server = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
            server.SetModified(true);
            PcbPreSave.Clear(server);
            { server.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            var unreadable = missing.Where(path => project.DM_IndexOfSourceDocument(path) < 0).ToArray();
            if (unreadable.Length > 0)
                throw new ApiException(422, "PROJECT_DOCUMENT_ADD_READBACK_MISMATCH", "Added documents are not project members after save.", unreadable);
            var after = FileSha256(projectPath);
            // A host restart from here until the job's terminal receipt restores the project from this backup (restart rollback).
            Etch.ProviderData.RestartRollbackCore.Record(projectPath, backup, before, after);
            return new
            {
                status = "added",
                project_path = projectPath,
                added = missing,
                backup,
                input_project_sha256 = before,
                output_project_sha256 = after,
                libraries = LibrarySources(project),
                authority = "typed IProject.DM_AddSourceDocument, safe-save and immediate native membership readback"
            };
        }
        catch (Exception error) { try { WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default)); File.Copy(backup, projectPath, true); _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default)); } catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Project document add and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); } throw new ApiException(422, "PROJECT_DOCUMENT_ADD_ROLLED_BACK", "Adding documents failed; original project restored.", new { error = error.Message, code = (error as ApiException)?.Code, backup }); }
    }

    /// <summary>Where the project's components can come from, as Altium distinguishes them: project member libraries,
    /// the project's library search paths (Project Options) and the workspace's installed libraries.</summary>
    internal static object LibrarySources(IProject project)
    {
        var members = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path) && LibraryDocumentKinds.Contains(Path.GetExtension(path!)))
            .Select(path => new { path, kind = Path.GetExtension(path!).TrimStart('.') }).OrderBy(value => value.path, StringComparer.OrdinalIgnoreCase).ToArray();
        var searchPaths = Enumerable.Range(0, project.DM_SearchPathCount()).Select(index => IProjectHelper.DM_SearchPaths(project, index)).Where(value => value is not null)
            .Select(value => new { path = value!.DM_Path(), absolute_path = value.DM_AbsolutePath(), include_subfolders = value.DM_IncludeSubFolders() }).ToArray();
        string[] installed = [];
        if (DXP.GlobalVars.DXPWorkSpace is { } raw)
        {
            var workspace = (IWorkspace)(object)raw;
            installed = Enumerable.Range(0, workspace.DM_InstalledLibraryCount()).Select(index => IWorkspaceHelper.DM_InstalledLibraries(workspace, index)?.DM_FullPath())
                .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return new
        {
            project_libraries = members,
            search_paths = searchPaths,
            installed_libraries = installed,
            note = "project_libraries are project members (this action adds them); search_paths are a project option; installed_libraries are a workspace preference outside the project"
        };
    }

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "outjob.inspect params", "project_path", "path", "artifact_path");
        _ = WorkspaceActions.ResolveProject(parameters);
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", path) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", path);
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        var model = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, path) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", path);
        var outputers = Enumerable.Range(0, model.GetState_OutputerCount()).Select(i => EDP.IWSM_OutputJobDocumentHelper.GetState_Outputer(model, i)).Where(v => v is not null).Cast<EDP.IOutputer>().ToArray();
        var media = new List<object>();
        for (var i = 0; i < model.GetState_OutputMediumCount(); i++)
        {
            var raw = EDP.IWSM_OutputJobDocumentHelper.GetState_OutputMedium(model, i);
            if (raw is null)
                continue;
            var medium = (WS_Interfaces.IWSM_OutputMedium)(object)raw;
            var name = raw.GetState_Name();
            var enabled = outputers.Where(value => ((WS_Interfaces.IWSM_Outputer)(object)value).GetEnabledForOutputMedium(name)).Select(value => { var native = (WS_Interfaces.IWSM_Outputer)(object)value; return new { view_name = native.DM_ViewName(), generator_name = native.DM_GeneratorName(), document_path = native.DM_GetDocumentPath(), supports_variants = native.DM_SupportsVariants(), variant = native.GetConfigurationLevelVariant(), print_order = native.GetPrintOrderForOutputMedium(name) }; }).OrderBy(value => value.print_order).ThenBy(value => value.view_name, StringComparer.Ordinal).ToArray();
            var group = medium.OutputGroup();
            var settings = medium.Settings();
            media.Add(new
            {
                name,
                kind = DeclaredMediumKind(path, name),
                output_path = raw.GetState_OutputPath(),
                output_base_path = DeclaredOutputBasePath(path, name) ?? settings?.GetState_OutputBasePath(),
                open_output = settings?.GetOpenOutput(),
                targeted = string.Equals(group?.GetTargetOutputMediumName(), name, StringComparison.OrdinalIgnoreCase),
                enabled_outputs = enabled
            });
        }
        var result = new
        {
            schema = "org.etch.outjob-native-state",
            version = "1.0.0",
            path,
            sha256 = FileSha256(path),
            modified = document.GetModified(),
            target_output_medium = DeclaredTargetMedium(path),
            media = media.OrderBy(value => JsonSerializer.Serialize(value, JsonOptions.Default), StringComparer.Ordinal).ToArray(),
            authority = "AD26 typed IWSM_OutputJobDocument, IWSM_OutputMedium and IWSM_Outputer state"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    /// <summary>The full output folder of a container: null when not requested, "" to clear it, a relative folder
    /// resolved against the project folder (never Altium's working directory), always inside the allowed roots.</summary>
    internal static string? ResolveOutputBasePath(IProject project, string? requested)
    {
        if (requested is null || requested.Length == 0) return requested;
        var folder = Path.GetDirectoryName(project.DM_ProjectFullPath()) ?? throw new ApiException(422, "PROJECT_FOLDER_UNAVAILABLE", project.DM_ProjectFullPath());
        string resolved;
        try { resolved = Etch.ProviderData.OutputFolderCore.ResolveBase(folder, requested); }
        catch (Etch.ProviderData.ApprovalInputException error) { throw new ApiException(error.Status, error.Code, error.Message, (object?)error.Details); }
        return ServerConfig.Load().RequireAllowedPath(resolved);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "outjob.apply params", "fault_after", "project_path", "path", "expected_sha256", "target_medium", "output_path", "outputs");
        var faultAfter = JsonFields.String(parameters, "fault_after");   // CLOSEAUDIT4C: test-only rollback canary, fails right after the save
        if (faultAfter is not (null or "save"))
            throw new ApiException(400, "INVALID_FIELD_VALUE", "fault_after (test-only) accepts only \"save\".", new { field = "fault_after", value = faultAfter });
        var project = WorkspaceActions.ResolveProject(parameters);
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", path);
        var before = FileSha256(path);
        var expected = RequiredString(parameters, "expected_sha256");
        if (!Etch.ProviderData.FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "OutJob changed after inspection.", new
            {
                expected,
                actual = before
            });
        var targetName = RequiredString(parameters, "target_medium");
        if (!parameters.TryGetProperty("outputs", out var outputSpecs) || outputSpecs.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "OUTPUTS_REQUIRED", "outputs must be an array.");
        var specs = outputSpecs.EnumerateArray().Select(v => v.Clone()).ToArray();
        foreach (var spec in specs)
        {
            JsonFields.Only(spec, "outjob output", "view_name", "enabled", "variant_name", "print_order", "source_token", "page_options");
            RequiredString(spec, "view_name");
            if (spec.TryGetProperty("enabled", out _))
                JsonFields.Bool(spec, "enabled", true);
            if (spec.TryGetProperty("print_order", out _) && JsonFields.Int(spec, "print_order") < 0)
                throw new ApiException(400, "PRINT_ORDER_INVALID", RequiredString(spec, "view_name"));
            if (spec.TryGetProperty("page_options", out var page) && page.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "PAGE_OPTIONS_INVALID", RequiredString(spec, "view_name"));
            if (spec.TryGetProperty("page_options", out page))
                JsonFields.Only(page, "outjob output page_options", "paper_kind", "fit_to_page");
        }
        // A bad output folder (reserved device name, outside the allowed roots) refuses before any backup or write.
        var outputPath = ResolveOutputBasePath(project, JsonFields.String(parameters, "output_path"));
        var backup = path + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path, "OUTPUTJOB");   // CLOSEAUDIT3: a rollback reopens/re-shows an operator-open OutJob
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", path) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", path);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        try
        {
            var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
            var outputDocument = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, path) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", path);
            WS_Interfaces.IWSM_OutputMedium? medium = null;
            EDP.IOutputMedium? documentMedium = null;
            for (var i = 0; i < outputDocument.GetState_OutputMediumCount(); i++)
            {
                var candidate = EDP.IWSM_OutputJobDocumentHelper.GetState_OutputMedium(outputDocument, i);
                if (candidate is not null && candidate.GetState_Name().Equals(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    documentMedium = candidate;
                    medium = (WS_Interfaces.IWSM_OutputMedium)(object)candidate;
                    break;
                }
            }
            if (medium is null)
                throw new ApiException(404, "OUTPUT_MEDIUM_NOT_FOUND", targetName, new
                {
                    available = Enumerable.Range(0, outputDocument.GetState_OutputMediumCount()).Select(i => EDP.IWSM_OutputJobDocumentHelper.GetState_OutputMedium(outputDocument, i)?.GetState_Name()).ToArray()
                });
            var group = medium.OutputGroup() ?? throw new ApiException(422, "OUTPUT_GROUP_MODEL_UNAVAILABLE", targetName);
            group.SetProject((WS_Interfaces.IWSM_Project)(object)project);
            group.SetTargetOutputMediumName(medium.GetState_Name());
            // output_path is the container's output folder (Altium's OutputBasePath, read back by outjob.inspect as
            // output_base_path). A relative folder is relative to the project folder, as in Altium's own OutJobs; the
            // result reports the resolved full path. Writing IWSM_OutputMedium.SetState_OutputPath did not persist.
            // While the medium is release managed (ReleaseManaged{n}=1) Altium saves its default "Project Outputs for
            // ..." folder and drops OutputBasePath; its own OutJobs with a chosen folder have ReleaseManaged{n}=0 and
            // keep a folder under the project relative to it. "" clears the folder and hands it back to Altium.
            if (outputPath is not null)
            {
                var mediumSettings = medium.Settings() ?? throw new ApiException(422, "OUTPUT_MEDIUM_SETTINGS_UNAVAILABLE", targetName);
                mediumSettings.SetState_ReleaseManaged(outputPath.Length == 0);
                mediumSettings.SetState_OutputBasePath(outputPath.Length == 0 ? outputPath
                    : Etch.ProviderData.OutputFolderCore.StoredBase(Path.GetDirectoryName(project.DM_ProjectFullPath()) ?? "", outputPath));
            }
            var all = Enumerable.Range(0, outputDocument.GetState_OutputerCount()).Select(i => EDP.IWSM_OutputJobDocumentHelper.GetState_Outputer(outputDocument, i)).Where(v => v is not null).Cast<EDP.IOutputer>().ToArray();
            var applied = new List<object>();
            foreach (var spec in specs)
            {
                var name = RequiredString(spec, "view_name");
                var raw = all.SingleOrDefault(value => ((WS_Interfaces.IWSM_Outputer)(object)value).DM_ViewName().Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(404, "OUTJOB_OUTPUT_NOT_FOUND", name, new
                {
                    available = all.Select(value => ((WS_Interfaces.IWSM_Outputer)(object)value).DM_ViewName()).ToArray()
                });
                var outputer = (WS_Interfaces.IWSM_Outputer)(object)raw;
                var enabled = JsonFields.Bool(spec, "enabled", true);
                if (enabled)
                {
                    if (!outputer.CanEnableForOutputMedium(medium))
                        throw new ApiException(422, "OUTPUT_CONTAINER_INCOMPATIBLE", name, new
                        {
                            medium = targetName
                        });
                    outputer.EnableForOutputMedium(targetName);
                }
                else
                    outputer.DisableForOutputMedium(targetName);
                if (spec.TryGetProperty("source_token", out _))
                {
                    var requestedSource = JsonFields.String(spec, "source_token") ?? "";
                    outputer.SetDocumentPath(requestedSource);
                    if (!string.Equals(outputer.GetDocumentPath() ?? "", requestedSource, StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(422, "OUTPUT_SOURCE_READBACK_MISMATCH", name, new
                        {
                            requested = requestedSource,
                            actual = outputer.GetDocumentPath()
                        });
                }
                if (spec.TryGetProperty("page_options", out var requestedPage))
                {
                    var options = outputer.PageOptions() ?? throw new ApiException(422, "OUTPUT_PAGE_OPTIONS_UNAVAILABLE", name);
                    var updated = options.GetOptions();
                    if (JsonFields.String(requestedPage, "paper_kind") is { } requestedPaper)
                    {
                        if (!Enum.TryParse<System.Drawing.Printing.PaperKind>(requestedPaper, true, out var valid))
                            throw new ApiException(400, "PAPER_KIND_INVALID", requestedPaper, new
                            {
                                supported = Enum.GetNames<System.Drawing.Printing.PaperKind>()
                            });
                        updated.PaperKind = valid.ToString();
                    }
                    if (requestedPage.TryGetProperty("fit_to_page", out _) && JsonFields.Bool(requestedPage, "fit_to_page", false))
                        updated.PrintScaleMode = AltiumEnum.Value<RT_Outputs.TPrintScaleMode>("ePrintExtents");
                    options.SetOptions(updated);
                    outputer.DM_SetPrintMode(true);
                    outputer.SetPageDefaultsIfNecessary();
                }
                if (spec.TryGetProperty("variant_name", out _))
                {
                    var variant = JsonFields.String(spec, "variant_name");
                    if (string.IsNullOrWhiteSpace(variant))
                        outputer.DM_ClearConfigurationLevelVariant();
                    else if (outputer.DM_SupportsVariants())
                        outputer.DM_SetConfigurationLevelVariant(variant);
                    else
                        throw new ApiException(422, "OUTPUT_VARIANT_UNSUPPORTED", name);
                }
                if (spec.TryGetProperty("print_order", out _))
                    outputer.SetPrintOrderForOutputMedium(targetName, JsonFields.Int(spec, "print_order"));
                applied.Add(new
                {
                    view_name = name,
                    enabled,
                    document_path = outputer.DM_GetDocumentPath(),
                    variant = outputer.GetConfigurationLevelVariant(),
                    print_order = outputer.GetPrintOrderForOutputMedium(targetName)
                });
            }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            if (faultAfter == "save") throw new ApiException(500, "OUTJOB_APPLY_FORCED_FAULT", "Test-only fault after the save (fault_after=save); the job rolls back.");
            ForegroundLease.CloseDocument(client, document);
            var reopened = IClientHelper.OpenDocument(client, "OUTPUTJOB", path) ?? throw new ApiException(422, "OUTJOB_REOPEN_FAILED", path);
            var declared = DeclaredMedia(path);
            if (!declared.Contains(targetName, StringComparer.OrdinalIgnoreCase) || !string.Equals(DeclaredTargetMedium(path), targetName, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "OUTJOB_READBACK_MISMATCH", targetName);
            var persistedDocument = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, path) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", path);
            var persistedMedium = Enumerable.Range(0, persistedDocument.GetState_OutputMediumCount()).Select(index => EDP.IWSM_OutputJobDocumentHelper.GetState_OutputMedium(persistedDocument, index)).SingleOrDefault(value => value is not null && value.GetState_Name().Equals(targetName, StringComparison.OrdinalIgnoreCase));
            var boundProjectPath = persistedMedium is null ? "" : ((WS_Interfaces.IWSM_OutputMedium)(object)persistedMedium).OutputGroup()?.ProjectPath() ?? "";
            if (outputPath is not null)
            {
                var persistedBase = DeclaredOutputBasePath(path, targetName) ?? (persistedMedium is null ? null : ((WS_Interfaces.IWSM_OutputMedium)(object)persistedMedium).Settings()?.GetState_OutputBasePath());
                // Altium may store a folder under the project folder relative to it; compare the resolved full paths.
                var projectFolder = Path.GetDirectoryName(project.DM_ProjectFullPath()) ?? "";
                var persistedFull = string.IsNullOrEmpty(persistedBase) || Path.IsPathRooted(persistedBase) ? persistedBase : Path.GetFullPath(Path.Combine(projectFolder, persistedBase));
                if (!string.Equals(Etch.ProviderData.OutputFolderCore.NormalizeBase(persistedFull), Etch.ProviderData.OutputFolderCore.NormalizeBase(outputPath), StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(422, "OUTJOB_OUTPUT_PATH_NOT_PERSISTED", "The container's output folder did not read back as written after save/reopen.", new { requested = outputPath, actual = persistedBase });
            }
            if (string.IsNullOrWhiteSpace(boundProjectPath) || !Path.GetFullPath(boundProjectPath).Equals(Path.GetFullPath(project.DM_ProjectFullPath()), StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "OUTJOB_PROJECT_BINDING_WRITE_FAILED", "The native OutJob output group did not retain the requested project binding after save/reopen.", new
                {
                    requested = project.DM_ProjectFullPath(),
                    actual = boundProjectPath
                });
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = before,
                output_sha256 = FileSha256(path),
                project_path = project.DM_ProjectFullPath(),
                project_binding = boundProjectPath,
                target_medium = targetName,
                output_path = outputPath,
                outputs = applied,
                authority = "AD26 typed IWSM_OutputJob project binding plus IWSM_OutputMedium/IWSM_Outputer mutation, safe-save, close/reopen and persisted target-medium readback"
            };
        }
        catch (Exception error) { var reloaded = true; var rollbackVerified = true; /* CLOSEAUDIT5: ROLLBACKVERIFY pattern */ try { var open = IClientHelper.GetDocumentByPath(client, path); if (open is not null) ForegroundLease.CloseDocument(client, open); File.Copy(backup, path, true); reloaded &= priorDoc.ReloadRestored(client); priorDoc.Settle(client); rollbackVerified &= priorDoc.RollbackVerified(client, reloaded); } catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "OutJob apply and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); } var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT6D */ throw new ApiException(422, "OUTJOB_APPLY_ROLLED_BACK", "OutJob apply failed; original restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup }); }
    }

    // Public native readback only. AD26 exports negative plane clearances as positive
    // IPC-2581 copper (dossier 38); stop the entire medium before any generator runs.
    private static void RequireIpc2581PlaneSafety(IClient client, IProject project, WS_Interfaces.IWSM_Outputer[] outputs)
    {
        var ipc = outputs.Where(value => value.DM_GeneratorName().Equals("IPC2581", StringComparison.OrdinalIgnoreCase)
            || value.DM_GeneratorName().Equals("IPC-2581", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (ipc.Length == 0) return;
        // Project-source outputers may span multiple boards. Inspect every logical PCB,
        // plus the resolved source, rather than trusting the first board in the project.
        var paths = Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(value => value is not null && value.DM_FullPath().EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            .Select(value => value!.DM_FullPath()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var output in ipc)
        {
            var source = output.GetFirstValidDocument();
            if (source is null || !source.DM_FullPath().EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) || source.DM_DocumentKind() != "PCB")
                throw new ApiException(422, "IPC2581_PLANE_SAFETY_UNVERIFIED", "IPC-2581 requires an exact resolved native PCB source.", new { output = output.DM_ViewName() });
            paths.Add(source.DM_FullPath());
        }
        if (paths.Count == 0) throw new ApiException(422, "IPC2581_PLANE_SAFETY_UNVERIFIED", "IPC-2581 export requires native PCB layer-stack readback.");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        foreach (var candidate in paths.Order(StringComparer.OrdinalIgnoreCase))
        {
            var path = ServerConfig.Load().RequireAllowedPath(candidate);
            if (!File.Exists(path)) throw new ApiException(422, "IPC2581_PLANE_SAFETY_UNVERIFIED", path);
            AutomationModule.LeaseDocumentPaths([path]);
            var existing = IClientHelper.GetDocumentByPath(client, path);
            var document = existing ?? IClientHelper.OpenDocument(client, "PCB", path)
                ?? throw new ApiException(422, "IPC2581_PLANE_SAFETY_UNVERIFIED", path);
            try
            {
                var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path)
                    ?? throw new ApiException(422, "IPC2581_PLANE_SAFETY_UNVERIFIED", path);
                var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board)
                    ?? throw new ApiException(422, "IPC2581_PLANE_SAFETY_UNVERIFIED", path);
                for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
                {
                    var id = PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
                    if (id >= AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16"))
                        throw new ApiException(422, "IPC2581_NEGATIVE_PLANES_UNSUPPORTED", "Altium IPC-2581 exports negative plane clearances with positive copper polarity. Use Gerber X2 or ODB++ for this board.", new { path, layer_id = (int)id, generator = "IPC2581", evidence = "AD26 minimal solid/divided plane proof" });
                }
            }
            finally { if (existing is null) ForegroundLease.CloseDocument(client, document); }
        }
    }

    internal static object Discover(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "outjob.discover requires an object.");
        JsonFields.Only(parameters, "outjob.discover params", "project_path", "generator_names");
        var project = WorkspaceActions.ResolveProject(parameters);
        var requested = parameters.TryGetProperty("generator_names", out _) ? JsonFields.Strings(parameters, "generator_names") : KnownGenerators;
        if (requested.Length == 0)
            throw new ApiException(400, "GENERATOR_NAMES_REQUIRED", "generator_names cannot be empty when supplied.");
        if (requested.Length != requested.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            throw new ApiException(400, "DUPLICATE_GENERATOR_NAME", "generator_names contains duplicates.");
        var generators = new List<object>();
        foreach (var name in requested)
        {
            var outputer = IProjectHelper.DM_Outputers(project, name);
            generators.Add(outputer is null ? new
            {
                requested_name = name,
                available = false,
                view_name = (string?)null,
                generator_name = (string?)null,
                document_path = (string?)null,
                variant = (string?)null
            }
                : new
                {
                    requested_name = name,
                    available = true,
                    view_name = (string?)outputer.DM_ViewName(),
                    generator_name = (string?)outputer.DM_GeneratorName(),
                    document_path = (string?)outputer.DM_GetDocumentPath(),
                    variant = (string?)outputer.DM_GetState_VariantName()
                });
        }
        var documents = new List<object>();
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(project, index);
            if (document is null)
                continue;
            if (document.DM_FullPath().EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
                documents.Add(new
                {
                    path = document.DM_FullPath(),
                    kind = document.DM_DocumentKind(),
                    loaded = document.DM_DocumentIsLoaded()
                });
        }
        var variants = Enumerable.Range(0, project.DM_ProjectVariantCount()).Select(index => IProjectHelper.DM_ProjectVariants(project, index)?.DM_Description()).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        return new
        {
            project = project.DM_ProjectFullPath(),
            project_variants = variants,
            output_folder_selectors = Enum.GetNames<WS_BasicDeclarations.TOutputFolderSelector>(),
            documents,
            generators,
            authority = "IProject variants/documents and DM_Outputers/IOutputer typed SDK readback"
        };
    }

    internal static object Run(IClient client, JsonElement parameters)
    {
        using var profSpan = Prof.Span("outjob.run");
        JsonFields.Only(parameters, "outjob.run params", "project_path", "path", "output_directory", "output_kind", "output_medium", "overwrite_existing", "open_output", "pdf_page", "variant_name", "strict_outputs");
        // strict_outputs: fail instead of skipping an output whose installed Altium exporter is broken (IPC-2581).
        var strictOutputs = parameters.TryGetProperty("strict_outputs", out _) && JsonFields.Bool(parameters, "strict_outputs", false);
        var skippedOutputs = new List<object>();
        var project = WorkspaceActions.ResolveProject(parameters);
        // Generators open the project's PCB/schematic documents; those are expected, not
        // unexpected views, for lifecycle reconciliation (which still closes them afterwards).
        AutomationModule.LeaseDocumentPaths(Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath()).Where(value => !string.IsNullOrWhiteSpace(value) && File.Exists(value!)).Select(value => value!).ToArray());
        WarmProject.Retain(project);
        var variantName = JsonFields.String(parameters, "variant_name");
        var projectVariants = Enumerable.Range(0, project.DM_ProjectVariantCount()).Select(index => IProjectHelper.DM_ProjectVariants(project, index)?.DM_Description()).Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>().ToArray();
        if (variantName is not null)
        {
            var exact = projectVariants.SingleOrDefault(value => string.Equals(value, variantName, StringComparison.OrdinalIgnoreCase));
            if (exact is null)
                throw new ApiException(404, "PROJECT_VARIANT_NOT_FOUND", "variant_name must exactly match a native project variant.", new
                {
                    requested = variantName,
                    available = projectVariants
                });
            variantName = exact;
        }
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", path);
        var outputDirectory = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "output_directory"));
        var kind = (JsonFields.String(parameters, "output_kind") ?? "folder").ToLowerInvariant();
        if (kind is not ("folder" or "pdf" or "multimedia" or "hard-copy"))
            throw new ApiException(400, "OUTPUT_KIND_INVALID", kind);
        var overwriteExisting = JsonFields.Bool(parameters, "overwrite_existing", true);
        var openOutput = JsonFields.Bool(parameters, "open_output", false);
        var hasPdfPage = parameters.TryGetProperty("pdf_page", out var pdfPage);
        if (hasPdfPage)
        {
            if (kind != "pdf")
                throw new ApiException(400, "PDF_PAGE_KIND_MISMATCH", "pdf_page is valid only for a PDF output container.");
            if (pdfPage.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "PDF_PAGE_INVALID", "pdf_page must be an object.");
            JsonFields.Only(pdfPage, "outjob.run pdf_page", "paper_kind", "fit_to_page");
        }
        var declaredMedia = DeclaredMedia(path);
        var declaredTarget = DeclaredTargetMedium(path);
        var medium = JsonFields.String(parameters, "output_medium") ?? declaredTarget ?? "";
        if (medium.Length == 0)
            throw new ApiException(422, "OUTPUT_MEDIUM_REQUIRED", "The OutJob has no TargetOutputMedium; supply an exact declared output_medium.", new
            {
                path,
                declared_media = declaredMedia
            });
        if (medium.Contains('|') || medium.Contains('\r') || medium.Contains('\n'))
            throw new ApiException(400, "OUTPUT_MEDIUM_INVALID", "output_medium may not contain process delimiters.");
        var declared = declaredMedia.SingleOrDefault(value => string.Equals(value, medium, StringComparison.OrdinalIgnoreCase));
        if (declared is null)
            throw new ApiException(422, "OUTPUT_MEDIUM_NOT_DECLARED", "output_medium must exactly match a container declared by the OutJob.", new
            {
                requested = medium,
                declared_media = declaredMedia
            });
        // Before anything runs (no compile, no generator): a container holding an output that blocked Altium or failed
        // when run live (OutputFamilyCore.NotRunnable: Error-box prints, GOST BOM, Ansys EDB) is refused, never run.
        if (Etch.ProviderData.OutputFamilyCore.BlockedInMedium(File.ReadAllText(path), declared) is { Length: > 0 } blocked)
            throw new ApiException(422, "OUTJOB_OUTPUT_NOT_RUNNABLE", "The container holds an output etch does not run (it blocked Altium or failed when run live; details.outputs[].reason); remove it from the container or run it in Altium by hand.", new
            {
                output_medium = declared,
                outputs = blocked.Select(item => new { index = item.Index, name = item.Name, native_type = item.NativeType, type = item.Type, reason = item.Reason }).ToArray()
            });
        medium = declared;
        var declaredKind = DeclaredMediumKind(path, medium);
        if (declaredKind is null)
            throw new ApiException(422, "OUTPUT_MEDIUM_TYPE_UNKNOWN", "The selected OutJob medium has an unsupported or missing native type.", new
            {
                output_medium = medium
            });
        if (!string.Equals(kind, declaredKind, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "OUTPUT_KIND_MISMATCH", "output_kind must match the selected medium's persisted native type.", new
            {
                requested = kind,
                declared = declaredKind,
                output_medium = medium
            });
        // Created only after every refusal above (kind, medium, not-runnable output), so a refused run leaves no empty folder.
        Directory.CreateDirectory(outputDirectory);
        var profBefore = Prof.Span("outjob.fingerprint_before");
        var before = Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, path => FileFingerprint(path), StringComparer.OrdinalIgnoreCase);
        profBefore.Dispose();
        using (Prof.Span("outjob.compile"))
            if (project.DM_NeedsCompile() && !project.DM_Compile())
                throw new ApiException(422, "PROJECT_COMPILE_FAILED", project.DM_ProjectFullPath());
        var projectDirectory = Path.GetDirectoryName(project.DM_ProjectFullPath())!;
        profBefore = Prof.Span("outjob.fingerprint_project");
        var nativeBefore = Directory.EnumerateFiles(projectDirectory, "*", SearchOption.AllDirectories)
            .ToDictionary(candidate => candidate, candidate => FileFingerprint(candidate), StringComparer.OrdinalIgnoreCase);
        profBefore.Dispose();
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", path) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", path);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "OutJob generation requires saved native state.", new
            {
                path
            });
        var nativeBytesBeforeRun = File.ReadAllBytes(path);
        var nativeHashBeforeRun = FileSha256(path);
        string? configuredOutputPath = null;
        string? targetMediumBeforeRun = null;
        bool? silentFileGeneration = null;
        var configurationCount = 0;
        var expectsBom = false;
        var bomViews = new List<string>();
        var bomReportViews = new List<string>();
        var missingFiles = new List<string>();
        var incompatibleOutputs = new List<string>();
        var pageMismatches = new List<object>();
        var pageSettings = new List<object>();
        var savedPageOptions = new List<WS_Interfaces.IWSM_PageOptions>();
        WS_Interfaces.IWSM_OutputJob? outputJob = null;
        WS_Interfaces.IWSM_OutputMediumSettings? mediumSettings = null;
        string? outputBasePathBeforeRun = null;
        bool? openOutputBeforeRun = null;
        bool? promptOverwriteBeforeRun = null;
        IWSM_OutputJobDocument? outputDocument = null;
        EDP.TOutputJobVariantScope? variantScopeBeforeRun = null;
        string? jobVariantNameBeforeRun = null;
        var savedVariants = new List<(WS_Interfaces.IWSM_Outputer Outputer, string Previous)>();
        var variantOutputs = new List<object>();
        var process = kind == "folder" ? "IWSM_Outputer.DM_Generate_OutputFilesTo" : "IWSM_OutputMedium.Generate";
        var processParameters = kind == "folder" ? "" : "DisableDialog=True|ObjectKind=OutputBatch|ReturnGeneratedDocuments=True";
        var nativeFallbackUsed = false;
        var configurations = Altium.Dxp.Interfaces.DxpImports.GetDotNetHelperFactory().CreateInterfaceListAdapter();
        var configuredOutputs = new List<(EDP.IOutputer Raw, WS_Interfaces.IWSM_Outputer Native)>();
        var nativeResults = new List<object>();
        var phase = "resolve-output-model";
        string? activeOutput = null;
        try
        {
            var workspace = DXP.GlobalVars.DXPWorkSpace is { } rawWorkspace ? (IWorkspace)(object)rawWorkspace : throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is unavailable.");
            outputDocument = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, path) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", path);
            variantScopeBeforeRun = outputDocument.GetState_VariantScope();
            jobVariantNameBeforeRun = outputDocument.GetState_VariantName() ?? "";
            WS_Interfaces.IWSM_OutputMedium? target = null;
            EDP.IOutputMedium? documentMedium = null;
            for (var index = 0; index < outputDocument.GetState_OutputMediumCount(); index++)
            {
                var candidate = EDP.IWSM_OutputJobDocumentHelper.GetState_OutputMedium(outputDocument, index);
                if (candidate is null || !string.Equals(candidate.GetState_Name(), medium, StringComparison.OrdinalIgnoreCase))
                    continue;
                documentMedium = candidate;
                target = (WS_Interfaces.IWSM_OutputMedium)(object)candidate;
                break;
            }
            if (target is null)
                throw new ApiException(422, "OUTPUT_MEDIUM_MODEL_UNAVAILABLE", medium);
            outputJob = target.OutputGroup() ?? throw new ApiException(422, "OUTPUT_GROUP_MODEL_UNAVAILABLE", medium);
            phase = "verify-output-model-project";
            var boundProjectPath = outputJob.ProjectPath();
            if (string.IsNullOrWhiteSpace(boundProjectPath) || !Path.GetFullPath(boundProjectPath).Equals(Path.GetFullPath(project.DM_ProjectFullPath()), StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "OUTJOB_PROJECT_BINDING_MISMATCH", "The native OutJob output group is not bound to the requested project.", new
                {
                    requested = project.DM_ProjectFullPath(),
                    actual = boundProjectPath
                });
            // OutputBatch consumes the live target selection, but that target is
            // an editor preference rather than a restriction on which declared
            // container may be generated.  Capture it before switching so the
            // generation transaction is state-neutral and the authored OutJob
            // remains byte-for-byte identical after the run.
            targetMediumBeforeRun = outputJob.GetTargetOutputMediumName();
            phase = "select-output-medium";
            outputJob.SetTargetOutputMediumName(medium);
            if (!string.Equals(outputJob.GetTargetOutputMediumName(), medium, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "OUTPUT_MEDIUM_READBACK_MISMATCH", medium, new
                {
                    effective = outputJob.GetTargetOutputMediumName()
                });
            configuredOutputPath = target.GetState_OutputPath();
            silentFileGeneration = outputJob.GetSilentFileGeneration();
            phase = "read-medium-settings";
            mediumSettings = target.Settings() ?? throw new ApiException(422, "OUTPUT_MEDIUM_SETTINGS_UNAVAILABLE", medium);
            outputBasePathBeforeRun = mediumSettings.GetState_OutputBasePath();
            openOutputBeforeRun = mediumSettings.GetOpenOutput();
            if (kind != "hard-copy" && !overwriteExisting && Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories).Any(candidate => kind != "pdf" || candidate.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)))
                throw new ApiException(409, "OUTPUT_EXISTS", "The requested output directory already contains files for this container and overwrite_existing is false.", new
                {
                    output_directory = outputDirectory,
                    output_kind = kind
                });
            if (kind == "pdf")
            {
                var pdfSettings = (WS_Interfaces.IWSM_PublishPDFSettings)(object)mediumSettings;
                promptOverwriteBeforeRun = pdfSettings.GetPromptOverwrite();
            }
            configurationCount = EDP.IWSM_OutputJobDocumentHelper.GetState_MediumOutputersCount(outputDocument, documentMedium!);
            for (var index = 0; index < configurationCount; index++)
            {
                var outputer = EDP.IWSM_OutputJobDocumentHelper.GetState_MediumOutputer(outputDocument, documentMedium!, index);
                if (outputer is null)
                    continue;
                var native = (WS_Interfaces.IWSM_Outputer)(object)outputer;
                activeOutput = native.DM_ViewName();
                if (native.DM_GeneratorName().Equals("BOM", StringComparison.OrdinalIgnoreCase) || native.DM_ViewName().Contains("Bill of Materials", StringComparison.OrdinalIgnoreCase))
                {
                    expectsBom = true;
                    bomViews.Add(native.DM_ViewName());
                    // The BOM report (generator "BOM"), not the Simple BOM: its files are "<output name>-<project>.<ext>".
                    if (native.DM_GeneratorName().Equals("BOM", StringComparison.OrdinalIgnoreCase))
                        bomReportViews.Add(native.DM_ViewName());
                }
                phase = "check-output-compatibility";
                // OutputMediumAdapter.Generate converts each list entry with
                // `(entry as EDP.IOutputer)?.ToClass<OutputConfiguration>()`.
                // Supplying the WS_Interfaces projection is ABI-compatible for
                // property access but is not the adapter identity consumed by
                // Generate, and yields an empty/null native configuration.
                configurations.Add(outputer);
                configuredOutputs.Add((outputer, native));
                if (!native.CanEnableForOutputMedium(target))
                    incompatibleOutputs.Add(native.DM_ViewName());
                if (ReadPageOptions(native) is { paper_kind_supported: false } pageMismatch)
                    pageMismatches.Add(new
                    {
                        output = native.DM_ViewName(),
                        generator = native.DM_GeneratorName(),
                        output_medium = medium,
                        page_options = pageMismatch
                    });
                if (variantName is not null)
                {
                    var supported = native.DM_SupportsVariants();
                    if (supported)
                    {
                        phase = "set-output-variant";
                        var previous = native.GetConfigurationLevelVariant() ?? "";
                        savedVariants.Add((native, previous));
                        native.DM_SetConfigurationLevelVariant(variantName);
                        var effective = native.GetConfigurationLevelVariant();
                        if (!string.Equals(effective, variantName, StringComparison.OrdinalIgnoreCase))
                            throw new ApiException(422, "OUTPUT_VARIANT_READBACK_MISMATCH", "Altium did not accept the requested configuration-level variant.", new
                            {
                                output = native.DM_ViewName(),
                                requested = variantName,
                                effective
                            });
                        variantOutputs.Add(new
                        {
                            output = native.DM_ViewName(),
                            supports_variants = true,
                            previous,
                            effective
                        });
                    }
                    else
                        variantOutputs.Add(new
                        {
                            output = native.DM_ViewName(),
                            supports_variants = false,
                            previous = (string?)null,
                            effective = (string?)null
                        });
                }
                if (kind == "pdf")
                {
                    if (IsUnconfiguredPdfBom(path, native.DM_ViewName()))
                    {
                        foreach (var saved in savedPageOptions)
                            saved.RestoreState();
                        throw new ApiException(422, "PDF_BOM_TEMPLATE_REQUIRED", "Altium requires a configured BOM/Excel template before Bill of Materials can be generated through a PDF container.", new
                        {
                            output = native.DM_ViewName(),
                            output_medium = medium
                        });
                    }
                    if (native.PageOptions() is { } options)
                    {
                        phase = "identify-pdf-output";
                        var generatorIdentity = (native.DM_GeneratorName() + " " + native.DM_ViewName());
                        var draftsmanOutput = generatorIdentity.Contains("PCBDrawing", StringComparison.OrdinalIgnoreCase) || generatorIdentity.Contains("Draftsman", StringComparison.OrdinalIgnoreCase);
                        var autoRepair = !hasPdfPage && !draftsmanOutput;
                        if (hasPdfPage || autoRepair)
                        {
                            phase = "save-pdf-page-state";
                            options.SaveState();
                            savedPageOptions.Add(options);
                            phase = "read-pdf-page-options";
                            var updated = options.GetOptions();
                            if (hasPdfPage && JsonFields.String(pdfPage, "paper_kind") is { } requestedPaper)
                            {
                                if (!Enum.TryParse<System.Drawing.Printing.PaperKind>(requestedPaper, true, out var valid))
                                    throw new ApiException(400, "PDF_PAPER_KIND_INVALID", requestedPaper, new
                                    {
                                        supported = Enum.GetNames<System.Drawing.Printing.PaperKind>()
                                    });
                                updated.PaperKind = valid.ToString();
                            }
                            if (autoRepair)
                            {
                                var authored = updated.PaperKind ?? "";
                                var canonical = Enum.GetNames<System.Drawing.Printing.PaperKind>().SingleOrDefault(value => string.Equals(value, authored, StringComparison.OrdinalIgnoreCase) || authored.StartsWith(value + " ", StringComparison.OrdinalIgnoreCase));
                                updated.PaperKind = canonical ?? "A4";
                            }
                            if (autoRepair || (hasPdfPage && pdfPage.TryGetProperty("fit_to_page", out _) && JsonFields.Bool(pdfPage, "fit_to_page", false)))
                                updated.PrintScaleMode = AltiumEnum.Value<RT_Outputs.TPrintScaleMode>("ePrintExtents");
                            phase = "set-pdf-page-options";
                            options.SetOptions(updated);
                            phase = "enable-pdf-print-mode";
                            native.DM_SetPrintMode(true);
                            phase = "apply-pdf-page-defaults";
                            native.SetPageDefaultsIfNecessary();
                        }
                        phase = "read-pdf-page-options";
                        var page = options.GetOptions();
                        pageSettings.Add(new
                        {
                            output = native.DM_ViewName(),
                            generator = native.DM_GeneratorName(),
                            draftsman_output = draftsmanOutput,
                            temporary_policy = hasPdfPage ? "caller-override" : autoRepair ? "ad26-legacy-print-a4-fit-repair" : "authored-draftsman-page",
                            paper_kind = page.PaperKind.ToString(),
                            paper_width = page.PaperWidth,
                            paper_length = page.PaperLength,
                            orientation = page.Orientation.ToString(),
                            print_kind = page.PrintKind.ToString(),
                            print_scale = page.PrintScale,
                            print_scale_mode = page.PrintScaleMode.ToString()
                        });
                    }
                }
                if (native.IsMissingFiles())
                    missingFiles.Add(native.DM_ShortDescriptorString());
            }
            phase = "check-ipc2581-plane-safety";
            RequireIpc2581PlaneSafety(client, project, configuredOutputs.Select(value => value.Native).ToArray());
            if (configurationCount == 0)
            {
                foreach (var saved in savedPageOptions)
                    saved.RestoreState();
                throw new ApiException(422, "OUTPUT_MEDIUM_EMPTY", "The selected output medium contains no enabled generators.", medium);
            }
            if (incompatibleOutputs.Count > 0)
            {
                foreach (var saved in savedPageOptions)
                    saved.RestoreState();
                throw new ApiException(422, "OUTPUT_CONTAINER_INCOMPATIBLE", "One or more enabled outputs are not supported by the selected Altium output container.", new
                {
                    output_medium = medium,
                    outputs = incompatibleOutputs
                });
            }
            if (pageMismatches.Count > 0)
            {
                foreach (var saved in savedPageOptions)
                    saved.RestoreState();
                throw new ApiException(422, "PAGE_SETUP_CONTAINER_MISMATCH", "One or more enabled outputs use a page format that Altium does not support for the selected output container.", new
                {
                    output_medium = medium,
                    outputs = pageMismatches
                });
            }
            phase = "set-output-base-path";
            if (kind != "hard-copy")
                mediumSettings.SetState_OutputBasePath(outputDirectory);
            phase = "set-open-output";
            mediumSettings.SetOpenOutput(openOutput);
            // Native automation must never block behind the overwrite-confirmation
            // modal. The caller has explicitly selected an allowlisted output root.
            if (kind == "pdf")
                ((WS_Interfaces.IWSM_PublishPDFSettings)(object)mediumSettings).SetPromptOverwrite(false);
            // Persist the temporary transaction because some generators re-read their
            // settings while the native medium executes. Authored state is restored below.
            phase = "persist-temporary-output-transaction";
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            phase = "dispatch-native-output-batch";
            AutomationModule.ReportActivity("outjob.native-dispatch", $"Generating {medium}", 0, configurationCount, new
            {
                native_api = "WS_Interfaces.IWSM_OutputMedium.Generate",
                process,
                parameters = processParameters,
                output_medium = medium,
                output_kind = kind
            });
            using (var watchdog = NativeOutputWatchdog.Start(projectDirectory, outputDirectory, kind, medium, nativeBefore))
            {
                // Generated-files containers are deliberately dispatched one
                // native configuration at a time. AD's container method returns
                // only the *last* generator result, which can hide an earlier
                // failure. PDF/print media must remain a single native batch so
                // their ordered page set stays atomic.
                if (kind == "folder")
                {
                    foreach (var configured in configuredOutputs)
                    {
                        activeOutput = configured.Native.DM_ViewName();
                        AutomationModule.ReportActivity("outjob.native-before", activeOutput, 0, 1, new
                        {
                            generator = configured.Native.DM_GeneratorName(),
                            output = activeOutput,
                            native_api = process
                        });
                        bool accepted;
                        try
                        {
                            using (Prof.Span("outjob.generate_output"))
                                accepted = OutputerGeneration.DM_Generate_OutputFilesTo(configured.Native, outputDirectory, new StringBuilder());
                        }
                        catch (Exception failure) when (Etch.ProviderData.OutputerGenerationCore.IsBrokenIpc2581Exporter(configured.Native.DM_GeneratorName(), failure))
                        {
                            // Altium's own IPC-2581 exporter is binary-incompatible with this Altium (it references a
                            // removed API member). Decided from this failure only, so it re-enables itself once the
                            // exporter works. Skip it loudly and finish the rest, unless strict_outputs.
                            var root = failure.GetBaseException();
                            var warning = new
                            {
                                code = Etch.ProviderData.OutputerGenerationCore.Ipc2581ExporterBroken,
                                message = "Altium's installed IPC-2581 exporter cannot run on this Altium build (it calls an API member this build no longer has), so no IPC-2581 file was written. Install a working IPC2581 extension when Altium ships one.",
                                output = activeOutput,
                                generator = configured.Native.DM_GeneratorName(),
                                exception = root.GetType().FullName,
                                missing = root.Message,
                                exporter_module = OutputerGeneration.Ipc2581ExporterModule()
                            };
                            if (strictOutputs)
                                throw new ApiException(422, Etch.ProviderData.OutputerGenerationCore.Ipc2581ExporterBroken, warning.message, new { warning, path, output_medium = medium, prior_results = nativeResults });
                            skippedOutputs.Add(warning);
                            nativeResults.Add(new { output = activeOutput, generator = configured.Native.DM_GeneratorName(), accepted = false, skipped = Etch.ProviderData.OutputerGenerationCore.Ipc2581ExporterBroken });
                            AutomationModule.ReportActivity("outjob.native-skipped", activeOutput, 1, 1, warning);
                            continue;
                        }
                        AutomationModule.ReportActivity("outjob.native-after", activeOutput, 1, 1, new
                        {
                            generator = configured.Native.DM_GeneratorName(),
                            output = activeOutput,
                            native_api = process,
                            accepted
                        });
                        nativeResults.Add(new
                        {
                            output = activeOutput,
                            generator = configured.Native.DM_GeneratorName(),
                            accepted
                        });
                        if (!accepted)
                            throw new ApiException(422, "OUTJOB_NATIVE_GENERATOR_REJECTED", "A native output generator rejected generation.", new
                            {
                                path,
                                output_medium = medium,
                                output_kind = kind,
                                output = activeOutput,
                                generator = configured.Native.DM_GeneratorName(),
                                prior_results = nativeResults
                            });
                    }
                }
                else
                {
                    bool accepted;
                    using (Prof.Span("outjob.generate_medium"))
                        accepted = target.Generate(configurations, processParameters, path, new OutputProgress("outjob.native-before", configurationCount), new OutputProgress("outjob.native-after", configurationCount));
                    nativeResults.Add(new
                    {
                        output = "__container__",
                        generator = kind,
                        accepted,
                        route = "IWSM_OutputMedium.Generate"
                    });
                    if (!accepted)
                    {
                        // Some installed PDF/multimedia medium adapters reject
                        // their typed Generate entry point without adding a
                        // Messages error.  Altium's synchronous OutputBatch
                        // process is its own supported generator dispatcher,
                        // not a click/keystroke path.  It is deliberately a
                        // second route: typed model resolution, compatibility,
                        // page state, variant state and overwrite suppression
                        // have already passed above, and the fresh artifact
                        // gates below remain authoritative.
                        nativeFallbackUsed = true;
                        process = kind switch
                        {
                            "pdf" => "WorkspaceManager:Print",
                            "multimedia" => "WorkspaceManager:Print",
                            "hard-copy" => "WorkspaceManager:Print",
                            _ => throw new ApiException(422, "OUTJOB_NATIVE_GENERATE_REJECTED", "The native output medium rejected generation.", new { path, output_medium = medium, output_kind = kind })
                        };
                        processParameters = kind switch
                        {
                            "pdf" => "Action=PublishToPDF|DisableDialog=True|ObjectKind=OutputBatch",
                            "multimedia" => "Action=PublishMultimedia|DisableDialog=True|ObjectKind=OutputBatch",
                            "hard-copy" => "Action=PrintDocument|DisableDialog=True|ObjectKind=OutputBatch",
                            _ => ""
                        };
                        ForegroundLease.ShowDocument(client, document);
                        AutomationModule.ReportActivity("outjob.native-fallback", $"{medium}: typed Generate rejected; dispatching Altium OutputBatch", 0, configurationCount, new
                        {
                            native_api = "DXP.IProcessLauncher.SendMessage",
                            process,
                            parameters = processParameters
                        });
                        NativeProcessPolicy.Dispatch(client, process, ref processParameters, IClientHelper.GetCurrentView(client));
                        nativeResults.Add(new
                        {
                            output = "__container__",
                            generator = kind,
                            accepted = true,
                            route = "DXP.IProcessLauncher.OutputBatch"
                        });
                    }
                }
            }
            AutomationModule.ReportActivity("outjob.native-finalize", $"Finalizing {medium}", configurationCount, configurationCount);
        }
        catch (Exception error)
        {
            if (error is ApiException)
                throw;
            var root = error.GetBaseException();
            throw new ApiException(422, "OUTJOB_NATIVE_PHASE_FAILED", "Native OutJob preparation or execution failed.", new
            {
                phase,
                output = activeOutput,
                error = error.Message,
                exception = error.GetType().FullName,
                root_error = root.Message,
                root_exception = root.GetType().FullName
            });
        }
        finally
        {
            foreach (var options in savedPageOptions)
                options.RestoreState();
            foreach (var saved in savedVariants)
            {
                if (string.IsNullOrEmpty(saved.Previous))
                    saved.Outputer.DM_ClearConfigurationLevelVariant();
                else
                    saved.Outputer.DM_SetConfigurationLevelVariant(saved.Previous);
            }
            // Setting a configuration-level variant on an outputer also changes
            // the owning OutJob's live variant scope.  Restoring only the
            // outputer value leaves the editor/state mirror dirty even though
            // the OutJob file bytes can remain identical.  Restore the owning
            // document state explicitly before the final safe-save.
            if (outputDocument is not null && variantScopeBeforeRun is not null)
            {
                outputDocument.SetState_VariantScope((int)variantScopeBeforeRun.Value);
                outputDocument.SetState_VariantName(jobVariantNameBeforeRun ?? "");
            }
            if (mediumSettings is not null)
            {
                if (promptOverwriteBeforeRun is not null)
                    ((WS_Interfaces.IWSM_PublishPDFSettings)(object)mediumSettings).SetPromptOverwrite(promptOverwriteBeforeRun.Value);
                if (outputBasePathBeforeRun is not null)
                    mediumSettings.SetState_OutputBasePath(outputBasePathBeforeRun);
                if (openOutputBeforeRun is not null)
                    mediumSettings.SetOpenOutput(openOutputBeforeRun.Value);
            }
            if (outputJob is not null)
            {
                if (silentFileGeneration is not null)
                    outputJob.SetSilentFileGeneration(silentFileGeneration.Value);
                if (targetMediumBeforeRun is not null)
                    outputJob.SetTargetOutputMediumName(targetMediumBeforeRun);
            }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            // The temporary output transaction is intentionally persisted for
            // generators that re-read the OutJob.  A second safe-save after
            // restoring the object model is semantically clean but can still
            // rewrite compound-storage bytes.  Close, restore and reopen the
            // exact authored bytes so a release never invalidates a plan or
            // creates unrelated native churn.
            ForegroundLease.CloseDocument(client, document);
            File.WriteAllBytes(path, nativeBytesBeforeRun);
            if (FileSha256(path) != nativeHashBeforeRun)
                throw new ApiException(500, "OUTJOB_NATIVE_STATE_RESTORE_FAILED", "Variant generation could not restore the exact authored OutJob bytes.", new
                {
                    path,
                    expected = nativeHashBeforeRun,
                    actual = FileSha256(path)
                });
            _ = IClientHelper.OpenDocument(client, "OUTPUTJOB", path) ?? throw new ApiException(500, "OUTJOB_NATIVE_STATE_REOPEN_FAILED", path);
        }
        using var profCollect = Prof.Span("outjob.collect");
        var nativeSources = kind == "hard-copy" ? Array.Empty<string>() : Directory.EnumerateFiles(projectDirectory, "*", SearchOption.AllDirectories)
            .Where(candidate => (!nativeBefore.TryGetValue(candidate, out var prior) || FileFingerprint(candidate) != prior) && IsGeneratedArtifact(kind, candidate))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var source in nativeSources)
        {
            if (Path.GetFullPath(source).StartsWith(Path.GetFullPath(outputDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = kind is "pdf" or "multimedia" ? Path.GetFileName(source) : Path.GetRelativePath(projectDirectory, source);
            var destination = Path.Combine(outputDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, true);
        }
        var files = Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories).Where(path => !before.TryGetValue(path, out var prior) || FileFingerprint(path) != prior).Select(path =>
        {
            var info = new FileInfo(path);
            using var stream = File.OpenRead(path);
            return new
            {
                path,
                bytes = info.Length,
                last_write_utc = info.LastWriteTimeUtc.ToString("O"),
                sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()
            };
        }).ToArray();
        if (kind != "hard-copy" && files.Length == 0)
            throw new ApiException(422, "NO_FRESH_OUTPUTS", "The native OutputBatch process completed without fresh files.", new
            {
                path,
                output_directory = outputDirectory,
                output_medium = medium
            });
        // Gerber's aperture-macro library (<board>-macro.APR_LIB) is empty by design when no
        // aperture macros are used; every other zero-byte artifact still invalidates the run.
        // ODB++ writes empty entity files (a layer's "features" with no objects on it, empty attribute lists) and an empty
        // netlist report when the board has nothing for them; these are part of the format, so a medium that runs
        // Altium's ODB generator accepts zero-byte files inside its odb tree and its *_netlist.rep report.
        var odb = configuredOutputs.Any(value => string.Equals(value.Native.DM_GeneratorName(), "ODB", StringComparison.OrdinalIgnoreCase));
        var emptyByDesign = files.Where(value => value.bytes == 0 && (value.path.EndsWith(".APR_LIB", StringComparison.OrdinalIgnoreCase)
                || (odb && Etch.ProviderData.OutputerGenerationCore.IsOdbEmptyByDesign(Path.GetRelativePath(outputDirectory, value.path)))))
            .Select(value => value.path).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
        var zeroByteFiles = files.Where(value => value.bytes == 0 && !emptyByDesign.Contains(value.path)).Select(value => value.path).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
        if (zeroByteFiles.Length > 0)
            throw new ApiException(422, "ZERO_BYTE_OUTPUT", "Native generation produced one or more zero-byte artifacts. The release is invalid and no artifact may be removed or patched after generation.", new
            {
                path,
                output_medium = medium,
                files = zeroByteFiles
            });
        // Altium's Status Report.Txt names each file the run generated. A run whose report names a file that is not
        // under the output folder did not produce what it reported (seen live: a footprint comparison reported its
        // html report and wrote none), so it must not succeed (reported_output_missing).
        var statusReport = files.FirstOrDefault(value => Path.GetFileName(value.path).Equals("Status Report.Txt", StringComparison.OrdinalIgnoreCase));
        if (statusReport is not null)
        {
            var missingReported = Etch.ProviderData.ValidationFindingsCore.MissingReportedFiles(File.ReadAllText(statusReport.path),
                Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories).Select(value => Path.GetRelativePath(outputDirectory, value)));
            if (missingReported.Count > 0)
                throw new ApiException(422, "REPORTED_OUTPUT_MISSING", "The native status report names generated files that are not in the output folder.", new
                {
                    reason = "reported_output_missing",
                    path,
                    output_directory = outputDirectory,
                    output_medium = medium,
                    status_report = statusReport.path,
                    missing_files = missingReported
                });
        }
        if (kind == "folder" && expectsBom && !files.Any(value => value.path.Contains(Path.DirectorySeparatorChar + "BOM" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(value.path).Contains("Bill of Materials", StringComparison.OrdinalIgnoreCase)
                // A BOM report writes "<output name>-<project>.<ext>", whatever the output is called.
                || bomViews.Any(view => view.Length > 0 && Path.GetFileName(value.path).StartsWith(view + "-", StringComparison.OrdinalIgnoreCase))))
            throw new ApiException(422, "BOM_OUTPUT_MISSING", "The selected native folder container completed without a fresh BOM artifact.", new
            {
                path,
                output_medium = medium,
                fresh_files = files.Select(value => value.path).ToArray()
            });
        if (kind == "pdf" && !files.Any(value => value.path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && PdfSignature(value.path)))
            throw new ApiException(422, "PDF_OUTPUT_MISSING", "The selected native PDF container completed without a fresh valid PDF.", new
            {
                path,
                output_medium = medium,
                fresh_files = files.Select(value => value.path).ToArray()
            });
        if (kind == "multimedia" && !files.Any(value => new[] { ".mp4", ".avi", ".wmv", ".mov" }.Contains(Path.GetExtension(value.path), StringComparer.OrdinalIgnoreCase)))
            throw new ApiException(422, "MULTIMEDIA_OUTPUT_MISSING", "The selected native multimedia container completed without a fresh media file.", new
            {
                path,
                output_medium = medium
            });
        return new
        {
            status = "succeeded",
            project = project.DM_ProjectFullPath(),
            outjob = path,
            output_kind = kind,
            output_medium = medium,
            variant_name = variantName,
            variant_outputs = variantOutputs,
            configured_output_path = configuredOutputPath,
            effective_output_base_path = kind == "hard-copy" ? null : outputDirectory,
            native_source_files = nativeSources,
            overwrite_existing = overwriteExisting,
            open_output = openOutput,
            target_medium_before_run = targetMediumBeforeRun,
            target_medium_restored = true,
            native_hash_before_run = nativeHashBeforeRun,
            native_hash_after_run = FileSha256(path),
            silent_file_generation = silentFileGeneration,
            configuration_count = configurationCount,
            native_results = nativeResults,
            native_fallback_used = nativeFallbackUsed,
            expects_bom = expectsBom,
            bom_report_outputs = bomReportViews,
            missing_intermediate_warnings = missingFiles,
            skipped_outputs = skippedOutputs,
            warnings = skippedOutputs,
            empty_by_design_files = emptyByDesign,
            incompatible_outputs = incompatibleOutputs,
            page_settings = pageSettings,
            process,
            parameters = processParameters,
            output_directory = outputDirectory,
            files,
            hard_copy_submission = kind == "hard-copy" ? "native output-medium generation returned without an Altium error" : null,
            authority = "exact declared medium/variant with transient target selection and byte-exact restoration, typed container compatibility/page/overwrite preflight, native IWSM output generation first with synchronous Altium OutputBatch fallback only after typed rejection, per-generator folder fail-closed batching, live activity reporting, fresh-artifact collection, required BOM presence and SHA-256 outputs"
        };
    }

    private static string FileFingerprint(string path)
    {
        var info = new FileInfo(path);
        using var stream = File.OpenRead(path);
        return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}:{Convert.ToHexString(SHA256.HashData(stream))}";
    }
    private static string FileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string[] DeclaredMedia(string path) => Regex.Matches(File.ReadAllText(path), @"(?im)^OutputMedium\d+=(?<name>[^\r\n]+)\r?$")
        .Select(match => match.Groups["name"].Value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string? DeclaredTargetMedium(string path) => Regex.Match(File.ReadAllText(path), @"(?im)^TargetOutputMedium=(?<name>[^\r\n]+)\r?$") is { Success: true } match ? match.Groups["name"].Value.Trim() : null;

    /// <summary>The container's output folder as saved in the OutJob file ([PublishSettings] OutputBasePath{n} of the
    /// medium's index). The native IWSM_OutputMediumSettings.GetState_OutputBasePath reads "" on a loaded OutJob even
    /// when the file holds a folder, so the readback and inspect use the saved file.</summary>
    internal static string? DeclaredOutputBasePath(string path, string medium)
    {
        var raw = File.ReadAllText(path);
        foreach (Match match in Regex.Matches(raw, @"(?im)^OutputMedium(?<index>\d+)=(?<name>[^\r\n]+)\r?$"))
        {
            if (!string.Equals(match.Groups["name"].Value.Trim(), medium, StringComparison.OrdinalIgnoreCase))
                continue;
            var value = Regex.Match(raw, $@"(?im)^OutputBasePath{match.Groups["index"].Value}=(?<value>[^\r\n]*)\r?$");
            return value.Success ? value.Groups["value"].Value.Trim() : null;
        }
        return null;
    }

    private static string? DeclaredMediumKind(string path, string medium)
    {
        var raw = File.ReadAllText(path);
        foreach (Match match in Regex.Matches(raw, @"(?im)^OutputMedium(?<index>\d+)=(?<name>[^\r\n]+)\r?$"))
        {
            if (!string.Equals(match.Groups["name"].Value.Trim(), medium, StringComparison.OrdinalIgnoreCase))
                continue;
            var index = match.Groups["index"].Value;
            var type = Regex.Match(raw, $@"(?im)^OutputMedium{index}_Type=(?<type>[^\r\n]+)\r?$").Groups["type"].Value.Trim();
            return type.ToLowerInvariant() switch
            {
                "publish" => "pdf",
                "multimedia" => "multimedia",
                "printer" => "hard-copy",
                "generatedfiles" => "folder",
                "generated files" => "folder",
                _ => null
            };
        }
        return null;
    }

    private static bool PdfSignature(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[5];
        return stream.Read(signature) == signature.Length && signature.SequenceEqual("%PDF-"u8);
    }

    private static bool IsGeneratedArtifact(string kind, string path)
    {
        if (kind == "pdf")
            return path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && PdfSignature(path);
        if (kind == "multimedia")
            return new[] { ".mp4", ".avi", ".wmv", ".mov" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
        var extension = Path.GetExtension(path);
        return !new[] { ".OutJob", ".PrjPcb", ".PcbDoc", ".SchDoc", ".PcbLib", ".SchLib", ".PCBDwf", ".DwfDot", ".PrjPcbStructure", ".bak" }.Contains(extension, StringComparer.OrdinalIgnoreCase)
            && !EtchSidecars.IsInsideBackups(path);
    }

    private sealed class NativeOutputWatchdog : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new(); private readonly Task task;
        private NativeOutputWatchdog(string projectDirectory, string outputDirectory, string kind, string medium, IReadOnlyDictionary<string, string> before)
        {
            var started = DateTimeOffset.UtcNow;
            var lastProgress = started;
            long lastBytes = -1;
            var lastCount = -1;
            task = Task.Run(async () =>
            {
                while (!cancellation.IsCancellationRequested)
                {
                    try
                    {
                        var observed = Directory.EnumerateFiles(projectDirectory, "*", SearchOption.AllDirectories).Concat(Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories)).Distinct(StringComparer.OrdinalIgnoreCase)
                            .Where(candidate => !before.ContainsKey(candidate) && IsPotentialGeneratedArtifact(kind, candidate)).Select(candidate => new FileInfo(candidate)).ToArray();
                        var now = DateTimeOffset.UtcNow;
                        var bytes = observed.Sum(file => file.Length);
                        if (bytes != lastBytes || observed.Length != lastCount)
                        {
                            lastProgress = now;
                            lastBytes = bytes;
                            lastCount = observed.Length;
                        }
                        var quiet = (now - lastProgress).TotalMilliseconds;
                        var state = observed.Length > 0 && quiet >= 120000 ? "possibly-stalled-no-output-growth" : "active";
                        AutomationModule.ReportActivity("outjob.native-running", $"Altium is generating {medium}", null, null, new
                        {
                            native_api = "DXP.IProcessLauncher",
                            state,
                            elapsed_ms = Math.Round((now - started).TotalMilliseconds, 3),
                            no_output_growth_ms = Math.Round(quiet, 3),
                            observed_output_files = observed.Length,
                            observed_output_bytes = bytes,
                            newest_output_utc = observed.Length == 0 ? (DateTime?)null : observed.Max(file => file.LastWriteTimeUtc),
                            restart_safe = false,
                            watchdog = "filesystem observation only; generation and status authority remain native Altium"
                        });
                    }
                    catch (Exception error) { AutomationModule.ReportActivity("outjob.native-running", $"Altium is generating {medium}", null, null, new { native_api = "DXP.IProcessLauncher", elapsed_ms = Math.Round((DateTimeOffset.UtcNow - started).TotalMilliseconds, 3), watchdog_error = error.Message }); }
                    try
                    {
                        await Task.Delay(250, cancellation.Token);
                    }
                    catch (OperationCanceledException) { break; }
                }
            });
        }
        internal static NativeOutputWatchdog Start(string projectDirectory, string outputDirectory, string kind, string medium, IReadOnlyDictionary<string, string> before) => new(projectDirectory, outputDirectory, kind, medium, before);
        public void Dispose()
        {
            cancellation.Cancel();
            try
            {
                task.Wait(1000);
            }
            catch { }
            cancellation.Dispose();
        }
    }

    private static bool IsPotentialGeneratedArtifact(string kind, string path)
    {
        if (kind == "pdf")
            return path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
        if (kind == "multimedia")
            return new[] { ".mp4", ".avi", ".wmv", ".mov" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
        var extension = Path.GetExtension(path);
        return !new[] { ".OutJob", ".PrjPcb", ".PcbDoc", ".SchDoc", ".PcbLib", ".SchLib", ".PCBDwf", ".DwfDot", ".PrjPcbStructure", ".bak" }.Contains(extension, StringComparer.OrdinalIgnoreCase)
            && !EtchSidecars.IsInsideBackups(path);
    }

    private static bool IsUnconfiguredPdfBom(string path, string viewName)
    {
        if (!viewName.Contains("Bill of Materials", StringComparison.OrdinalIgnoreCase) && !viewName.Equals("BOM", StringComparison.OrdinalIgnoreCase))
            return false;
        var raw = File.ReadAllText(path);
        foreach (Match output in Regex.Matches(raw, @"(?im)^OutputName(?<index>\d+)=Bill of Materials\s*$"))
        {
            var index = output.Groups["index"].Value;
            var configurations = Regex.Matches(raw, $@"(?im)^Configuration{index}_Item\d+=(?<record>[^\r\n]*)$").Select(match => match.Groups["record"].Value).ToArray();
            if (configurations.Any(record => Regex.IsMatch(record, @"(?i)(?:^|\|)TemplateFilename=[^|]+")))
                return false;
        }
        return true;
    }

    private static string? RecordField(string record, string name)
    {
        var match = Regex.Match(record, $@"(?i)(?:^|\|){Regex.Escape(name)}=(?<value>[^|]*)");
        return match.Success ? match.Groups["value"].Value : null;
    }

    private sealed class OutputProgress(string phase, int total) : WS_Interfaces.IOutputProgressHandler
    {
        private int _completed;
        public void Invoke(WS_Interfaces.IWSM_Outputer outputer)
        {
            var completed = Interlocked.Increment(ref _completed);
            AutomationModule.ReportActivity(phase, outputer.DM_ViewName(), Math.Min(completed, total), total, new
            {
                generator = outputer.DM_GeneratorName(),
                output = outputer.DM_ViewName()
            });
        }
    }

    private static string ReplaceRecordField(string record, string name, string value)
    {
        var pattern = $@"(?i)(^|\|){Regex.Escape(name)}=[^|]*";
        return Regex.IsMatch(record, pattern) ? Regex.Replace(record, pattern, match => match.Groups[1].Value + name + "=" + value) : record + "|" + name + "=" + value;
    }

    private static string RequiredString(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
}
