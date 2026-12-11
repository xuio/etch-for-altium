using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using DXP;
using MBA2 = RT_MBA2.SDK;

namespace Etch.Plugin;

/// <summary><c>multiboard.assembly.export</c>: a STEP or Parasolid file of a MbaDoc, written without a dialog.
/// STEP goes through the object API (<c>IMBA2_SDK_Document.Export3DStep</c>); Parasolid goes through Altium's own menu
/// process <c>MultiBoardAssembly:ExportPart</c> with the target file name. 3D PDF is refused before any process call:
/// Altium writes it only through its 'Export File' save dialog. The MbaDoc is read only: its hash must not change and
/// its modified flag is restored.</summary>
internal static class MbaExportActions
{
    internal const string Action = "multiboard.assembly.export";

    private static readonly Dictionary<string, (string Process, string[] Extensions)> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["step"] = ("ExportToSTEP", [".step", ".stp"]),
        ["parasolid"] = ("ExportToXT", [".x_t"])
    };

    internal static object Export(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, Action + " params", "path", "format", "output_path", "overwrite");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        MultiBoardPreflight.ForDocument("multiboard.assembly.export", path);
        var format = Required(parameters, "format").ToLowerInvariant();
        // Live 26.12: Action=ExportToPDF3D ignores FileName and opens Altium's 'Export File' save dialog (it delegates to
        // Export3D:Export3D_PDF, the process behind the board 3D PDF error box), so refuse before any file or process work.
        if (format == "pdf3d")
            throw new ApiException(422, "MBA_EXPORT_FORMAT_DIALOG_BOUND",
                "Altium writes a 3D PDF of a multi-board assembly only through its 'Export File' save dialog; use format step or parasolid.",
                new { format, supported = Formats.Keys.ToArray() });
        if (!Formats.TryGetValue(format, out var spec))
            throw new ApiException(400, "MBA_EXPORT_FORMAT_UNSUPPORTED", format, new { supported = Formats.Keys.ToArray() });
        var output = config.RequireAllowedPath(Required(parameters, "output_path"));
        if (!spec.Extensions.Any(extension => output.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(400, "MBA_EXPORT_EXTENSION_MISMATCH", output, new { format, extensions = spec.Extensions });
        if (File.Exists(output))
        {
            if (!JsonFields.Bool(parameters, "overwrite", false))
                throw new ApiException(409, "MBA_EXPORT_OUTPUT_EXISTS", output, new { hint = "pass overwrite: true or choose a new output_path" });
            File.Delete(output);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var before = MbaMirrorActions.Hash(path);
        // The lifecycle only treats *_path params with known document extensions as declared, and .MbaDoc is not one:
        // lease it before the open, or reconciliation fails a successful export with UNEXPECTED_DOCUMENT_OPENED (live 26.12).
        AutomationModule.LeaseDocumentPaths([path]);
        var (document, clientDocument) = MbaMirrorActions.Open(client, path);
        var wasModified = clientDocument.GetModified();
        var sdk = (MBA2.IMBA2_SDK_Document)document;
        MbaMirrorActions.WaitLoaded(sdk);
        AutomationModule.ReportActivity("mba.export", $"Exporting {format}");
        var watch = Stopwatch.StartNew();
        string route;
        if (format == "step")
        {
            sdk.Export3DStep(output, "");
            route = "IMBA2_SDK_Document.Export3DStep";
        }
        else
        {
            var processParameters = $"Action={spec.Process}|FileName={output}";
            NativeProcessPolicy.Dispatch(client, "MultiBoardAssembly:ExportPart", ref processParameters, IClientHelper.GetCurrentView(client));
            route = $"MultiBoardAssembly:ExportPart Action={spec.Process}|FileName";
        }
        var seconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
        if (!wasModified && clientDocument.GetModified())
            clientDocument.SetModified(false);
        var after = MbaMirrorActions.Hash(path);
        if (!string.Equals(before, after, StringComparison.Ordinal))
            throw new ApiException(500, "MBA_EXPORT_MUTATED_FILE", path, new { before, after });
        if (!File.Exists(output) || new FileInfo(output).Length == 0)
            throw new ApiException(422, "MBA_EXPORT_MISSING", "The native export wrote no file at output_path.", new { output, route, seconds });
        return new
        {
            status = "exported",
            format,
            path,
            source_sha256 = before,
            output = new { path = output, bytes = new FileInfo(output).Length, sha256 = MbaMirrorActions.Hash(output) },
            route,
            seconds
        };
    }

    private static string Required(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString())
            ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
}
