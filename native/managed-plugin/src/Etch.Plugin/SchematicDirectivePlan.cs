using Etch.ProviderData;
namespace Etch.Plugin;

// Altium-free rules for schematic directives and annotation graphics (No ERC, differential pair,
// parameter set, blanket, compile mask, note, text frame, image). SchematicActions calls these;
// SchematicDirectivePlanTests runs the same source as a table.
internal static class SchematicDirectivePlan
{
    internal const string DifferentialPairParameter = "DifferentialPair";

    // Re-plan state of one operation against the current sheet: an apply that converged leaves
    // every operation "noop", so a second plan is empty.
    internal static string OperationState(string action, bool exists, bool matches) => action switch
    {
        "create" => !exists ? "pending" : matches ? "noop" : "conflict",
        "update" => !exists ? "missing" : matches ? "noop" : "pending",
        "delete" => exists ? "pending" : "noop",
        _ => throw new ApiException(400, "INVALID_OPERATION", action)
    };

    internal static bool Converged(IEnumerable<string> states) => states.All(state => state == "noop");

    // compare=true reads the open sheet. It is only the file's state when the document carries no
    // unsaved edits and the file still has the planned hash.
    internal static void CompareGate(bool documentModified, string censusSha256, string expectedSha256)
    {
        if (documentModified)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "The open schematic has unsaved edits; save or revert it before a compare plan.");
        if (!FileSha256.Matches(expectedSha256, censusSha256))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Schematic changed after inspection.", new { expected = expectedSha256, actual = censusSha256 });
    }

    // Bool fields apply always writes, with the value it writes when the operation leaves them out.
    // Compare uses the same table, so an omitted field only matches the value apply would write.
    internal static bool? WrittenBoolDefault(string kind, string field) => (kind, field) switch
    {
        ("rectangle" or "text" or "image", "solid") => false,
        ("rectangle" or "text" or "image", "transparent") => false,
        ("text" or "note", "word_wrap") => true,
        ("text" or "note", "show_border") => true,
        ("text" or "note", "clip_to_rect") => false,
        ("note" or "compile-mask" or "blanket", "collapsed") => false,
        ("image", "keep_aspect") => true,
        ("image", "embedded") => true,
        _ => null
    };

    internal static bool WrittenBool(string kind, string field, bool? requested) =>
        requested ?? WrittenBoolDefault(kind, field) ?? throw new ApiException(500, "UNDECLARED_FIELD_DEFAULT", kind + "." + field);

    internal static bool BoolFieldMatches(string kind, string field, bool? requested, bool actual)
    {
        var expected = requested ?? WrittenBoolDefault(kind, field);
        return expected is null || expected == actual;
    }

    // Schematic ports. A width without auto_size means a fixed width: Altium's AutoSize ignores the
    // width, so the readback would roll the apply back. With auto_size true, width_internal is only the
    // readback floor seed; a seed above the native auto-size size can only miss, so plan refuses it.
    // Fixed ports default to the native auto-size size (1,000,000 = 100 mil), never 100 (a flat sliver).
    internal const int PortNativeSize = 1_000_000;

    internal static (bool autoSize, int width, int height) PortGeometry(bool? requestedAutoSize, int? width, int? height)
    {
        var autoSize = requestedAutoSize ?? width is null;
        if (autoSize && width > PortNativeSize)
            throw new ApiException(400, "PORT_WIDTH_IGNORED_BY_AUTO_SIZE", "auto_size true lets Altium size the port and ignores width_internal; set auto_size false to fix the width, or drop width_internal.", new { width_internal = width, max_seed = PortNativeSize });
        var resolvedWidth = width ?? PortNativeSize;
        var resolvedHeight = height ?? PortNativeSize;
        if (resolvedWidth <= 0 || resolvedHeight <= 0)
            throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "port width and height must be positive.");
        return (autoSize, resolvedWidth, resolvedHeight);
    }

    // ISch_TextFrame.Alignment (THorizontalAlign) names.
    internal static string AlignmentEnumName(string alignment) => alignment switch
    {
        "center" => "eHorizontalCentreAlign",
        "left" => "eLeftAlign",
        "right" => "eRightAlign",
        _ => throw new ApiException(400, "INVALID_TEXT_ALIGNMENT", alignment, new { allowed = new[] { "left", "center", "right" } })
    };

    internal static string AlignmentName(string enumName) => enumName switch
    {
        "eHorizontalCentreAlign" => "center",
        "eLeftAlign" => "left",
        "eRightAlign" => "right",
        _ => "unknown"
    };

    // A differential pair directive is a parameter set that carries DifferentialPair=True
    // (what Place > Directives > Differential Pair drops). Callers may add rule parameters.
    internal static SortedDictionary<string, string> DifferentialPairParameters(IReadOnlyDictionary<string, string> parameters)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in parameters)
        {
            if (string.Equals(pair.Key, DifferentialPairParameter, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(pair.Value, "True", StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(400, "DIFFERENTIAL_PAIR_PARAMETER_FIXED", "A differential pair directive always carries DifferentialPair=True.");
                continue;
            }
            result[pair.Key] = pair.Value;
        }
        result[DifferentialPairParameter] = "True";
        return result;
    }

    // No ERC: suppress everything, or a named subset of the native suppressable error kinds.
    internal static void ValidateNoErc(bool suppressAll, string? errorKinds, string? connectionPairs)
    {
        var hasSubset = !string.IsNullOrWhiteSpace(errorKinds) || !string.IsNullOrWhiteSpace(connectionPairs);
        if (suppressAll && hasSubset)
            throw new ApiException(400, "NO_ERC_SUPPRESSION_CONFLICT", "suppress_all=true takes no error_kinds or connection_pairs; set suppress_all=false to suppress a subset.");
        if (!suppressAll && !hasSubset)
            throw new ApiException(400, "NO_ERC_SUPPRESSION_REQUIRED", "suppress_all=false needs error_kinds or connection_pairs.");
    }

    internal static readonly string[] NoErcSymbols = ["cross-thin", "cross-small", "cross-thick", "checkbox", "triangle"];

    internal static string NoErcSymbolEnumName(string symbol) => symbol switch
    {
        "cross-thin" => "eNoERCSymbolCrossThin",
        "cross-small" => "eNoERCSymbolCrossSmall",
        "cross-thick" => "eNoERCSymbolCrossThick",
        "checkbox" => "eNoERCSymbolCheckBox",
        "triangle" => "eNoERCSymbolTriangle",
        _ => throw new ApiException(400, "INVALID_NO_ERC_SYMBOL", symbol, new { allowed = NoErcSymbols })
    };

    internal static string NoErcSymbolName(string enumName) =>
        NoErcSymbols.FirstOrDefault(name => NoErcSymbolEnumName(name) == enumName) ?? "unknown";

    internal static int QuarterTurns(int rotation) => rotation is 0 or 90 or 180 or 270
        ? rotation / 90
        : throw new ApiException(400, "INVALID_ROTATION", rotation.ToString(System.Globalization.CultureInfo.InvariantCulture), new { allowed = new[] { 0, 90, 180, 270 } });
    // Port cross references (Sch:CrossReference, Reports > Port Cross Reference > Add To / Remove From Project).
    // Live on 26.12 (SCHDIR4): add + save + reload in a fresh job reads every ISch_Port.CrossRef empty and the render shows
    // none, so the cross references exist only in the Altium session that ran the command.
    internal const string PortCrossRefScope = "session";
    internal const string PortCrossRefSessionNote = "Port cross references are session-only: Altium does not keep them in the saved sheet "
        + "(after a reload they read back empty and are not drawn), so a later inspect shows none and a repeated add counts every port in changed_port_count.";

    internal const string PortCrossRefProjectNote = "Port cross references are kept at project scope: Altium stores the project's cross reference "
        + "flag in the saved project file and redraws the references after the project is reopened.";
    internal const string PortCrossRefRemovedNote = "Port cross references are removed at project scope: after a native project save "
        + "and a project reopen the project flag is clear and no port shows a cross reference.";

    // The note must match what the readback proved: an add proven after the reopen, a remove proven after the reopen, or session only.
    internal static string PortCrossRefNoteFor(string mode, bool persisted) =>
        !persisted ? PortCrossRefSessionNote : PortCrossRefProcessParameters(mode) == "Action=AddToProject" ? PortCrossRefProjectNote : PortCrossRefRemovedNote;

    internal static string PortCrossRefProcessParameters(string mode) => mode switch
    {
        "add" => "Action=AddToProject",
        "remove" => "Action=RemoveFromProject",
        _ => throw new ApiException(400, "INVALID_PORT_CROSS_REF_MODE", mode, new { allowed = new[] { "add", "remove" } })
    };

    // Project scope (S10-PORTREF-CODE1): persisted only when the project file was saved natively and a readback after a
    // project close/reopen shows the project flag (IWSM_Project.DM_IsCrossRefAddedToProject) and the ports in the requested
    // state: add = flag set and at least one port with a cross reference; remove = flag clear and no port with one.
    internal static bool PortCrossRefPersisted(string mode, bool projectSaved, bool? addedAfterReload, int withCrossRefAfterReload)
    {
        _ = PortCrossRefProcessParameters(mode);
        if (!projectSaved || addedAfterReload is null)
            return false;
        return mode == "add" ? addedAfterReload.Value && withCrossRefAfterReload > 0 : !addedAfterReload.Value && withCrossRefAfterReload == 0;
    }

    internal static string PortCrossRefScopeFor(bool persisted) => persisted ? "project" : PortCrossRefScope;

    // S10-PORTREF-CODE3: a project save stays only when it carries a persisted change; otherwise the project file is
    // restored byte-exact from the backup (only when the save changed it).
    internal static bool PortCrossRefRestoreProject(bool persisted, string projectHashBefore, string projectHashAfter) =>
        !persisted && !string.Equals(projectHashBefore, projectHashAfter, StringComparison.OrdinalIgnoreCase);

    // Project auto cross reference setting (IProjectProperties.DM_SetAutoCrossReferences) written before the project save:
    // add = 1, remove = 0.
    internal static int PortCrossRefAutoTarget(string mode) =>
        PortCrossRefProcessParameters(mode) == "Action=AddToProject" ? 1 : 0;

    // One digest binds every schematic sheet of the project: sorted "path|sha" lines, case-insensitive paths.
    internal static string SheetSetDigest(IEnumerable<(string Path, string Sha256)> sheets)
    {
        var lines = sheets.Select(sheet => sheet.Path.ToUpperInvariant() + "|" + sheet.Sha256.ToLowerInvariant()).Order(StringComparer.Ordinal);
        var bytes = System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }

    // Readback rule: remove leaves no port with a cross reference; add gives a cross reference to every
    // port whose name also appears on another sheet (ports without a partner sheet may stay empty).
    internal static string PortCrossRefReadback(string mode, IReadOnlyList<(string Sheet, string Name, string CrossRef)> ports)
    {
        _ = PortCrossRefProcessParameters(mode);
        if (mode == "remove")
            return ports.Any(port => !string.IsNullOrWhiteSpace(port.CrossRef)) ? "PORT_CROSS_REF_NOT_REMOVED" : "ok";
        var sheetsByName = ports.GroupBy(port => port.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(port => port.Sheet).Distinct(StringComparer.OrdinalIgnoreCase).Count(), StringComparer.OrdinalIgnoreCase);
        return ports.Any(port => sheetsByName[port.Name] > 1 && string.IsNullOrWhiteSpace(port.CrossRef)) ? "PORT_CROSS_REF_MISSING" : "ok";
    }

    // Ports whose (sheet, name, cross reference) entry is not in the other readback, counted on both sides as a multiset.
    internal static int ChangedPortCount(IReadOnlyList<(string Sheet, string Name, string CrossRef)> before, IReadOnlyList<(string Sheet, string Name, string CrossRef)> after)
    {
        static string Key((string Sheet, string Name, string CrossRef) port) => port.Sheet.ToUpperInvariant() + "|" + port.Name + "|" + port.CrossRef.Trim();
        var left = before.Select(Key).GroupBy(key => key).ToDictionary(group => group.Key, group => group.Count());
        var changed = 0;
        foreach (var key in after.Select(Key))
            if (left.TryGetValue(key, out var count) && count > 0) left[key] = count - 1; else changed++;
        return Math.Max(changed, left.Values.Sum());
    }

    // Sheet numbering (the Number Schematic Sheets result, computed by etch): order rule -> SheetNumber/SheetTotal.
    internal static readonly string[] SheetOrders = ["project", "name", "explicit"];

    internal static IReadOnlyList<string> OrderSheets(string order, IReadOnlyList<string> projectOrder, IReadOnlyList<string>? explicitNames)
    {
        static string Name(string path) => System.IO.Path.GetFileName(path.Replace('\\', '/'));
        switch (order)
        {
            case "project":
                if (explicitNames is { Count: > 0 })
                    throw new ApiException(400, "SHEET_ORDER_CONFLICT", "sheet_order is only valid with order=explicit.");
                return projectOrder;
            case "name":
                if (explicitNames is { Count: > 0 })
                    throw new ApiException(400, "SHEET_ORDER_CONFLICT", "sheet_order is only valid with order=explicit.");
                return projectOrder.OrderBy(Name, StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal).ToArray();
            case "explicit":
                var names = (explicitNames ?? []).Select(name => name.Trim()).ToArray();
                var byName = projectOrder.ToLookup(Name, StringComparer.OrdinalIgnoreCase);
                var missing = projectOrder.Select(Name).Where(name => !names.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
                var unknown = names.Where(name => !byName.Contains(name)).ToArray();
                var duplicate = names.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
                if (missing.Length + unknown.Length + duplicate.Length > 0 || byName.Any(group => group.Count() > 1))
                    throw new ApiException(400, "SHEET_ORDER_MISMATCH", "sheet_order must name every project sheet exactly once by file name.", new { missing, unknown, duplicate });
                return names.Select(name => byName[name].Single()).ToArray();
            default:
                throw new ApiException(400, "INVALID_SHEET_ORDER", order, new { allowed = SheetOrders });
        }
    }

    // Desired document parameters of one sheet: the shared title-block values plus the numbering fields.
    // "{n}" in document_number becomes the sheet number; numbering fields cannot also be set by hand.
    internal static SortedDictionary<string, string> DesiredSheetParameters(IReadOnlyDictionary<string, string> shared, int? number, int total, string? documentNumber)
    {
        var desired = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in shared)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
                throw new ApiException(400, "INVALID_PARAMETER_NAME", "Parameter names must not be empty.");
            desired[pair.Key.Trim()] = pair.Value;
        }
        var numbered = new[] { "SheetNumber", "SheetTotal" };
        if (number is not null && desired.Keys.Any(key => numbered.Contains(key, StringComparer.OrdinalIgnoreCase)))
            throw new ApiException(400, "NUMBERING_FIELD_CONFLICT", "SheetNumber/SheetTotal come from the order rule; do not pass them in parameters.");
        if (documentNumber is not null && desired.ContainsKey("DocumentNumber"))
            throw new ApiException(400, "NUMBERING_FIELD_CONFLICT", "DocumentNumber comes from document_number; do not pass it in parameters.");
        if (documentNumber is not null && number is null)
            throw new ApiException(400, "DOCUMENT_NUMBER_NEEDS_ORDER", "document_number needs an order rule.");
        if (number is { } n)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            desired["SheetNumber"] = n.ToString(culture);
            desired["SheetTotal"] = total.ToString(culture);
            if (documentNumber is not null)
                desired["DocumentNumber"] = documentNumber.Replace("{n}", n.ToString(culture), StringComparison.Ordinal);
        }
        return desired;
    }

    // Re-plan state of one document parameter: names match case-insensitively (Altium's rule), values exactly.
    internal static string SheetParameterState(IReadOnlyDictionary<string, string> actual, string name, string value) =>
        !actual.TryGetValue(name, out var current) ? "create" : current == value ? "noop" : "update";

    // Template state: the sheet's template file name against the requested one (path compare, case-insensitive,
    // either slash); "" requested = no template wanted.
    internal static string TemplateState(string? actualFileName, string? requested)
    {
        if (requested is null)
            return "noop";
        static string Norm(string? path) => (path ?? "").Trim().Replace('/', '\\');
        return string.Equals(Norm(actualFileName), Norm(requested), StringComparison.OrdinalIgnoreCase) ? "noop" : requested.Length == 0 ? "remove" : "update";
    }

    // Template modes of schematic.sheets.*: reference = TemplateFileName field only (drawn template untouched);
    // redraw = Altium's own Sch:ChangeCurrentTemplate / Sch:RemoveTemplate so the drawn template follows the file.
    internal static readonly string[] TemplateModes = ["reference", "redraw"];

    internal static string RequireTemplateMode(string? mode) =>
        mode is null ? "reference" : TemplateModes.Contains(mode, StringComparer.Ordinal) ? mode
            : throw new ApiException(400, "INVALID_TEMPLATE_MODE", "template_mode must be reference or redraw.", new { template_mode = mode, allowed = TemplateModes });

    // Redraw state: converged only when the field AND the drawn template object (ISch_Template, eTemplate) agree with the
    // request: one template object with the requested file for a set/replace, none and an empty field for a remove.
    internal static string TemplateRedrawState(string? actualFileName, IReadOnlyList<string> templateObjectFiles, string? requested)
    {
        if (requested is null)
            return "noop";
        static string Norm(string? path) => (path ?? "").Trim().Replace('/', '\\');
        static bool Same(string? a, string? b) => string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);
        if (requested.Length == 0)
            return Norm(actualFileName).Length == 0 && templateObjectFiles.Count == 0 ? "noop" : "remove";
        // The drawn template object stores the file name Altium resolved; compare the file name part only when it is relative.
        static bool Rooted(string path) => path.StartsWith('\\') || (path.Length > 1 && path[1] == ':');
        static string Leaf(string path) => path[(path.LastIndexOf('\\') + 1)..];
        bool ObjectMatches(string file) => Same(file, requested) || (!Rooted(Norm(file)) && Same(Leaf(Norm(file)), Leaf(Norm(requested))));
        return Same(actualFileName, requested) && templateObjectFiles.Count == 1 && ObjectMatches(templateObjectFiles[0]) ? "noop" : "update";
    }
}
