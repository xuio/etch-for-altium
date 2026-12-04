using System.IO.Compression;
using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Altium-free semantic checks for native release artifacts. These checks
/// validate what Altium emitted; they never repair, rewrite or infer outputs.
/// </summary>
public static class ReleaseArtifacts
{
    private static readonly HashSet<string> Families = new(StringComparer.Ordinal)
    {
        "gerber", "gerber-x2", "odb++", "nc-drill", "drill-drawing",
        "ipc-356", "pick-place", "testpoint", "bom", "pdf", "assembly", "generation-report"
    };

    public static JsonObject BuildManifest(JsonObject ledgerRequest, JsonArray expectedProducts)
    {
        var ledger = Domain4State.BuildArtifactLedger(ledgerRequest);
        var root = Path.GetFullPath(ledger["artifact_root"]!.GetValue<string>());
        var ledgerPaths = ledger["artifacts"]!.AsArray().Select(item => item!["relative_path"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        var products = new JsonArray();
        foreach (var item in expectedProducts)
        {
            var product = item as JsonObject ?? throw new InvalidDataException("Expected product must be an object.");
            RequireOnly(product, "expected product", "family", "paths");
            var family = RequiredString(product, "family");
            if (!Families.Contains(family))
                throw new InvalidDataException("Unsupported release product family: " + family);
            var paths = product["paths"]?.AsArray().Select(value => NormalizeRelative(value?.GetValue<string>() ?? throw new InvalidDataException("Product path must be a string."))).ToArray()
                ?? throw new InvalidDataException("Expected product requires paths.");
            if (paths.Length == 0 || paths.Distinct(StringComparer.Ordinal).Count() != paths.Length)
                throw new InvalidDataException("Product paths must be nonempty and unique.");
            foreach (var path in paths)
            {
                if (!ledgerPaths.Contains(path))
                    throw new InvalidDataException($"Product {family} references an undeclared artifact: {path}");
                if (!assigned.Add(path))
                    throw new InvalidDataException("Artifact is assigned to more than one product: " + path);
            }
            var absolute = paths.Select(path => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))).ToArray();
            ValidateFamily(family, absolute);
            products.Add(new JsonObject
            {
                ["family"] = family,
                ["paths"] = new JsonArray(paths.Select(path => JsonValue.Create(path)).ToArray()),
                ["file_count"] = paths.Length,
                ["bytes"] = absolute.Sum(path => new FileInfo(path).Length),
                ["status"] = "valid"
            });
        }
        if (!assigned.SetEquals(ledgerPaths))
            throw new InvalidDataException("Every release artifact must be assigned to exactly one expected product; unassigned: " + string.Join(", ", ledgerPaths.Except(assigned).Order(StringComparer.Ordinal)));
        var manifest = new JsonObject
        {
            ["schema"] = "org.etch.native-release-manifest",
            ["version"] = DesignMerkle.Version,
            ["ledger"] = ledger,
            ["products"] = products,
            ["publication"] = "local-hash-bound-directory-only"
        };
        manifest["content_hash"] = ManifestHash(manifest);
        return manifest;
    }

    public static JsonObject ManifestHashPayload(JsonObject manifest)
    {
        var payload = manifest.DeepClone().AsObject();
        payload.Remove("content_hash");
        if (payload["ledger"] is JsonObject ledger)
            ledger.Remove("artifact_root");
        return payload;
    }

    public static string ManifestHash(JsonObject manifest) => DesignMerkle.QualifiedHash(ManifestHashPayload(manifest));

    private static void ValidateFamily(string family, string[] paths)
    {
        bool Any(Func<string, bool> predicate) => paths.Any(predicate);
        switch (family)
        {
            case "gerber":
                if (!Any(IsGerber))
                    throw new InvalidDataException("Gerber product has no structurally valid Gerber file.");
                break;
            case "gerber-x2":
                if (!Any(path => IsGerber(path) && ReadPrefix(path, 262144).Contains("%TF.", StringComparison.Ordinal)))
                    throw new InvalidDataException("Gerber X2 product lacks X2 file attributes.");
                break;
            case "nc-drill":
                if (!Any(path => { var text = ReadPrefix(path, 262144); return text.Contains("M48", StringComparison.OrdinalIgnoreCase) && (text.Contains("M30", StringComparison.OrdinalIgnoreCase) || text.Contains("M00", StringComparison.OrdinalIgnoreCase)); }))
                    throw new InvalidDataException("NC drill product lacks an Excellon header/terminator.");
                break;
            case "drill-drawing":
                if (!Any(path => IsGerber(path) || IsPdf(path)))
                    throw new InvalidDataException("Drill drawing is neither valid Gerber nor PDF.");
                break;
            case "ipc-356":
                if (!Any(path => { var text = ReadPrefix(path, 262144); return text.Contains("IPC-D-356", StringComparison.OrdinalIgnoreCase) || text.Contains("IPC356", StringComparison.OrdinalIgnoreCase); }))
                    throw new InvalidDataException("IPC-356 product lacks its native format signature.");
                break;
            case "pick-place":
                if (!Any(path => { var text = ReadPrefix(path, 262144); return ContainsAny(text, "Designator", "RefDes", "Component") && ContainsAny(text, "Center-X", "Mid X", "X (mm)", "X(mm)") && ContainsAny(text, "Center-Y", "Mid Y", "Y (mm)", "Y(mm)"); }))
                    throw new InvalidDataException("Pick-place product lacks required component and X/Y fields.");
                break;
            case "testpoint":
                if (!Any(path => { var text = ReadPrefix(path, 262144); return ContainsAny(text, "Net") && ContainsAny(text, "Name", "Designator") && ContainsAny(text, "X Coord", "X(mm)") && ContainsAny(text, "Y Coord", "Y(mm)") && ContainsAny(text, "Side", "Layer"); }))
                    throw new InvalidDataException("Test-point product lacks required net, identity, coordinate and side fields.");
                break;
            case "bom":
                if (!Any(IsBom))
                    throw new InvalidDataException("BOM product is not a recognizable native table/workbook.");
                break;
            case "pdf":
                if (!paths.All(IsPdf))
                    throw new InvalidDataException("PDF product contains a structurally invalid PDF.");
                break;
            case "odb++":
                if (!ValidateOdb(paths))
                    throw new InvalidDataException("ODB++ product lacks the native matrix/steps structure.");
                break;
            case "assembly":
                if (!Any(path => IsGerber(path) || IsPdf(path)))
                    throw new InvalidDataException("Assembly product has no valid drawing artifact.");
                break;
            case "generation-report":
                if (!paths.All(path => { var text = ReadPrefix(path, 262144); return text.Contains("Files Generated", StringComparison.OrdinalIgnoreCase) && text.Contains("Finished Output Generation", StringComparison.OrdinalIgnoreCase); }))
                    throw new InvalidDataException("Generation report lacks Altium's completion fields.");
                break;
        }
    }

    private static bool IsGerber(string path)
    {
        var text = ReadPrefix(path, 262144);
        return (text.Contains("%FS", StringComparison.Ordinal) || text.Contains("G04", StringComparison.OrdinalIgnoreCase)) && text.Contains("M02", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPdf(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length < 9)
            return false;
        Span<byte> head = stackalloc byte[5];
        stream.ReadExactly(head);
        stream.Seek(-Math.Min(2048, stream.Length), SeekOrigin.End);
        var tail = new byte[Math.Min(2048, (int)stream.Length)];
        _ = stream.Read(tail);
        return head.SequenceEqual("%PDF-"u8) && Encoding.ASCII.GetString(tail).Contains("%%EOF", StringComparison.Ordinal);
    }

    private static bool IsBom(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension == ".xlsx")
        {
            try
            {
                using var zip = ZipFile.OpenRead(path);
                return zip.Entries.Any(entry => entry.FullName.Equals("xl/workbook.xml", StringComparison.Ordinal));
            }
            catch (InvalidDataException) { return false; }
        }
        if (extension == ".xls")
        {
            using var stream = File.OpenRead(path);
            Span<byte> signature = stackalloc byte[8];
            if (stream.Read(signature) == 8 && signature.SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }))
                return true;
        }
        var text = ReadPrefix(path, 262144);
        return ContainsAny(text, "Designator", "RefDes", "Comment", "Quantity", "Description") && (text.Contains(',', StringComparison.Ordinal) || text.Contains('\t', StringComparison.Ordinal));
    }

    private static bool ValidateOdb(string[] paths)
    {
        var normalized = paths.Select(path => path.Replace('\\', '/').ToLowerInvariant()).ToArray();
        if (normalized.Any(path => path.EndsWith(".zip", StringComparison.Ordinal)))
        {
            foreach (var zipPath in paths.Where(path => path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    using var zip = ZipFile.OpenRead(zipPath);
                    var names = zip.Entries.Select(entry => entry.FullName.ToLowerInvariant()).ToArray();
                    if (names.Any(name => name.Contains("/matrix/matrix", StringComparison.Ordinal)) && names.Any(name => name.Contains("/steps/", StringComparison.Ordinal)))
                        return true;
                }
                catch (InvalidDataException) { }
            }
        }
        foreach (var archive in paths.Where(path => path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var file = File.OpenRead(archive);
                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var tar = new TarReader(gzip);
                var matrix = false;
                var steps = false;
                TarEntry? entry;
                while ((entry = tar.GetNextEntry(copyData: false)) is not null)
                {
                    var name = entry.Name.Replace('\\', '/').ToLowerInvariant();
                    matrix |= name.Contains("/matrix/matrix", StringComparison.Ordinal) || name.Equals("matrix/matrix", StringComparison.Ordinal);
                    steps |= name.Contains("/steps/", StringComparison.Ordinal) || name.StartsWith("steps/", StringComparison.Ordinal);
                }
                if (matrix && steps)
                    return true;
            }
            catch (InvalidDataException) { }
        }
        return normalized.Any(path => path.Contains("/matrix/matrix", StringComparison.Ordinal)) && normalized.Any(path => path.Contains("/steps/", StringComparison.Ordinal));
    }

    private static string ReadPrefix(string path, int maximum)
    {
        using var stream = File.OpenRead(path);
        var bytes = new byte[Math.Min(maximum, checked((int)Math.Min(stream.Length, int.MaxValue)))];
        _ = stream.Read(bytes);
        return Encoding.Latin1.GetString(bytes);
    }
    private static bool ContainsAny(string value, params string[] needles) => needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));
    private static string NormalizeRelative(string value)
    {
        var normalized = value.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized) || normalized.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Release artifact path must be normalized and relative: " + value);
        return normalized;
    }
    private static string RequiredString(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException(name + " is required.");
    private static void RequireOnly(JsonObject value, string context, params string[] allowed)
    {
        var set = allowed.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !set.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException(context + " has unknown fields: " + string.Join(", ", unknown));
    }
}
