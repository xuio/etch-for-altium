using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using DXP;

namespace Etch.Plugin;

/// <summary>Pad/via libraries (F06), read-only: <c>library.pvlib.inspect</c> lists the templates of a file-based .PvLib
/// (document kind PVLIB, IPCB_PadViaLibraryDocument.PadViaLibrary); <c>pcb.padvia_links.inspect</c> lists the board's
/// pad and via template links (IPCB_PadViaTemplateLink) against the board's own pad/via library. Never installs,
/// uninstalls or edits a library (AddRemoveLibraries opens a dialog; Install/Uninstall persist the global list).</summary>
internal static class PadViaLibraryActions
{
    const int DefaultLimit = 200;

    internal static object PvLibInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.pvlib.inspect params", "path", "artifact_path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "PATH_REQUIRED", "library.pvlib.inspect requires params.path."));
        if (!path.EndsWith(".PvLib", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new ApiException(404, "PVLIB_NOT_FOUND", path);
        AutomationModule.LeaseDocumentPaths([path]);
        var wasOpen = IClientHelper.GetDocumentByPath(client, path) is not null;
        try
        {
            var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PVLIB", path)
                ?? throw new ApiException(422, "PVLIB_OPEN_FAILED", path);
            var guard = ReadOnlyDocumentGuard.Begin(document, path, "library.pvlib.inspect", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
            var library = (document is PCB.IPCB_PadViaLibraryDocument pvlib ? PCB.IPCB_PadViaLibraryDocumentHelper.GetState_PadViaLibrary(pvlib) : null)
                ?? throw new ApiException(422, "PVLIB_DOCUMENT_UNAVAILABLE", "The document did not expose IPCB_PadViaLibraryDocument.PadViaLibrary: " + path);
            var templates = Templates(library);
            var sealedResult = guard.Seal(new
            {
                schema = "org.etch.pvlib",
                version = "1.0.0",
                path,
                sha256 = guard.HashBefore,
                library = new { library_id = PCB.IPCB_PadViaLibraryHelper.GetState_LibraryID(library) ?? "", name = PCB.IPCB_PadViaLibraryHelper.GetState_LibraryName(library) ?? "" },
                count = templates.Count,
                pad_count = templates.Count(row => (string?)row["kind"] == "pad"),
                via_count = templates.Count(row => (string?)row["kind"] == "via"),
                templates = new JsonArray(templates.Select(row => (JsonNode)row).ToArray()),
                closed_after = !wasOpen,
                authority = "AD26 IPCB_PadViaLibraryDocument.PadViaLibrary -> IPCB_PadViaLibrary.Template(i) (IPCB_PadViaTemplate, IPCB_PadTemplate/IPCB_ViaTemplate)"
            });
            return InspectionArtifacts.Complete(parameters, sealedResult);
        }
        finally
        {
            if (!wasOpen)
                Close(client, path);
        }
    }

    internal static object LinksInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.padvia_links.inspect params", "path", "artifact_path", "limit");
        var limit = JsonFields.Int(parameters, "limit", DefaultLimit);
        if (limit is < 0 or > 5000)
            throw new ApiException(400, "LIMIT_INVALID", "limit must be 0..5000.");
        var context = PcbTopologyActions.Open(client, parameters);
        var guard = ReadOnlyDocumentGuard.Begin(context.Document, context.Path, "pcb.padvia_links.inspect", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var board = context.Board;
        var library = PCB.IPCB_BoardHelper.GetState_PadViaLibrary(board);
        var local = library is null ? [] : Enumerable.Range(0, library.GetState_Count())
            .Select(index => PCB.IPCB_PadViaLibraryHelper.GetState_Template(library, index)).Where(value => value is not null).ToArray();
        var byId = new Dictionary<string, PCB.IPCB_PadViaTemplate>(StringComparer.OrdinalIgnoreCase);
        foreach (var template in local)
            byId.TryAdd(template.GetState_TemplateID() ?? "", template);
        var rows = new List<JsonObject>();
        foreach (var via in PcbHoleActions.Vias(board))
            rows.Add(LinkRow("via", PcbHoleActions.ViaAddress(board, via), PCB.IPCB_ViaHelper.GetState_TemplateLink(via), byId));
        foreach (var pad in PcbHoleActions.Pads(board))
            rows.Add(LinkRow("pad", PcbHoleActions.PadAddress(board, pad), PCB.IPCB_PadHelper.GetState_TemplateLink(pad), byId));
        var counts = rows.GroupBy(row => (string)row["status"]!).ToDictionary(group => group.Key, group => group.Count());
        var perTemplate = local.Select(template =>
        {
            var id = template.GetState_TemplateID() ?? "";
            var linked = rows.Where(row => string.Equals((string?)row["template_id"], id, StringComparison.OrdinalIgnoreCase)).ToArray();
            return new
            {
                template_id = id,
                name = template.GetState_TemplateName() ?? "",
                kind = Kind(template),
                revision_id = template.GetState_RevisionID() ?? "",
                library_id = template.GetState_LibraryID() ?? "",
                local_changes = PCB.IPCB_PadViaTemplateHelper.HasLocalChanges(template),
                pad_count = linked.Count(row => (string?)row["object"] == "pad"),
                via_count = linked.Count(row => (string?)row["object"] == "via"),
                out_of_date = linked.Count(row => (string?)row["status"] == "out_of_date")
            };
        }).ToArray();
        var listed = rows.Where(row => (string?)row["status"] != "unlinked").Take(limit).ToArray();
        var sealedResult = guard.Seal(new
        {
            schema = "org.etch.pcb-padvia-links",
            version = "1.0.0",
            path = context.Path,
            sha256 = guard.HashBefore,
            counts = new
            {
                pads = rows.Count(row => (string?)row["object"] == "pad"),
                vias = rows.Count(row => (string?)row["object"] == "via"),
                linked = counts.GetValueOrDefault("linked"),
                unlinked = counts.GetValueOrDefault("unlinked"),
                out_of_date = counts.GetValueOrDefault("out_of_date"),
                missing_template = counts.GetValueOrDefault("missing_template")
            },
            templates = perTemplate,
            links = new JsonArray(listed.Select(row => (JsonNode)row.DeepClone()).ToArray()),
            links_truncated = rows.Count(row => (string?)row["status"] != "unlinked") > listed.Length,
            authority = "AD26 IPCB_Pad/IPCB_Via.TemplateLink (LibraryID, TemplateID, RevisionID) against IPCB_Board.PadViaLibrary templates (RevisionID, HasLocalChanges); out_of_date = revision differs or the board template has local changes"
        });
        return InspectionArtifacts.Complete(parameters, sealedResult);
    }

    static JsonObject LinkRow(string kind, string address, PCB.IPCB_PadViaTemplateLink? link, Dictionary<string, PCB.IPCB_PadViaTemplate> byId)
    {
        var id = link?.GetState_TemplateID() ?? "";
        var revision = link?.GetState_RevisionID() ?? "";
        string status;
        if (id.Length == 0)
            status = "unlinked";
        else if (!byId.TryGetValue(id, out var template))
            status = "missing_template";
        else
            status = !string.Equals(template.GetState_RevisionID() ?? "", revision, StringComparison.OrdinalIgnoreCase) || PCB.IPCB_PadViaTemplateHelper.HasLocalChanges(template) ? "out_of_date" : "linked";
        return new JsonObject
        {
            ["object"] = kind,
            ["address"] = address,
            ["status"] = status,
            ["template_id"] = id,
            ["library_id"] = link?.GetState_LibraryID() ?? "",
            ["revision_id"] = revision
        };
    }

    static List<JsonObject> Templates(PCB.IPCB_PadViaLibrary library) =>
        Enumerable.Range(0, library.GetState_Count())
            .Select(index => PCB.IPCB_PadViaLibraryHelper.GetState_Template(library, index))
            .Where(value => value is not null)
            .Select(TemplateRow).ToList();

    static string Kind(PCB.IPCB_PadViaTemplate template) => AltiumCast.ViaTemplate(template) is not null ? "via" : "pad";

    static JsonObject TemplateRow(PCB.IPCB_PadViaTemplate template)
    {
        var row = new JsonObject
        {
            ["name"] = template.GetState_TemplateName() ?? "",
            ["template_id"] = template.GetState_TemplateID() ?? "",
            ["kind"] = Kind(template),
            ["description"] = template.GetState_TemplateDescription() ?? "",
            ["revision_id"] = template.GetState_RevisionID() ?? "",
            ["library_id"] = template.GetState_LibraryID() ?? "",
            ["internal"] = template.GetState_Internal()
        };
        if (AltiumCast.ViaTemplate(template) is { } via)
        {
            row["hole_nm"] = NativeUnits.CoordToNanometers(via.GetState_HoleSize());
            if (PCB.IPCB_ViaTemplateHelper.GetState_StackData(via, 0) is { } data)
                row["diameter_nm"] = NativeUnits.CoordToNanometers(data.GetState_Diameter());
        }
        else
        {
            var pad = (PCB.IPCB_PadTemplate)(object)template;
            row["hole_nm"] = NativeUnits.CoordToNanometers(pad.GetState_HoleSize());
            row["plated"] = pad.GetState_Plated();
            if (PCB.IPCB_PadTemplateHelper.GetState_StackData(pad, 0) is { } data)
            {
                row["size_x_nm"] = NativeUnits.CoordToNanometers(data.GetState_SizeX());
                row["size_y_nm"] = NativeUnits.CoordToNanometers(data.GetState_SizeY());
            }
        }
        row["template_sha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.ToJsonString()))).ToLowerInvariant();
        return row;
    }

    static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
    }
}
