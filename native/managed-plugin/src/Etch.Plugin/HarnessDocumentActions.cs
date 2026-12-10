using System.Text.Json;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Harness Design documents: wiring diagrams (*.WirDoc) and layout drawings (*.LdrDoc). Both are document kinds of
/// the schematic server (Advsch.ins EditorWindowKind HarnessWiringDiagram / HarnessLayoutDrawing). Public routes only:
/// Altium's own new-document route (OpenNewDocument + native save-as), typed project membership, and read-only object
/// iteration where the schematic API exposes the document. Wiring diagram content is written by HarnessWiringActions.</summary>
internal static class HarnessDocumentActions
{
    private static readonly Dictionary<string, (string Kind, string Extension)> Kinds = new(StringComparer.Ordinal)
    {
        ["wiring-diagram"] = ("HarnessWiringDiagram", ".WirDoc"),
        ["layout-drawing"] = ("HarnessLayoutDrawing", ".LdrDoc")
    };

    internal static object Create(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "harness.document.create params", "path", "kind", "project_path", "expected_project_sha256");
        var config = ServerConfig.Load();
        var kindName = JsonFields.String(parameters, "kind") ?? throw new ApiException(400, "FIELD_REQUIRED", "kind");
        if (!Kinds.TryGetValue(kindName, out var kind))
            throw new ApiException(400, "HARNESS_DOCUMENT_KIND_INVALID", "kind must be wiring-diagram or layout-drawing.", new { kind = kindName });
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!path.EndsWith(kind.Extension, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "HARNESS_DOCUMENT_EXTENSION_INVALID", $"A {kindName} is a {kind.Extension} file.", new { path });
        // A wiring diagram outside a .PrjHar gets no wire connectivity from Altium (HARNESS-WIRE-ENDPOINTS-NULL).
        HarnessWiringActions.RequireSupportedWiringProject(kindName == "wiring-diagram" ? JsonFields.String(parameters, "project_path") : null, path);
        AutomationModule.LeaseDocumentPaths([path]);
        ProjectScaffoldActions.CreateNativeDocument(client, kind.Kind, "SCH", path);
        object? attached = null;
        if (JsonFields.String(parameters, "project_path") is { } projectPath)
        {
            try
            {
                attached = OutJobActions.AddDocuments(client, JsonSerializer.SerializeToElement(new
                {
                    project_path = projectPath,
                    paths = new[] { path },
                    expected_project_sha256 = JsonFields.String(parameters, "expected_project_sha256")
                }, JsonOptions.Default));
            }
            catch
            {
                // the new document is this call's own; the project was rolled back by AddDocuments. Close through Altium
                // before the delete: a listed-but-missing document poisons native create (HARNESS-STALE-PREVENT).
                _ = ProjectScaffoldActions.DeleteCreatedDocument(client, path);
                throw;
            }
        }
        return new
        {
            status = "created",
            kind = kindName,
            path,
            sha256 = Etch.ProviderData.FileSha256.Hex(path),
            bytes = new FileInfo(path).Length,
            project = attached,
            readback = InspectCore(client, path),
            authority = $"DXP.IClient.OpenNewDocument({kind.Kind}) + IServerDocument.DoSafeChangeFileNameAndSave"
        };
    }

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "harness.document.inspect params", "path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!Kinds.Values.Any(value => path.EndsWith(value.Extension, StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(400, "HARNESS_DOCUMENT_EXTENSION_INVALID", "harness.document.inspect reads *.WirDoc and *.LdrDoc.", new { path });
        AutomationModule.LeaseDocumentPaths([path]);
        return InspectCore(client, path);
    }

    private static object InspectCore(IClient client, string path)
    {
        var kind = Kinds.First(value => path.EndsWith(value.Value.Extension, StringComparison.OrdinalIgnoreCase));
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, kind.Value.Kind, path)
            ?? throw new ApiException(422, "HARNESS_DOCUMENT_OPEN_FAILED", path, new { kind = kind.Value.Kind });
        // Read what the public schematic API exposes about this document kind; null when it is not an ISch_Document.
        var errors = new List<string>();
        SCH.ISch_Document? schematic = null;
        try { schematic = SCH.GlobalVars.SchServer is { } server ? SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) : null; }
        catch (Exception error) { errors.Add("schematic-document: " + error.GetType().Name + ": " + error.Message); }
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (schematic is not null)
        try
        {
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "HARNESS_DOCUMENT_ITERATOR_UNAVAILABLE", path);
            try
            {
                for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    var name = AltiumEnum.NameOf((SCH.TObjectId)item.Internal_GetState_ObjectId()) ?? "object-" + item.Internal_GetState_ObjectId();
                    counts[name] = counts.TryGetValue(name, out var count) ? count + 1 : 1;
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        }
        catch (Exception error) { errors.Add("object-counts: " + error.GetType().Name + ": " + error.Message); }
        object? sheet = null;
        HarnessContent? content = null;
        if (schematic is not null)
        {
            try { sheet = RenderActions.DescribeSchDocSheet(schematic); }
            catch (Exception error) { errors.Add("sheet: " + error.GetType().Name + ": " + error.Message); }
            try { content = HarnessWiringActions.ReadContent(schematic, kind.Value.Kind); }
            catch (Exception error) { errors.Add("content: " + error.GetType().Name + ": " + error.Message); }
        }
        return new
        {
            schema = "org.etch.harness-document",
            version = "1.0.0",
            path,
            kind = kind.Key,
            native_kind = document.GetKind(),
            modified = document.GetModified(),
            sha256 = Etch.ProviderData.FileSha256.Hex(path),
            schematic_api = schematic is not null,
            sheet,
            object_counts = counts,
            object_count = counts.Values.Sum(),
            content,
            read_errors = errors,
            authority = schematic is null ? "IServerDocument only (the schematic API does not expose this document)" : "ISch_Document object iteration (read-only)"
        };
    }
}
