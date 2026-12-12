using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Hash-bound project scaffolding. Copies trusted templates or, without one, lets Altium create the document
/// (OpenNewDocument + native save-as); native border/title generators stay authoritative.</summary>
internal static class ProjectScaffoldActions
{
    /// <summary>A new, empty document made by Altium itself: the kind's server, OpenNewDocument, then a native save-as
    /// to <paramref name="path"/>. The caller leases the path and closes the document.</summary>
    internal static void CreateNativeDocument(IClient client, string kind, string server, string path)
    {
        if (File.Exists(path))
            throw new ApiException(409, "NATIVE_DOCUMENT_TARGET_EXISTS", path);
        RequireNotCreatedThisProcess(path);
        RequireNoStaleListedDocument(client, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        RecordCreatedDocument(path);
        try { client.StartServer(server); } catch (Exception) { /* already running; OpenNewDocument reports a real failure */ }
        IServerDocument? opened;
        try { opened = IClientHelper.OpenNewDocument(client, kind, Path.GetFileName(path), path, false); }
        catch (ArgumentException error) when (error.Message.Contains("same key", StringComparison.Ordinal))
        {
            // Altium's own open-document list holds a stale entry (HARNESS-DUPKEY); only an instance restart clears it.
            throw new ApiException(409, "ALTIUM_DOCUMENT_LIST_STALE",
                $"Altium's open-document list holds a stale entry, so it cannot create {path}; restart the Altium instance and retry.",
                new { kind, path, native_message = error.Message, exception_type = error.GetType().FullName, hint = "restart the instance (etch --instance-ctl stop, then start)" });
        }
        var created = opened ?? throw new ApiException(422, "NATIVE_DOCUMENT_CREATE_FAILED", path, new { kind });
        created.SetModified(true);
        PcbPreSave.Clear(created);
        if (!created.DoSafeChangeFileNameAndSave(path, ""))
            throw SaveFailed(client, created, "NATIVE_DOCUMENT_SAVE_REJECTED", kind, path);
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw SaveFailed(client, created, "NATIVE_DOCUMENT_SAVE_MISSING", kind, path);
        var open = IClientHelper.GetDocumentByPath(client, path);
        if (open is not null)
            IClientHelper.CloseDocument(client, open);
    }

    /// <summary>The save of a new native document failed: close the new document without saving (it is not left open
    /// in the session) and return the save error, with whether the close happened and why not.</summary>
    private static ApiException SaveFailed(IClient client, IServerDocument created, string code, string kind, string path)
    {
        var nativeFilename = created.GetFileName();
        string? closeNote;
        try { closeNote = CloseDiscarding(client, created); }
        catch (Exception error) { closeNote = "close failed: " + error.GetBaseException().Message; }
        return new ApiException(422, code, path, new { kind, native_filename = nativeFilename, new_document_closed = closeNote is null, close_note = closeNote });
    }

    /// <summary>Closes a document without saving it: clears the modified flag first so Altium raises no save prompt, and
    /// leaves the document open when the flag does not clear (a close would prompt). Null when closed, else why it stayed open.</summary>
    internal static string? CloseDiscarding(IClient client, IServerDocument document)
    {
        document.SetModified(false);
        if (document.GetModified())
            return "modified flag did not clear; a close would prompt to save, so the document stays open";
        IClientHelper.CloseDocument(client, document);
        return null;
    }

    /// <summary>File names of every document in Altium's server-module document lists (read-only walk, no native create).</summary>
    internal static List<string> ListedDocumentPaths(IClient client)
    {
        var paths = new List<string>();
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            for (var documentIndex = 0; module is not null && documentIndex < module.GetDocumentCount(); documentIndex++)
                if (module.GetDocuments(documentIndex)?.GetFileName() is { Length: > 0 } name)
                    paths.Add(name);
        }
        return paths;
    }

    /// <summary>HARNESS-STALE-PREVENT preflight: a listed document whose file is gone would make OpenNewDocument fail
    /// "same key" (and keep failing); refuse before that native call with the same 409 and restart hint.</summary>
    internal static void RequireNoStaleListedDocument(IClient client, string path)
    {
        var stale = Etch.ProviderData.StaleDocumentCore.ListedButMissing(ListedDocumentPaths(client), path, File.Exists);
        if (stale.Length > 0)
            throw new ApiException(409, "ALTIUM_DOCUMENT_LIST_STALE",
                $"Altium still lists {stale.Length} document(s) whose file is missing, so creating {path} would fail; restart the Altium instance and retry.",
                new { path, stale_documents = stale, preflight = true, hint = "restart the instance (etch --instance-ctl stop, then start)" });
    }

    private static readonly long ProcessStartedTicks = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

    /// <summary>HARNESS-RECREATE registry of this Altium process: harness paths etch created natively, one normalised key
    /// per line, under the instance's state root (never the client cache). Keyed by the X2 process id and start time:
    /// a Worker reload keeps it, a new process starts empty.</summary>
    internal static string CreatedDocumentsFile => Path.Combine(InstanceConfiguration.Root, "created-documents", Etch.ProviderData.CreatedDocumentRegistryCore.FileName(Environment.ProcessId, ProcessStartedTicks));

    /// <summary>HARNESS-RECREATE preflight: a harness path already created in this Altium process (and since deleted) makes
    /// OpenNewDocument fail "same key" and poisons every later create; refuse before any native call.</summary>
    internal static void RequireNotCreatedThisProcess(string path)
    {
        if (!Etch.ProviderData.CreatedDocumentRegistryCore.IsHarnessPath(path) || !File.Exists(CreatedDocumentsFile))
            return;
        if (Etch.ProviderData.CreatedDocumentRegistryCore.WasCreated(File.ReadLines(CreatedDocumentsFile), path))
            throw new ApiException(409, "ALTIUM_DOCUMENT_LIST_STALE",
                $"{path} was already created in this Altium process; Altium keeps its key, so creating it again would fail and block every later create. Restart the Altium instance and retry, or use another path.",
                new { path, reason = "path_created_this_session", preflight = true, process_id = Environment.ProcessId, hint = "restart the instance (etch --instance-ctl stop, then start), or create under another path" });
    }

    /// <summary>Records a harness path before its native create (a failed create may still leave Altium's key behind).
    /// Removes the files of earlier processes. A write failure fails the call before any native change.</summary>
    internal static void RecordCreatedDocument(string path)
    {
        if (!Etch.ProviderData.CreatedDocumentRegistryCore.IsHarnessPath(path))
            return;
        var file = CreatedDocumentsFile;
        var folder = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(folder);
        foreach (var obsolete in Etch.ProviderData.CreatedDocumentRegistryCore.Obsolete(Directory.GetFiles(folder).Select(Path.GetFileName), Path.GetFileName(file)))
            try { File.Delete(Path.Combine(folder, obsolete)); } catch (IOException) { /* best effort; a stale file is never read */ }
        File.AppendAllText(file, Etch.ProviderData.CreatedDocumentRegistryCore.Key(path) + Environment.NewLine);
    }

    /// <summary>Deletes a document this call created: closes it through Altium first and keeps the file when Altium still
    /// lists it (a listed-but-missing document poisons native create). False when the file was kept.</summary>
    internal static bool DeleteCreatedDocument(IClient client, string path)
    {
        if (IClientHelper.GetDocumentByPath(client, path) is { } open)
            IClientHelper.CloseDocument(client, open);
        if (Etch.ProviderData.StaleDocumentCore.IsListed(ListedDocumentPaths(client), path))
            return false;
        if (File.Exists(path))
            File.Delete(path);
        return true;
    }

    /// <summary>etch's own template location (C:\Etch\templates): a relative <c>template</c> name resolves here, never
    /// against the Altium process working folder (C:\WINDOWS\system32).</summary>
    internal static string TemplateRoot => EtchPaths.Sub("templates");

    /// <summary>Resolves a template path (scaffold documents and the sheet book's blank SchDoc): a full path stays as
    /// given, a relative name resolves under <see cref="TemplateRoot"/> and may not leave it (rules in
    /// <see cref="Etch.ProviderData.TemplatePathCore"/>). The template root is etch's built-in READ-ONLY template location: a result inside
    /// it is read without being an allowed root; any other result must lie under an allowed root. Callers only read the
    /// result (exists, hash, open to inspect, copy FROM). Null without a template.</summary>
    internal static string? ResolveTemplate(string? value)
    {
        try
        {
            return Etch.ProviderData.TemplatePathCore.Resolve(value, TemplateRoot, candidate =>
            {
                try { _ = ServerConfig.Load().RequireAllowedPath(candidate); return true; }
                catch (ApiException error) when (error.Code == "PATH_NOT_ALLOWED") { return false; }
            })?.Path;
        }
        catch (Etch.ProviderData.TemplatePathCore.Refused refused)
        {
            throw TemplateOutside(value!, refused.Resolved, refused.Message);
        }
    }

    /// <summary>Resolves a scaffold document's <c>template</c> through <see cref="ResolveTemplate(string?)"/>.</summary>
    internal static string? ResolveTemplate(JsonElement document) => ResolveTemplate(JsonFields.String(document, "template"));

    private static ApiException TemplateOutside(string value, string? resolved, string reason) =>
        new ApiException(400, "SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS", $"Template '{value}': {reason}.", new
        {
            template = value,
            resolved,
            template_root = TemplateRoot
        });

    /// <summary>Plan-time template check: resolved, inside the allowed roots and present, so apply never finds out.</summary>
    private static string? PlannedTemplate(JsonElement document)
    {
        var template = ResolveTemplate(document);
        if (template is not null && !File.Exists(template))
            throw new ApiException(404, "SCAFFOLD_TEMPLATE_NOT_FOUND", $"Template not found: {template}", new
            {
                template = JsonFields.String(document, "template"),
                resolved = template,
                template_root = TemplateRoot
            });
        return template;
    }

    /// <summary>A new blank sheet: a copy of the blank SchDoc template, or without one (null) Altium's own new SchDoc
    /// (<see cref="CreateNativeDocument"/>, as project.scaffold does); then the sheet options.</summary>
    internal static void CreateBlankSchDoc(IClient client, string outputPath, string? templatePath, JsonElement documentOptions)
    {
        var output = ServerConfig.Load().RequireAllowedPath(outputPath);
        var template = templatePath is null ? null : ResolveTemplate(templatePath) ?? throw new ApiException(400, "BLANK_SHEET_TEMPLATE_INVALID", "A blank SchDoc template path is required.");
        if (!output.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) || (template is not null && (!template.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) || !File.Exists(template))))
            throw new ApiException(400, "BLANK_SHEET_TEMPLATE_INVALID", template ?? output);
        if (File.Exists(output))
            throw new ApiException(409, "BLANK_SHEET_TARGET_EXISTS", output);
        AutomationModule.LeaseDocumentPaths([output]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        if (template is null)
            CreateNativeDocument(client, "SCH", "SCH", output);
        else
            File.Copy(template, output, false);
        PrepareEmptySheet(client, output, SheetFromPolicy(documentOptions, default));
    }

    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.scaffold.plan params", "destination", "desired", "desired_path", "observed", "policy");
        var desired = Desired(parameters);
        var destination = ServerConfig.Load().RequireAllowedPath(Required(parameters, "destination"));
        var policy = parameters.TryGetProperty("policy", out var policyValue) ? policyValue : default;
        var operations = new List<object>();
        foreach (var document in desired.GetProperty("documents").EnumerateArray())
        {
            var kind = Required(document, "kind").ToLowerInvariant();
            if (kind == "schdoc")
            {
                var options = document.TryGetProperty("document_options", out var opts) ? opts : default;
                operations.Add(new
                {
                    action = "create-sheet",
                    id = Required(document, "id"),
                    file = Required(document, "file"),
                    template = JsonFields.String(document, "template"),
                    template_path = PlannedTemplate(document),
                    sheet = SheetFromPolicy(options, policy)
                });
            }
            else if (kind == "pcbdoc")
            {
                var vertices = RequireBoardVertices(document);
                operations.Add(new
                {
                    action = "create-pcb",
                    id = Required(document, "id"),
                    file = Required(document, "file"),
                    template = JsonFields.String(document, "template"),
                    template_path = PlannedTemplate(document),
                    vertices_nm = vertices
                });
            }
            else if (kind == "outjob")
                operations.Add(new
                {
                    action = "create-outjob",
                    id = Required(document, "id"),
                    file = Required(document, "file"),
                    template = JsonFields.String(document, "template"),
                    template_path = PlannedTemplate(document)
                });
            else
                throw new ApiException(400, "SCAFFOLD_DOCUMENT_KIND_UNSUPPORTED", kind);
        }
        return new
        {
            schema = "org.etch.project-scaffold-plan",
            version = "1.0.0",
            destination,
            desired_hash = DesiredHash(desired),
            operation_count = operations.Count,
            operations,
            summary = new
            {
                empty = false,
                approval_class = "scaffolding",
                allow_apply_on_clean_plan = true
            },
            authority = "host-side scaffold plan; no Altium object-model access"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.scaffold.apply params", "destination", "desired", "desired_path", "expected_desired_hash", "policy");
        var desired = Desired(parameters);
        var expected = JsonFields.String(parameters, "expected_desired_hash");
        if (string.IsNullOrWhiteSpace(expected))
            throw new ApiException(400, "SCAFFOLD_PLAN_HASH_REQUIRED", "Apply requires the host plan desired_hash.");
        var actualDesiredHash = DesiredHash(desired);
        if (!FileSha256.Matches(expected, actualDesiredHash))
            throw new ApiException(409, "SCAFFOLD_PLAN_STALE", "The scaffold desired document no longer matches the host plan.", new
            {
                expected,
                actual = actualDesiredHash
            });
        var destination = ServerConfig.Load().RequireAllowedPath(Required(parameters, "destination"));
        // Every template resolves before anything touches the disk: a bad template is a refusal, never a rollback.
        foreach (var document in desired.GetProperty("documents").EnumerateArray())
            _ = ResolveTemplate(document);
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            throw new ApiException(409, "DESTINATION_NOT_EMPTY", destination);
        Directory.CreateDirectory(destination);
        var policy = parameters.TryGetProperty("policy", out var policyValue) ? policyValue : default;
        var projectName = Required(desired.GetProperty("project"), "name");
        var projectPath = Path.Combine(destination, projectName + ".PrjPcb");
        // ResolveProject opens this newly created document. The lifecycle census
        // cannot infer its path from the request because it is derived from the
        // validated project name and destination, so lease that exact path before
        // the native project loader is invoked.
        AutomationModule.LeaseDocumentPaths([projectPath]);
        var sheets = new List<object>();
        var pcbs = new List<object>();
        var outjobs = new List<object>();
        // CLOSEAUDIT4B: the destination was empty, so every page under it is one the job opens. Captured before the try,
        // the rollback gives each back through Settle (close + the operator's focus), never a bare close.
        var priorDocs = desired.GetProperty("documents").EnumerateArray()
            .Select(document => document.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.String ? file.GetString() : null)
            .Where(file => !string.IsNullOrWhiteSpace(file))
            .Select(file => PcbRuleActions.PriorDocumentState.Capture(client, Path.Combine(destination, file!.Replace('/', Path.DirectorySeparatorChar))))
            .ToList();
        try
        {
            foreach (var document in desired.GetProperty("documents").EnumerateArray())
            {
                var kind = Required(document, "kind").ToLowerInvariant();
                var relative = Required(document, "file");
                if (relative.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                    throw new ApiException(400, "DOCUMENT_PATH_ESCAPE", relative);
                var path = Path.Combine(destination, relative.Replace('/', Path.DirectorySeparatorChar));
                // No template: Altium creates the document (OpenNewDocument + save-as); the steps below are the same.
                var template = ResolveTemplate(document);
                AutomationModule.LeaseDocumentPaths([path]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (template is not null && !File.Exists(template))
                    throw new ApiException(404, "TEMPLATE_NOT_FOUND", template);
                if (kind == "schdoc")
                {
                    if ((template is not null && !template.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase)) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(400, "INVALID_SCHDOC_EXTENSION", relative);
                    if (template is null)
                        CreateNativeDocument(client, "SCH", "SCH", path);
                    else
                        File.Copy(template, path, false);
                    var options = document.TryGetProperty("document_options", out var opts) ? opts : default;
                    var sheet = SheetFromPolicy(options, policy);
                    PrepareEmptySheet(client, path, sheet);
                    sheets.Add(new
                    {
                        id = Required(document, "id"),
                        path,
                        sha256 = HashFile(path),
                        source = template is null ? "altium-new-document" : "template",
                        sheet
                    });
                }
                else if (kind == "pcbdoc")
                {
                    if ((template is not null && !template.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase)) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(400, "INVALID_PCBDOC_EXTENSION", relative);
                    // No template_path key at all without a template (a JSON null is not a path).
                    var initialized = PcbActions.Initialize(client, template is null
                        ? JsonSerializer.SerializeToElement(new { output_path = path, vertices_nm = RequireBoardVertices(document), overwrite = false }, JsonOptions.Default)
                        : JsonSerializer.SerializeToElement(new { output_path = path, template_path = template, vertices_nm = RequireBoardVertices(document), overwrite = false }, JsonOptions.Default));
                    pcbs.Add(new
                    {
                        id = Required(document, "id"),
                        path,
                        sha256 = HashFile(path),
                        source = template is null ? "altium-new-document" : "template",
                        initialized
                    });
                }
                else if (kind == "outjob")
                {
                    if ((template is not null && !template.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase)) || !path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(400, "INVALID_OUTJOB_EXTENSION", relative);
                    if (template is null)
                        CreateNativeDocument(client, "OUTPUTJOB", "WorkspaceManager", path);
                    else
                        File.Copy(template, path, false);
                    outjobs.Add(new
                    {
                        id = Required(document, "id"),
                        path,
                        sha256 = HashFile(path),
                        source = template is null ? "altium-new-document" : "template"
                    });
                }
                else
                    throw new ApiException(400, "SCAFFOLD_DOCUMENT_KIND_UNSUPPORTED", kind);
            }
            WriteProject(projectPath, projectName, desired);
            var loaded = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            EnsureSourceDocuments(loaded, destination, desired);
            foreach (var document in desired.GetProperty("documents").EnumerateArray())
            {
                if (!Required(document, "kind").Equals("schdoc", StringComparison.OrdinalIgnoreCase))
                    continue;
                var path = Path.Combine(destination, Required(document, "file").Replace('/', Path.DirectorySeparatorChar));
                var documentId = Required(document, "id");
                if (document.TryGetProperty("ports", out var ports) && ports.GetArrayLength() > 0)
                    ApplyPorts(client, path, documentId, ports);
                if (document.TryGetProperty("sheet_blocks", out var blocks) && blocks.GetArrayLength() > 0)
                {
                    ApplyBlocks(client, path, documentId, blocks);
                    LabelSameNamedEntries(client, path);
                }
            }
            var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            project.DM_ClearViolations();
            if (!project.DM_Compile())
                throw new ApiException(422, "SCAFFOLD_COMPILE_FAILED", projectPath, new
                {
                    violation_count = project.DM_ViolationCount()
                });
            return new
            {
                status = "applied",
                destination,
                project_path = projectPath,
                project_sha256 = HashFile(projectPath),
                desired_hash = expected,
                compile_success = true,
                // Reported, never changed: a scaffold keeps whatever rule system Altium gave the new project.
                rule_system = PcbRuleSystem.ProjectRuleSystem(project),
                sheets,
                pcbs,
                outjobs,
                approval_class = "scaffolding",
                authority = "trusted SchDoc/PcbDoc/OutJob template copy or Altium OpenNewDocument + save-as; inherited schematic and PCB design content cleared; native sheet format and board shape; typed sheet symbols; native DM_Compile"
            };
        }
        catch (Exception applyError)
        {
            var rollbackVerified = true;
            var reloadedAll = true;   // ROLLBACKSITES2: reported; true only when at least one loaded document was really reloaded
            var loaded = 0;
            try
            {
                foreach (var priorDoc in priorDocs)
                {
                    // A loaded page drops its unsaved state first, so the close raises no save prompt.
                    var isLoaded = IClientHelper.GetDocumentByPath(client, priorDoc.Path) is not null;
                    var reloaded = !isLoaded || priorDoc.ReloadRestored(client);
                    if (isLoaded)
                    {
                        loaded++;
                        reloadedAll &= reloaded;
                    }
                    priorDoc.Settle(client);
                    rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
                }
                if (Directory.Exists(destination))
                    Directory.Delete(destination, true);
            }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Scaffold apply failed and the destination could not be removed.", new
                {
                    destination,
                    apply_error = applyError.Message,
                    rollback_error = rollbackError.Message
                });
            }
            throw new ApiException(422, "SCAFFOLD_APPLY_ROLLED_BACK", "Scaffold apply failed; the destination directory was removed.", new
            {
                destination,
                rollback_verified = rollbackVerified,   // new files only: no backup to clean up
                reloaded = loaded > 0 && reloadedAll,
                reload_reason = loaded > 0 ? null : "no scaffold document was loaded; the created files were deleted",
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details
            });
        }
    }

    private static readonly string[] ParentKinds = ["component", "wire", "bus", "bus-entry", "port", "net-label", "power-port", "junction", "signal-harness", "harness-connector", "blanket", "parameter-set"];
    private static readonly string[] OrphanKinds = ["line", "rectangle", "text", "image", "no-connect", "no_erc"];

    private static void PrepareEmptySheet(IClient client, string path, SheetFormat sheet)
    {
        StripInherited(client, path);
        var document = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        SchematicDocumentActions.ApplySheetFormat(schematic, sheet.Style, sheet.Orientation, sheet.UseCustom, sheet.CustomX, sheet.CustomY);
        document.SetModified(true);
        PcbPreSave.Clear(document);
        if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
            throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);
        var open = IClientHelper.GetDocumentByPath(client, path);
        if (open is not null)
            IClientHelper.CloseDocument(client, open);
        _ = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", path);
        var readback = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(500, "SCHDOC_READBACK_FAILED", path);
        if (readback.GetState_UseCustomSheet() != sheet.UseCustom || SCH.ISch_DocumentHelper.GetState_SheetStyle(readback) != sheet.Style)
            throw new ApiException(422, "SHEET_FORMAT_READBACK_MISMATCH", path, RenderActions.DescribeSchDocSheet(readback));
        var closed = IClientHelper.GetDocumentByPath(client, path);
        if (closed is not null)
            IClientHelper.CloseDocument(client, closed);
    }

    private static void StripInherited(IClient client, string path)
    {
        foreach (var kinds in new[] { ParentKinds, OrphanKinds })
        {
            for (var round = 0; round < 40; round++)
            {
                var inspect = SchematicActions.Inspect(client, JsonSerializer.SerializeToElement(new
                {
                    path,
                    include_primitives = true,
                    page_offset = 0,
                    page_limit = 5000
                }, JsonOptions.Default));
                using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
                var root = document.RootElement;
                var primitives = root.TryGetProperty("primitives", out var list) ? list : root.GetProperty("result").GetProperty("primitives");
                var operations = new List<object>();
                foreach (var primitive in primitives.EnumerateArray())
                {
                    var uniqueId = primitive.TryGetProperty("unique_id", out var id) ? id.GetString() : null;
                    var kind = primitive.TryGetProperty("specific", out var specific) && specific.TryGetProperty("kind", out var kindValue) ? kindValue.GetString() : null;
                    if (string.IsNullOrWhiteSpace(uniqueId) || string.IsNullOrWhiteSpace(kind) || !kinds.Contains(kind, StringComparer.OrdinalIgnoreCase))
                        continue;
                    operations.Add(new
                    {
                        action = "delete",
                        stable_id = uniqueId,
                        kind
                    });
                    if (operations.Count == 40)
                        break;
                }
                if (operations.Count == 0)
                    break;
                SchematicActions.Apply(client, JsonSerializer.SerializeToElement(new
                {
                    path,
                    expected_sha256 = HashFile(path),
                    allow_delete = true,
                    operations
                }, JsonOptions.Default));
            }
        }
    }

    private static void ApplyPorts(IClient client, string path, string documentId, JsonElement ports)
    {
        var operations = new List<object>();
        var index = 0;
        foreach (var port in ports.EnumerateArray())
        {
            index++;
            var at = port.GetProperty("at_nm");
            operations.Add(new
            {
                action = "create",
                stable_id = "SCAF-P-" + documentId + "-" + index.ToString("D2"),
                kind = "port",
                properties = new
                {
                    name = Required(port, "name"),
                    at_internal = new[] { NativeUnits.SnapNanometersToCoord(at[0].GetInt64()), NativeUnits.SnapNanometersToCoord(at[1].GetInt64()) },
                    width_internal = 1000000,
                    height_internal = 1000000,
                    auto_size = true
                }
            });
        }
        SchematicActions.Apply(client, JsonSerializer.SerializeToElement(new
        {
            path,
            expected_sha256 = HashFile(path),
            operations
        }, JsonOptions.Default));
    }

    private static void ApplyBlocks(IClient client, string path, string documentId, JsonElement blocks)
    {
        var instances = new List<object>();
        var index = 0;
        foreach (var block in blocks.EnumerateArray())
        {
            index++;
            var at = block.GetProperty("at_nm");
            var size = block.GetProperty("size_nm");
            var entries = new List<object>();
            var entryIndex = 0;
            foreach (var entry in (block.TryGetProperty("entries", out var list) ? list : default).EnumerateArrayOrEmpty())
            {
                entryIndex++;
                var offset = NativeUnits.SnapToWireGrid(entry.TryGetProperty("offset_nm", out var offsetValue) ? offsetValue.GetInt64() : 2_540_000L * entryIndex);
                var side = JsonFields.String(entry, "side") ?? "left";
                var x = NativeUnits.SnapToWireGrid(at[0].GetInt64() + (side == "right" ? size[0].GetInt64() : 0));
                var y = NativeUnits.SnapToWireGrid(at[1].GetInt64() + offset);
                entries.Add(new
                {
                    stable_id = "SCAF-E-" + documentId + "-" + index.ToString("D2") + "-" + entryIndex.ToString("D2"),
                    name = Required(entry, "name"),
                    side,
                    io_type = IoType(JsonFields.String(entry, "io_type") ?? "unspecified"),
                    at_nm = new[] { x, y }
                });
            }
            instances.Add(new
            {
                stable_id = "SCAF-SYM-" + documentId + "-" + index.ToString("D2"),
                mode = "explicit-instance",
                name = Required(block, "name"),
                file_name = Required(block, "file_name"),
                at_nm = new[] { NativeUnits.SnapToWireGrid(at[0].GetInt64()), NativeUnits.SnapToWireGrid(at[1].GetInt64()) },
                size_nm = new[] { NativeUnits.SnapToWireGrid(size[0].GetInt64()), NativeUnits.SnapToWireGrid(size[1].GetInt64()) },
                entries
            });
        }
        ReusableBlockActions.Apply(client, JsonSerializer.SerializeToElement(new
        {
            path,
            expected_sha256 = HashFile(path),
            instances,
            allow_update = false
        }, JsonOptions.Default));
    }

    internal static void LabelSameNamedEntries(IClient client, string path)
    {
        var byName = NativeEntryHandles(client, path);
        var existing = ExistingPrimitiveIds(client, path);
        var operations = new List<object>();
        var desiredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in byName.OrderBy(value => value.Key, StringComparer.OrdinalIgnoreCase))
        {
            // Sheet entries are hierarchy boundaries. Express same-sheet
            // named connectivity with local net labels rather than reusing
            // sheet ports or drawing an unnecessary spanning wire. Plain
            // interior crossings remain legal; explicit joins are T-style.
            var points = pair.Value
                .OrderBy(value => value.X)
                .ThenBy(value => value.Y)
                .ThenBy(value => value.Side)
                .ToArray();
            for (var index = 0; index < points.Length; index++)
            {
                var suffix = (index + 1).ToString("D2");
                var wireId = "HIER-W-" + pair.Key + "-" + suffix;
                var labelId = "HIER-L-" + pair.Key + "-" + suffix;
                var vertices = StubVertices(points[index]);
                var labelAt = vertices[^1];
                desiredIds.Add(wireId);
                desiredIds.Add(labelId);
                operations.Add(new
                {
                    action = existing.Contains(wireId) ? "update" : "create",
                    stable_id = wireId,
                    kind = "wire",
                    properties = new
                    {
                        vertices_internal = vertices,
                        line_width = 1
                    }
                });
                operations.Add(new
                {
                    action = existing.Contains(labelId) ? "update" : "create",
                    stable_id = labelId,
                    kind = "net-label",
                    properties = new
                    {
                        at_internal = labelAt,
                        text = pair.Key
                    }
                });
            }
        }
        foreach (var stableId in existing.Where(value => value.StartsWith("HIER-W-", StringComparison.OrdinalIgnoreCase) && !desiredIds.Contains(value)))
            operations.Add(new
            {
                action = "delete",
                stable_id = stableId,
                kind = "wire"
            });
        foreach (var stableId in existing.Where(value => value.StartsWith("HIER-L-", StringComparison.OrdinalIgnoreCase) && !desiredIds.Contains(value)))
            operations.Add(new
            {
                action = "delete",
                stable_id = stableId,
                kind = "net-label"
            });
        if (operations.Count == 0)
            return;
        SchematicActions.Apply(client, JsonSerializer.SerializeToElement(new
        {
            path,
            expected_sha256 = HashFile(path),
            allow_delete = true,
            operations
        }, JsonOptions.Default));
    }

    private static Dictionary<string, List<(long X, long Y, int Side)>> NativeEntryHandles(IClient client, string path)
    {
        var document = OpenedModifiedDocuments.Open(client, "SCH", path)
            ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path)
            ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var byName = new Dictionary<string, List<(long X, long Y, int Side)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in SheetChildren(schematic))
        {
            var objectId = root.Internal_GetState_ObjectId();
            if (AltiumEnum.NameOf((SCH.TObjectId)objectId) is not "eSheetSymbol" and not "eReuseSheetSymbol")
                continue;
            var symbol = (SCH.ISch_SheetSymbol)root;
            var location = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)symbol);
            var width = ((SCH.ISch_RectangularGroup)symbol).GetState_XSize();
            foreach (var child in SheetChildren(symbol))
            {
                if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSheetEntry"))
                    continue;
                var entry = (SCH.ISch_SheetEntry)child;
                var name = entry.GetState_Name();
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var side = (int)SCH.ISch_SheetEntryHelper.GetState_Side(entry);
                var x = side == 1 ? location.X + width : location.X;
                var y = location.Y - entry.GetState_DistanceFromTop();
                if (!byName.TryGetValue(name, out var points))
                    byName[name] = points = [];
                points.Add((NativeUnits.SnapToWireGrid(NativeUnits.CoordToNanometers(x)), NativeUnits.SnapToWireGrid(NativeUnits.CoordToNanometers(y)), side));
            }
        }
        _ = document;
        return byName;
    }

    private static SCH.ISch_BasicContainer[] SheetChildren(SCH.ISch_BasicContainer container)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(container)
            ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", container.GetState_UniqueId());
        var rows = new List<SCH.ISch_BasicContainer>();
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                rows.Add(child);
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(container, ref owned);
        }
        return [.. rows];
    }

    private static int[][] StubVertices((long X, long Y, int Side) point)
    {
        var outward = NativeUnits.SnapToWireGrid(point.Side == 1
            ? point.X + 3 * NativeUnits.WireGridNanometers
            : point.X - 3 * NativeUnits.WireGridNanometers);
        return
        [
            [NativeUnits.SnapNanometersToCoord(point.X), NativeUnits.SnapNanometersToCoord(point.Y)],
            [NativeUnits.SnapNanometersToCoord(outward), NativeUnits.SnapNanometersToCoord(point.Y)]
        ];
    }

    private static HashSet<string> ExistingPrimitiveIds(IClient client, string path)
    {
        var inspect = SchematicActions.Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path,
            include_primitives = true,
            page_offset = 0,
            page_limit = 5000
        }, JsonOptions.Default));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
        var root = document.RootElement;
        var primitives = root.TryGetProperty("primitives", out var list) ? list : root.GetProperty("result").GetProperty("primitives");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var primitive in primitives.EnumerateArray())
        {
            var uniqueId = primitive.TryGetProperty("unique_id", out var id) ? id.GetString() : null;
            if (!string.IsNullOrWhiteSpace(uniqueId))
                ids.Add(uniqueId);
        }
        return ids;
    }

    private static void EnsureSourceDocuments(IProject project, string destination, JsonElement desired)
    {
        var added = false;
        foreach (var document in desired.GetProperty("documents").EnumerateArray())
        {
            var path = Path.Combine(destination, Required(document, "file").Replace('/', Path.DirectorySeparatorChar));
            if (project.DM_IndexOfSourceDocument(path) >= 0)
                continue;
            project.DM_AddSourceDocument(path);
            added = true;
        }
        if (!added)
            return;
        var serverDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", project.DM_ProjectFullPath());
        serverDocument.SetModified(true);
        PcbPreSave.Clear(serverDocument);
        { serverDocument.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
    }

    private static void WriteProject(string path, string name, JsonElement desired)
    {
        var builder = new StringBuilder();
        builder.AppendLine("[Design]");
        builder.AppendLine("Version=1.0");
        builder.AppendLine("Hierarchical=1");
        builder.AppendLine("DefaultPcbProtel=1");
        builder.AppendLine("AllowSheetEntryNetNames=1");
        builder.AppendLine("AllowPortNetNames=1");
        var index = 1;
        foreach (var document in desired.GetProperty("documents").EnumerateArray())
        {
            builder.AppendLine("[Document" + index + "]");
            builder.AppendLine("DocumentPath=" + Required(document, "file").Replace('/', '\\'));
            index++;
        }
        File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
    }

    private static SheetFormat SheetFromPolicy(JsonElement options, JsonElement policy)
    {
        var styleName = FirstString(options, "sheet_style") ?? FirstString(policy, "sheet_style") ?? "A4";
        var orientationName = FirstString(options, "orientation") ?? FirstString(options, "sheet_orientation") ?? FirstString(policy, "sheet_orientation") ?? "landscape";
        var useCustom = options.ValueKind == JsonValueKind.Object && JsonFields.Bool(options, "use_custom", styleName.Equals("custom", StringComparison.OrdinalIgnoreCase));
        var customX = useCustom ? NativeUnits.NanometersToCoord(JsonFields.Long(options, "custom_width_nm")) : (int?)null;
        var customY = useCustom ? NativeUnits.NanometersToCoord(JsonFields.Long(options, "custom_height_nm")) : (int?)null;
        return new(SchematicDocumentActions.ParseSheetStyle(styleName), SchematicDocumentActions.ParseOrientation(orientationName), useCustom, customX, customY);
    }

    private static int IoType(string name) => name.Trim().ToLowerInvariant() switch
    {
        "unspecified" or "passive" => 0,
        "output" => 1,
        "input" => 2,
        "bidirectional" => 3,
        _ => throw new ApiException(400, "UNSUPPORTED_IO_TYPE", name)
    };

    // vertices_mm / vertices are client-side keys: the client converts them to vertices_nm only when desired.schema is
    // org.etch.project-scaffold. Say so instead of a bare id when mm keys arrive here unconverted.
    internal static string OutlineRequiredMessage(JsonElement document)
    {
        var id = Required(document, "id");
        var mmKey = new[] { "vertices_mm", "vertices" }.FirstOrDefault(key => document.TryGetProperty(key, out _));
        return mmKey is null
            ? id
            : $"{id}: {mmKey} is not converted to vertices_nm; set desired.schema to \"org.etch.project-scaffold\" (the client converts mm keys then) or pass vertices_nm";
    }

    private static JsonElement RequireBoardVertices(JsonElement document)
    {
        if (!document.TryGetProperty("vertices_nm", out var vertices) || vertices.ValueKind != JsonValueKind.Array || vertices.GetArrayLength() < 4)
            throw new ApiException(400, "PCB_OUTLINE_REQUIRED", OutlineRequiredMessage(document));
        foreach (var point in vertices.EnumerateArray())
            if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2 || point.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out _)))
                throw new ApiException(400, "PCB_OUTLINE_INVALID", Required(document, "id"));
        var first = vertices[0];
        var last = vertices[vertices.GetArrayLength() - 1];
        if (first[0].GetInt64() != last[0].GetInt64() || first[1].GetInt64() != last[1].GetInt64())
            throw new ApiException(400, "PCB_OUTLINE_NOT_CLOSED", Required(document, "id"));
        return vertices.Clone();
    }

    private static string DesiredHash(JsonElement desired)
    {
        var payload = desired.EnumerateObject()
            .Where(property => !property.NameEquals("content_hash"))
            .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
        return "sha256:" + CanonicalJson.Hash(payload);
    }

    private static JsonElement Desired(JsonElement parameters)
    {
        if (parameters.TryGetProperty("desired", out var desired) && desired.ValueKind == JsonValueKind.Object)
            return RequireDesiredShape(desired);
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "desired_path"));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return RequireDesiredShape(document.RootElement.Clone());
    }

    /// <summary>BATCH-FIX12 S3: a desired document without <c>project.name</c> or a <c>documents</c> array (for example
    /// <c>desired: {}</c>) is a caller error (400 SCAFFOLD_DESIRED_INVALID), not a KeyNotFound internal failure.</summary>
    private static JsonElement RequireDesiredShape(JsonElement desired)
    {
        if (desired.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "SCAFFOLD_DESIRED_INVALID", "desired must be a JSON object with project and documents.");
        if (!desired.TryGetProperty("project", out var project) || project.ValueKind != JsonValueKind.Object
            || string.IsNullOrWhiteSpace(JsonFields.String(project, "name")))
            throw new ApiException(400, "SCAFFOLD_DESIRED_INVALID", "desired.project.name is required.");
        if (!desired.TryGetProperty("documents", out var documents) || documents.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "SCAFFOLD_DESIRED_INVALID", "desired.documents must be an array.");
        return desired;
    }

    private static string? FirstString(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return null;
        return JsonFields.String(value, name);
    }

    private static string Required(JsonElement parameters, string name)
    {
        var value = JsonFields.String(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
            throw new ApiException(400, "FIELD_REQUIRED", name);
        return value;
    }

    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private sealed record SheetFormat(SCH.TSheetStyle Style, SCH.TSheetOrientation Orientation, bool UseCustom, int? CustomX, int? CustomY);
}

internal static class JsonElementArrays
{
    internal static IEnumerable<JsonElement> EnumerateArrayOrEmpty(this JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
}
