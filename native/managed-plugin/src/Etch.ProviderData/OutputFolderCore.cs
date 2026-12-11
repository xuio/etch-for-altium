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
        ["library.report"] = ["output_path"],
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
    /// project folder (Windows separators; "." and ".." collapse; a drive root stays <c>C:\</c>, a UNC root keeps its
    /// server and share). Refused: a path rooted without a drive (<c>\foo</c>: OUTPUT_PATH_ROOTED_WITHOUT_DRIVE), a
    /// drive-relative path (<c>C:foo</c>, <c>C:</c>: OUTPUT_PATH_DRIVE_RELATIVE), a <c>\\?\</c> or <c>\\.\</c> device path
    /// (OUTPUT_PATH_DEVICE_NAMESPACE), a UNC path without server or share (OUTPUT_PATH_UNC_INCOMPLETE), ".." above a
    /// drive or share root (OUTPUT_PATH_ABOVE_ROOT), a segment ending in a space or dot, which Windows would trim
    /// (OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE), a character Windows does not allow in a name
    /// (OUTPUT_PATH_INVALID_CHARACTER), a reserved device name such as NUL or COM1.txt (OUTPUT_PATH_RESERVED_NAME) and a
    /// relative path whose ".." leaves the project folder (OUTPUT_PATH_OUTSIDE_PROJECT). A relative path under a project
    /// folder that is not a full path refuses with OUTPUT_PATH_PROJECT_FOLDER_UNROOTED, one the parser refuses with
    /// OUTPUT_PATH_PROJECT_FOLDER_UNSUPPORTED (details.project_folder, details.reason = the parser's code).</summary>
    public static string ResolveBase(string projectFolder, string requested) => Resolve(projectFolder, requested, true);

    /// <summary>Per action, the fields that hold a project-relative output folder, not a document: the action resolves a
    /// relative value against the project folder (<see cref="ResolveBase"/>) and then confines the result to allowedRoots.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> ProjectRelativeFolderKeys = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["outjob.apply"] = ["output_path"],
    };

    /// <summary>True when the host's generic declared-path walk (document lease, start snapshot) must leave this value to
    /// the action: a <see cref="ProjectRelativeFolderKeys"/> field whose value is not a fully qualified Windows path
    /// (drive + separator, or <c>\\</c>). Resolving such a value there would use the process working directory
    /// (C:\WINDOWS\system32) and refuse it with PATH_NOT_ALLOWED before the action's own OUTPUT_PATH_* checks. A fully
    /// qualified value stays on the generic allowed-roots guard unchanged.</summary>
    public static bool LeftToAction(string action, string key, string value) =>
        ProjectRelativeFolderKeys.TryGetValue(action, out var keys) && keys.Contains(key, StringComparer.Ordinal) && !IsFullyQualifiedWindows(value)
        || TemplateResolvedKeys.TryGetValue(action, out var templateKeys) && templateKeys.Contains(key, StringComparer.Ordinal)
        || HandleRefusedKeys.TryGetValue(action, out var handleKeys) && handleKeys.Contains(key, StringComparer.Ordinal)
            && OutsideProjectHandle.TryParse(value) is not null;

    /// <summary>Per action, the path fields whose action refuses a value shaped exactly like an
    /// <see cref="OutsideProjectHandle"/> (<c>outside:&lt;n&gt;-&lt;16 hex&gt;</c>) with PROJECT_HANDLE_AS_PATH (BATCH-FIX4G).
    /// The generic walk leaves only that exact shape to the action; its colon would otherwise read as an NTFS stream
    /// (403 PATH_ALTERNATE_DATA_STREAM_NOT_ALLOWED) before the action names the mistake. Every other value stays checked.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> HandleRefusedKeys = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["workspace.close_project"] = ["project_path"],
    };

    /// <summary>Per action, the fields that hold a read-only template the action resolves itself through
    /// <see cref="TemplatePathCore"/> (relative name under etch's built-in template root, allowed roots otherwise, its own
    /// SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS refusal). The generic walk leaves every form of these to the action: it
    /// would resolve a relative name against C:\WINDOWS\system32 and refuse it before the action's resolver runs.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> TemplateResolvedKeys = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["schematic.sheet_book.plan"] = ["template_path"],
        ["schematic.sheet_book.apply"] = ["template_path"],
    };

    private static bool IsFullyQualifiedWindows(string value) =>
        value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/'
        || value.Length >= 2 && value[0] is '\\' or '/' && value[1] is '\\' or '/';

    /// <summary>A full, normalized Windows path for comparison (<paramref name="path"/> relative to
    /// <paramref name="baseFolder"/> when not rooted; ".." may leave the base folder), or null when the path is not
    /// one ResolveBase would accept as a location (no base for a relative path, device prefix, trailing dot or space,
    /// ...). Compare results with OrdinalIgnoreCase.</summary>
    public static string? FullPath(string? baseFolder, string path)
    {
        try
        {
            return Root(path.Replace('/', '\\')) is null && string.IsNullOrEmpty(baseFolder) ? null : Resolve(baseFolder ?? "", path, false);
        }
        catch (Exception error) when (error is ApprovalInputException or ArgumentException) { return null; }
    }

    private static string Resolve(string baseFolder, string requested, bool confineRelative)
    {
        var (root, segments) = Parse(requested, requested);
        if (root is not null)
            return Join(root, Collapse(segments, 0, false, requested, []));
        string? baseRoot;
        List<string> parts;
        try
        {
            string[] baseSegments;
            (baseRoot, baseSegments) = Parse(baseFolder, baseFolder);
            parts = baseRoot is null ? [] : Collapse(baseSegments, 0, false, baseFolder, []);
        }
        catch (ApprovalInputException error)
        {
            throw RefuseProjectFolder("OUTPUT_PATH_PROJECT_FOLDER_UNSUPPORTED",
                "The project folder is not a plain full Windows path (" + error.Code + "), so a relative output folder cannot be resolved; give a full path.",
                baseFolder, requested, error.Code);
        }
        if (baseRoot is null)
            throw RefuseProjectFolder("OUTPUT_PATH_PROJECT_FOLDER_UNROOTED", "The project folder is not a full path, so a relative output folder cannot be resolved; give a full path.", baseFolder, requested, null);
        return Join(baseRoot, Collapse(segments, confineRelative ? parts.Count : 0, confineRelative, requested, parts));
    }

    /// <summary>The root (<c>C:</c> or <c>\\server\share</c>; null when relative) and the segments after it.</summary>
    private static (string? Root, string[] Segments) Parse(string value, string requested)
    {
        var path = value.Replace('/', '\\');
        string? root;
        try { root = Root(path); }
        catch (ArgumentException error) { throw Refuse(error.Message, RootMessage(error.Message), requested); }
        var rest = root is null ? path : path[Math.Min(path.Length, root.Length + 1)..];
        var segments = rest.Split('\\');
        foreach (var segment in root is not null && root.StartsWith("\\\\", StringComparison.Ordinal) ? segments.Concat(root[2..].Split('\\')) : segments)
        {
            if (segment is "." or "..") continue;
            if (segment.Any(c => c < 32 || "<>:\"|?*".Contains(c)))
                throw Refuse("OUTPUT_PATH_INVALID_CHARACTER", "A folder name holds a character Windows does not allow (< > : \" | ? * or a control character).", requested);
            if (segment.Length > 0 && (segment[^1] == ' ' || segment[^1] == '.'))
                throw Refuse("OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE", "Windows trims a trailing space or dot from a folder name, so the folder would differ from the one requested.", requested);
            if (IsReservedDeviceName(segment))
                throw Refuse("OUTPUT_PATH_RESERVED_NAME", "A folder name is a reserved Windows device name (CON, PRN, AUX, NUL, COM1-9, LPT1-9, also with an extension), which Windows maps to the device.", requested);
        }
        return (root, segments);
    }

    /// <summary>The root of a Windows path, null when relative; ArgumentException(code) for a refused root form.</summary>
    private static string? Root(string path)
    {
        if (path.StartsWith("\\\\?\\", StringComparison.Ordinal) || path.StartsWith("\\\\.\\", StringComparison.Ordinal)
            || path is "\\\\?" or "\\\\.")
            throw new ArgumentException("OUTPUT_PATH_DEVICE_NAMESPACE");
        if (path.StartsWith("\\\\", StringComparison.Ordinal))
        {
            var names = path[2..].Split('\\');
            if (names.Length < 2 || names[0].Length == 0 || names[1].Length == 0 || names[0] is "." or ".." || names[1] is "." or "..")
                throw new ArgumentException("OUTPUT_PATH_UNC_INCOMPLETE");
            return "\\\\" + names[0] + "\\" + names[1];
        }
        if (path.StartsWith('\\'))
            throw new ArgumentException("OUTPUT_PATH_ROOTED_WITHOUT_DRIVE");
        if (path.Length >= 2 && path[1] == ':')
        {
            if (!char.IsAsciiLetter(path[0]))
                throw new ArgumentException("OUTPUT_PATH_INVALID_CHARACTER");
            if (path.Length == 2 || path[2] != '\\')
                throw new ArgumentException("OUTPUT_PATH_DRIVE_RELATIVE");
            return path[..2];
        }
        return null;
    }

    private static string RootMessage(string code) => code switch
    {
        "OUTPUT_PATH_DEVICE_NAMESPACE" => "A \\\\?\\ or \\\\.\\ device path skips Windows path normalization; give a plain full path or a folder relative to the project.",
        "OUTPUT_PATH_UNC_INCOMPLETE" => "A UNC folder needs a server and a share (\\\\server\\share\\...).",
        "OUTPUT_PATH_ROOTED_WITHOUT_DRIVE" => "A folder rooted without a drive resolves against Altium's current drive; give a full path or a folder relative to the project.",
        "OUTPUT_PATH_DRIVE_RELATIVE" => "A drive-relative folder resolves against that drive's current directory; give a full path or a folder relative to the project.",
        _ => "A folder name holds a character Windows does not allow (< > : \" | ? * or a control character).",
    };

    private static string Join(string root, List<string> parts) =>
        parts.Count == 0 ? (root.EndsWith(':') ? root + "\\" : root) : root + "\\" + string.Join("\\", parts);

    /// <summary>Collapses "." , empty and ".." segments onto <paramref name="parts"/>. ".." at <paramref name="floor"/>
    /// refuses: OUTPUT_PATH_OUTSIDE_PROJECT for a confined relative path, OUTPUT_PATH_ABOVE_ROOT at a root.</summary>
    private static List<string> Collapse(IEnumerable<string> segments, int floor, bool confined, string requested, List<string> parts)
    {
        foreach (var part in segments)
        {
            if (part is "." or "") continue;
            if (part == "..")
            {
                if (parts.Count <= floor)
                    throw confined
                        ? Refuse("OUTPUT_PATH_OUTSIDE_PROJECT", "A relative output folder must stay inside the project folder; give a full path to write elsewhere.", requested)
                        : Refuse("OUTPUT_PATH_ABOVE_ROOT", "\"..\" goes above the drive or share root.", requested);
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return parts;
    }

    /// <summary>True for a Windows reserved device name: CON, PRN, AUX, NUL, COM0-9, LPT0-9 (and the superscript
    /// digits), case-insensitive, with or without an extension, trailing spaces before the extension ignored.</summary>
    public static bool IsReservedDeviceName(string segment)
    {
        var dot = segment.IndexOf('.');
        var stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && (char.IsAsciiDigit(stem[3]) || stem[3] is '\u00b9' or '\u00b2' or '\u00b3');
    }

    private static ApprovalInputException RefuseProjectFolder(string code, string message, string projectFolder, string requested, string? reason)
    {
        var details = new JsonObject { ["field"] = "output_path", ["requested"] = requested, ["project_folder"] = projectFolder };
        if (reason is not null) details["reason"] = reason;
        return new(400, code, message) { Details = details };
    }

    private static ApprovalInputException Refuse(string code, string message, string requested) =>
        new(400, code, message) { Details = new JsonObject { ["field"] = "output_path", ["requested"] = requested } };

    /// <summary>The value a container's OutputBasePath stores for a resolved folder: a folder under the project folder
    /// relative to it (as Altium's own OutJobs store it, e.g. <c>Unit Output files</c>), any other folder, and the
    /// project folder itself, as given.</summary>
    public static string StoredBase(string projectFolder, string resolved)
    {
        var folder = NormalizeBase(projectFolder);
        var full = NormalizeBase(resolved);
        var prefix = folder.EndsWith('\\') ? folder : folder + "\\";
        return folder.Length > 0 && full.Length > prefix.Length && full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full[prefix.Length..] : resolved;
    }

    /// <summary>An output folder for comparison: Windows separators, no trailing separator except a drive root
    /// (<c>C:\</c>).</summary>
    public static string NormalizeBase(string? value)
    {
        var trimmed = (value ?? "").Replace('/', '\\').TrimEnd('\\');
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + "\\" : trimmed;
    }
}
