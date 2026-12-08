using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Host-independent core of the plugin's <c>OutputFolders</c>: output paths of apply-type actions are
/// settled before any lock, backup or native work. Each supplied path passes the host's allowed-root
/// check (<paramref name="requireAllowed"/>, which throws on refusal); a DRC report must carry an
/// extension native batch DRC keeps; a missing parent folder is created after the same allowed-root check.
/// </summary>
public static class OutputFolderCore
{
    /// <summary>Extensions native batch DRC writes under the requested name (.txt = text, .html = HTML).
    /// Live test machine 2026-10-06: .htm and .json are written as .html, so the report is never found.</summary>
    public static readonly string[] DrcReportExtensions = [".txt", ".html"];

    /// <summary>Altium design-file suffixes. Native output documents (plans, state, summaries, snapshots, PDFs, publication
    /// registries, receipts, journals) are JSON, PDF or text and never one of these, so an output path with such a suffix
    /// would overwrite a design: it is refused (any case, trailing dots/spaces and 8.3 short names included).</summary>
    public static readonly string[] DesignFileExtensions = [".SchDoc", ".PcbDoc", ".SchLib", ".PcbLib", ".IntLib", ".PrjPcb", ".PrjMbd", ".OutJob", ".LibPkg", ".DbLib", ".PrjPcbStructure"];

    /// <summary>Parameter keys that name a native output document; checked for every action before dispatch
    /// (the MCP side guards the same keys).</summary>
    public static readonly string[] DesignGuardedOutputKeys = ["plan_path", "state_path", "summary_path", "snapshot_path", "pdf_path", "publication_registry_path", "approval_output_path", "approval_subject_path", "bundle_path", "review_path", "netlist_path",
        "report_path", "second_report_path", "design_report_path", "drc_report_path", "eco_report_path", "sync_report_path", "review_html_path", "review_queue_path", "visual_manifest_path", "manifest_path",
        "receipt_path", "journal_path", "attribution_ledger_path"];

    /// <summary>Per-action output keys whose name other actions also use for a design target (output_path,
    /// destination_path): here they name a JSON, text or export document, so a design file is refused too.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> DesignGuardedActionOutputKeys = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["bom.export"] = ["output_path"],
        ["library.model_transform.board_export_probe"] = ["output_path"],
        ["library.model_transform.export_probe"] = ["output_path"],
        ["library.schdoc_symbols.inspect"] = ["output_path"],
        ["library.state.canonicalize"] = ["output_path"],
        ["library.template.apply"] = ["output_path"],
        ["library.schema.apply"] = ["destination_path"],
        ["pcb.export"] = ["output_path"],
        ["design.pin_swap_option.set"] = ["preference_result_path"],
        ["library.import"] = ["adoption_report_path"],
        ["schema.migration.apply"] = ["destination_path"],
        ["schema.migration.compatibility"] = ["output_path"],
        ["schema.migration.rollback"] = ["rollback_receipt_path"],
        ["schematic.sheet_plan.pull"] = ["output_path"],
        ["state.moves.commit"] = ["output_path"],
        ["state.moves.plan"] = ["output_path"],
        ["state.moves.verify"] = ["output_path"],
    };

    /// <summary>The only caller-named outputs that ARE a design file (the action's own target, checked by its handler:
    /// extension, expected hash or a fresh file). Listed so a test can prove every other output key is guarded.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> DesignTargetOutputKeys = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["ipc_footprint.finalize_focused"] = ["output_path"],   // a new .PcbLib
        ["library.package.compile"] = ["output_path"],          // the compiled .IntLib
        ["library.transfer"] = ["destination_path"],            // the destination library
        ["outjob.apply"] = ["output_path"],                     // the OutJob medium's output folder (Altium setting)
        ["pcb.initialize"] = ["output_path"],                   // a new .PcbDoc
        ["schematic.library.make"] = ["output_path"],           // a new .SchLib (refuses an existing file)
    };

    /// <summary>Native process parameters a caller may not set through <c>command_parameters</c> (pcb.export, pcb.import):
    /// any key that names a file, folder or path (FileName, OutputFile, ImportFile, OutputPath, ...; any case). The action
    /// sets these itself from its checked output_path/source, so an override would bypass allowedRoots and the design-file
    /// guard.</summary>
    public static bool IsPathProcessParameter(string name)
    {
        var key = name.Trim().ToLowerInvariant();
        return key is "file" or "dir" or "destination" || key.EndsWith("file", StringComparison.Ordinal) && !key.EndsWith("profile", StringComparison.Ordinal) ||
            key.EndsWith("filename", StringComparison.Ordinal) || key.EndsWith("dir", StringComparison.Ordinal) ||
            key.Contains("path") || key.Contains("folder") || key.Contains("directory");
    }

    /// <summary>The guarded keys of one action: the shared list plus its own (empty when the action has none).</summary>
    public static IEnumerable<string> GuardedOutputKeys(string action) =>
        DesignGuardedActionOutputKeys.TryGetValue(action, out var own) ? DesignGuardedOutputKeys.Concat(own) : DesignGuardedOutputKeys;

    /// <summary>Whether <paramref name="path"/> names an Altium design file (the one shared test).</summary>
    public static bool IsDesignFile(string path)
    {
        var name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
        if (name.IndexOf(':') is var colon and >= 0)
            name = name[..colon];                                   // an NTFS stream suffix (x.PcbDoc::$DATA)
        name = name.TrimEnd(' ', '.');                              // Windows drops trailing dots and spaces
        if (DesignFileExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
            return true;
        if (!name.Contains('~'))
            return false;
        // An 8.3 short name (MAIN~1.PCB) can alias Main.PcbDoc: check the long names it matches. Unreadable = refused.
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path));
            return folder is not null && Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder, name).Any(entry => DesignFileExtensions.Contains(Path.GetExtension(entry), StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>Refuses an output path that names an Altium design file (403 OUTPUT_IS_DESIGN_FILE).</summary>
    public static void RefuseDesignFile(string? path, string field)
    {
        if (!string.IsNullOrWhiteSpace(path) && IsDesignFile(path))
            throw new ApprovalInputException(403, "OUTPUT_IS_DESIGN_FILE",
                $"{field} names an Altium design file; output documents are JSON, PDF or text and never overwrite a design.")
            {
                Details = new JsonObject { ["field"] = field, ["path"] = path }
            };
    }

    /// <summary>Prepares each (field, value) with a non-empty value; returns the folders it created.
    /// Every field is validated before the first folder is created, so a refusal leaves nothing behind.</summary>
    public static string[] Prepare(IEnumerable<(string Field, string? Value)> fields, Func<string, string> requireAllowed)
    {
        var paths = new List<string>();
        foreach (var (field, value) in fields)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;
            RefuseDesignFile(value, field);
            var path = requireAllowed(value);
            if (field.EndsWith("drc_report_path", StringComparison.Ordinal))
                RequireDrcReportExtension(path, field);
            paths.Add(path);
        }
        return paths.Select(path => PrepareFolder(path, requireAllowed)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Creates the parent folder of an allowed output path when missing; returns it when created.</summary>
    public static string? PrepareFolder(string path, Func<string, string> requireAllowed)
    {
        var folder = Path.GetDirectoryName(requireAllowed(path));
        if (string.IsNullOrEmpty(folder) || Directory.Exists(folder))
            return null;
        Directory.CreateDirectory(requireAllowed(folder));
        return folder;
    }

    public static void RequireDrcReportExtension(string path, string field = "report_path")
    {
        var extension = Path.GetExtension(path);
        if (!DrcReportExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new ApprovalInputException(400, "DRC_REPORT_EXTENSION_UNSUPPORTED",
                "Native batch DRC writes a text report for .txt and an HTML report for .html; Altium rewrites any other extension, so the report would never be found at the requested path.")
            {
                Details = new JsonObject { ["field"] = field, ["path"] = path, ["extension"] = extension, ["supported"] = new JsonArray(DrcReportExtensions.Select(value => (JsonNode?)value).ToArray()) }
            };
    }

    /// <summary>An OutJob container's output folder: a full path (drive or UNC) as given, a relative one under the
    /// project folder (Windows separators; "." and ".." collapse). Refused: a path rooted without a drive
    /// (<c>\foo</c>: OUTPUT_PATH_ROOTED_WITHOUT_DRIVE), a drive-relative path (<c>C:foo</c>:
    /// OUTPUT_PATH_DRIVE_RELATIVE) and a relative path whose ".." leaves the project folder
    /// (OUTPUT_PATH_OUTSIDE_PROJECT).</summary>
    public static string ResolveBase(string projectFolder, string requested)
    {
        var value = requested.Replace('/', '\\');
        var unc = value.StartsWith("\\\\", StringComparison.Ordinal);
        if (!unc && value.StartsWith('\\'))
            throw Refuse("OUTPUT_PATH_ROOTED_WITHOUT_DRIVE", "A folder rooted without a drive resolves against Altium's current drive; give a full path or a folder relative to the project.", requested);
        if (value.Length >= 2 && value[1] == ':' && (value.Length == 2 || value[2] != '\\'))
            throw Refuse("OUTPUT_PATH_DRIVE_RELATIVE", "A drive-relative folder resolves against that drive's current directory; give a full path or a folder relative to the project.", requested);
        var rooted = unc || (value.Length >= 2 && value[1] == ':');
        var parts = new List<string>();
        var floor = 0;
        if (!rooted)
        {
            parts.AddRange(Collapse(projectFolder.Replace('/', '\\').TrimEnd('\\').Split('\\'), 0, null));
            floor = parts.Count;
        }
        parts = Collapse(value.Split('\\'), floor, rooted ? null : requested, parts);
        return string.Join("\\", parts);
    }

    private static List<string> Collapse(IEnumerable<string> segments, int floor, string? relativeRequest, List<string>? parts = null)
    {
        parts ??= [];
        foreach (var part in segments)
        {
            if (part == "." || (part.Length == 0 && parts.Count > 0 && !(parts.Count == 1 && parts[0].Length == 0))) continue;
            if (part == "..")
            {
                if (relativeRequest is not null && parts.Count <= floor)
                    throw Refuse("OUTPUT_PATH_OUTSIDE_PROJECT", "A relative output folder must stay inside the project folder; give a full path to write elsewhere.", relativeRequest);
                if (parts.Count > 1) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return parts;
    }

    private static ApprovalInputException Refuse(string code, string message, string requested) =>
        new(400, code, message) { Details = new JsonObject { ["field"] = "output_path", ["requested"] = requested } };

    /// <summary>An output folder for comparison: Windows separators, no trailing separator.</summary>
    public static string NormalizeBase(string? value) => (value ?? "").Replace('/', '\\').TrimEnd('\\');
}
