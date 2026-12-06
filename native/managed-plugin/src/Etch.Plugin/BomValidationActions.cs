using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using EDP;

namespace Etch.Plugin;

/// <summary>Reconciles an external BOM against Altium's compiled logical design.</summary>
internal static class BomValidationActions
{
    internal static object Validate(JsonElement parameters)
    {
        JsonFields.Only(parameters, "bom.validate params", "project_path", "bom_path", "variant_name", "column_map", "require_footprint", "require_library_identity", "artifact_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        var bomPath = ServerConfig.Load().RequireAllowedPath(Required(parameters, "bom_path"));
        if (!File.Exists(bomPath))
            throw new ApiException(404, "BOM_NOT_FOUND", bomPath);
        project.DM_ClearViolations();
        if (!project.DM_Compile())
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project compilation failed before BOM reconciliation.", new
            {
                violation_count = project.DM_ViolationCount()
            });
        var flattened = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document.");
        var parts = new List<NativePart>();
        for (var index = 0; index < flattened.DM_PartCount(); index++)
            if (flattened.Internal_DM_Parts(index) is IPart part)
                parts.Add(new(part.DM_FullPhysicalDesignator() ?? "", part.DM_LibraryReference() ?? "", part.DM_SourceLibraryName() ?? "", part.DM_Footprint() ?? "", part.DM_UniqueId() ?? ""));
        var map = ColumnMap(parameters);
        var csv = ReadCsv(bomPath);
        if (csv.Count < 2)
            throw new ApiException(422, "BOM_EMPTY", "BOM must contain a header and at least one row.");
        var headers = csv[0];
        int Column(string semantic, bool required = true)
        {
            var requested = map.GetValueOrDefault(semantic, semantic);
            var found = Array.FindIndex(headers, value => value.Equals(requested, StringComparison.OrdinalIgnoreCase));
            if (found < 0 && required)
                throw new ApiException(422, "BOM_COLUMN_MISSING", requested, new
                {
                    semantic,
                    headers
                });
            return found;
        }
        var designatorColumn = Column("designator");
        var footprintColumn = Column("footprint", false);
        var libraryColumn = Column("library_reference", false);
        var fittedColumn = Column("fitted", false);
        var selectedVariant = JsonFields.String(parameters, "variant_name");
        var fittedOverrides = VariantFitted(project, selectedVariant);
        var bom = new Dictionary<string, BomRow>(StringComparer.OrdinalIgnoreCase);
        for (var rowIndex = 1; rowIndex < csv.Count; rowIndex++)
        {
            var row = csv[rowIndex];
            if (row.All(string.IsNullOrWhiteSpace))
                continue;
            var designators = SplitDesignators(Cell(row, designatorColumn));
            if (designators.Length == 0)
                continue;
            foreach (var designator in designators)
            {
                if (bom.ContainsKey(designator))
                    throw new ApiException(422, "BOM_DUPLICATE_DESIGNATOR", designator, new
                    {
                        row = rowIndex + 1
                    });
                var fitted = fittedColumn < 0 || ParseFitted(Cell(row, fittedColumn));
                if (fittedOverrides.TryGetValue(designator, out var overrideFitted))
                    fitted = overrideFitted;
                bom[designator] = new(rowIndex + 1, designator, Cell(row, footprintColumn), Cell(row, libraryColumn), fitted);
            }
        }
        var native = parts.GroupBy(value => value.Designator, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var duplicateParts = parts.GroupBy(value => value.Designator, StringComparer.OrdinalIgnoreCase).Where(group => group.Select(value => (value.LibraryReference, value.SourceLibrary, value.Footprint)).Distinct().Count() > 1).ToArray();
        var findings = new List<object>();
        foreach (var group in duplicateParts)
            findings.Add(new
            {
                severity = "error",
                code = "COMPILED_MULTIPART_IDENTITY_CONFLICT",
                designator = group.Key,
                identities = group.Select(value => new { value.LibraryReference, value.SourceLibrary, value.Footprint }).Distinct().ToArray()
            });
        foreach (var row in bom.Values)
        {
            if (!native.TryGetValue(row.Designator, out var part))
            {
                if (row.Fitted)
                    findings.Add(new
                    {
                        severity = "error",
                        code = "BOM_DESIGNATOR_NOT_IN_COMPILED_DESIGN",
                        row = row.Row,
                        designator = row.Designator
                    });
                continue;
            }
            if (JsonFields.Bool(parameters, "require_footprint", true) && row.Fitted && string.IsNullOrWhiteSpace(part.Footprint))
                findings.Add(new
                {
                    severity = "error",
                    code = "NATIVE_FOOTPRINT_MISSING",
                    designator = row.Designator
                });
            if (row.Footprint.Length > 0 && !row.Footprint.Equals(part.Footprint, StringComparison.OrdinalIgnoreCase))
                findings.Add(new
                {
                    severity = "error",
                    code = "FOOTPRINT_MISMATCH",
                    designator = row.Designator,
                    bom = row.Footprint,
                    native = part.Footprint
                });
            if (JsonFields.Bool(parameters, "require_library_identity", true) && row.Fitted && (string.IsNullOrWhiteSpace(part.LibraryReference) || string.IsNullOrWhiteSpace(part.SourceLibrary)))
                findings.Add(new
                {
                    severity = "error",
                    code = "NATIVE_LIBRARY_IDENTITY_MISSING",
                    designator = row.Designator,
                    library_reference = part.LibraryReference,
                    source_library = part.SourceLibrary
                });
            if (row.LibraryReference.Length > 0 && !row.LibraryReference.Equals(part.LibraryReference, StringComparison.OrdinalIgnoreCase))
                findings.Add(new
                {
                    severity = "error",
                    code = "LIBRARY_REFERENCE_MISMATCH",
                    designator = row.Designator,
                    bom = row.LibraryReference,
                    native = part.LibraryReference
                });
        }
        foreach (var part in native.Values)
            if (!bom.ContainsKey(part.Designator))
                findings.Add(new
                {
                    severity = "error",
                    code = "COMPILED_DESIGNATOR_NOT_IN_BOM",
                    designator = part.Designator,
                    footprint = part.Footprint,
                    library_reference = part.LibraryReference
                });
        var errors = findings.Count;
        var result = new
        {
            status = errors == 0 ? "passed" : "failed",
            passed = errors == 0,
            project_path = project.DM_ProjectFullPath(),
            bom_path = bomPath,
            variant_name = selectedVariant,
            compiled = true,
            violation_count = project.DM_ViolationCount(),
            bom_sha256 = Hash(bomPath),
            compiled_part_count = parts.Count,
            compiled_designator_count = native.Count,
            bom_designator_count = bom.Count,
            fitted_count = bom.Values.Count(v => v.Fitted),
            finding_count = findings.Count,
            findings,
            parts = parts.OrderBy(v => v.Designator, StringComparer.OrdinalIgnoreCase),
            authority = "AD26 compiled EDP flattened parts plus native project-variant fitted state reconciled against explicit BOM columns"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    private static Dictionary<string, bool> VariantFitted(IProject project, string? name)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (name is null)
            return result;
        var variant = Enumerable.Range(0, project.DM_ProjectVariantCount()).Select(i => IProjectHelper.DM_ProjectVariants(project, i)).SingleOrDefault(v => v is not null && string.Equals(v.DM_Description(), name, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(404, "PROJECT_VARIANT_NOT_FOUND", name);
        for (var i = 0; i < variant.DM_VariationCount(); i++)
        {
            var value = IProjectVariantHelper.DM_Variations(variant, i);
            if (value is null)
                continue;
            result[value.DM_PhysicalDesignator()] = IComponentVariationHelper.DM_VariationKind(value) != AltiumEnum.Value<TVariationKind>("eVariation_NotFitted");
        }
        return result;
    }
    private static Dictionary<string, string> ColumnMap(JsonElement parameters)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!parameters.TryGetProperty("column_map", out var map))
            return result;
        if (map.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_FIELD_TYPE", "column_map must be an object.");
        foreach (var pair in map.EnumerateObject())
        {
            if (pair.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pair.Value.GetString()))
                throw new ApiException(400, "INVALID_COLUMN_MAP", pair.Name);
            result[pair.Name] = pair.Value.GetString()!;
        }
        return result;
    }
    private static List<string[]> ReadCsv(string path)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var text = File.ReadAllText(path);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else if (c == '"')
                    quoted = false;
                else
                    field.Append(c);
            }
            else if (c == '"')
                quoted = true;
            else if (c == ',')
            {
                row.Add(field.ToString().Trim());
                field.Clear();
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                row.Add(field.ToString().Trim());
                field.Clear();
                rows.Add([.. row]);
                row.Clear();
            }
            else
                field.Append(c);
        }
        if (quoted)
            throw new ApiException(422, "BOM_CSV_INVALID", "Unterminated quoted field.");
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString().Trim());
            rows.Add([.. row]);
        }
        return rows;
    }
    private static string Cell(string[] row, int index) => index >= 0 && index < row.Length ? row[index].Trim() : "";
    private static string[] SplitDesignators(string value) => value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static bool ParseFitted(string value)
    {
        if (value.Length == 0 || value.Equals("yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1" || value.Equals("fitted", StringComparison.OrdinalIgnoreCase))
            return true;
        if (value.Equals("no", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0" || value.Equals("dnp", StringComparison.OrdinalIgnoreCase) || value.Equals("not fitted", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new ApiException(422, "BOM_FITTED_VALUE_INVALID", value, new
        {
            accepted = new[] { "yes", "true", "1", "fitted", "no", "false", "0", "dnp", "not fitted" }
        });
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private sealed record NativePart(string Designator, string LibraryReference, string SourceLibrary, string Footprint, string UniqueId);
    private sealed record BomRow(int Row, string Designator, string Footprint, string LibraryReference, bool Fitted);
}
