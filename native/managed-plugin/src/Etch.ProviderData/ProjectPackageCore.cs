using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>One file the caller wants in a project package: its full path, its role and the native document kind.</summary>
public sealed record ProjectPackageMember(string Path, string Role, string Kind);

/// <summary>Refusal raised by <see cref="ProjectPackageCore"/>; the plugin maps it to an API error with the same code.</summary>
public sealed class ProjectPackageException(int status, string code, string message, object? details = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public object? Details { get; } = details;
}

/// <summary>
/// SDK-free core of the project release bundle: a zip holding the project file, its documents and project libraries
/// (under <c>project/</c>, at their place relative to the deepest folder holding the project folder and every member,
/// so the project's relative document paths still resolve after unpacking), optional outputs of an earlier fabrication run (under <c>outputs/</c>) and a
/// <c>manifest.json</c> with the size and SHA-256 of every file. The bundle is deterministic: entries are sorted, carry
/// one fixed timestamp, and the manifest holds no absolute paths or clock values, so the same input gives the same
/// manifest (and the same zip bytes). The bundle root may not be a drive root (the caller also keeps every member
/// inside its allowed roots); unpacking refuses entry names that leave the destination.
/// </summary>
public static class ProjectPackageCore
{
    public const string Schema = "org.etch.project-package";
    public const int Version = 1;
    public const string ManifestName = "manifest.json";
    public static readonly string[] Roles = ["project", "document", "library", "output"];
    static readonly DateTimeOffset FixedTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Write the bundle to <paramref name="archivePath"/> (must not exist) and return its manifest.</summary>
    public static JsonObject Build(string projectFile, IReadOnlyList<ProjectPackageMember> members, string? outputsRoot, string archivePath)
    {
        projectFile = Path.GetFullPath(projectFile);
        archivePath = Path.GetFullPath(archivePath);
        if (!File.Exists(projectFile))
            throw new ProjectPackageException(404, "PROJECT_FILE_NOT_FOUND", projectFile);
        var projectFolder = Path.GetDirectoryName(projectFile)!;
        var memberPaths = members.Select(member => Path.GetFullPath(member.Path)).ToArray();
        var root = BundleRoot([projectFolder, .. memberPaths.Select(path => Path.GetDirectoryName(path)!)]);
        if (!archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ProjectPackageException(400, "PACKAGE_PATH_INVALID", "archive_path must end in .zip.");
        if (File.Exists(archivePath) || Directory.Exists(archivePath))
            throw new ProjectPackageException(409, "PACKAGE_EXISTS", "archive_path already exists; a package is never overwritten.", new { archive_path = archivePath });
        if (Inside(archivePath, root))
            throw new ProjectPackageException(400, "PACKAGE_INSIDE_PROJECT", "archive_path must be outside the folder that holds the project and its documents.", new { bundle_root = root });
        string? outputs = null;
        if (!string.IsNullOrWhiteSpace(outputsRoot))
        {
            outputs = Path.GetFullPath(outputsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(outputs))
                throw new ProjectPackageException(404, "OUTPUTS_DIRECTORY_NOT_FOUND", outputs);
            if (Inside(archivePath, outputs))
                throw new ProjectPackageException(400, "PACKAGE_INSIDE_OUTPUTS", "archive_path must be outside outputs_directory.");
        }

        var entries = new SortedDictionary<string, (string Source, string Role, string Kind)>(StringComparer.Ordinal);
        void Add(string name, string source, string role, string kind)
        {
            if (!entries.TryAdd(name, (source, role, kind)) && !string.Equals(entries[name].Source, source, StringComparison.OrdinalIgnoreCase))
                throw new ProjectPackageException(409, "PACKAGE_ENTRY_COLLISION", name);
        }
        var projectEntry = EntryName(Path.GetRelativePath(root, projectFile));
        Add("project/" + projectEntry, projectFile, "project", "PRJPCB");
        var missing = new List<string>();
        foreach (var member in members)
        {
            if (!Roles.Contains(member.Role, StringComparer.Ordinal) || member.Role is "output" or "project")
                throw new ProjectPackageException(400, "PACKAGE_ROLE_INVALID", member.Role);
            var full = Path.GetFullPath(member.Path);
            if (!File.Exists(full)) { missing.Add(full); continue; }
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                throw new ProjectPackageException(422, "PACKAGE_MEMBER_LINK", full);
            Add("project/" + EntryName(Path.GetRelativePath(root, full)), full, member.Role, member.Kind.ToUpperInvariant());
        }
        if (missing.Count != 0)
            throw new ProjectPackageException(404, "PACKAGE_MEMBER_NOT_FOUND", "Project documents are missing on disk.", new { missing = missing.Order(StringComparer.OrdinalIgnoreCase).ToArray() });
        if (outputs is not null)
        {
            var files = Directory.EnumerateFiles(outputs, "*", SearchOption.AllDirectories).ToArray();
            if (files.Length == 0)
                throw new ProjectPackageException(422, "OUTPUTS_DIRECTORY_EMPTY", outputs);
            foreach (var file in files)
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new ProjectPackageException(422, "PACKAGE_MEMBER_LINK", file);
                Add("outputs/" + EntryName(Path.GetRelativePath(outputs, file)), file, "output", Path.GetExtension(file).TrimStart('.').ToUpperInvariant());
            }
        }

        var fileRows = new JsonArray();
        foreach (var (name, entry) in entries)
        {
            var info = new FileInfo(entry.Source);
            fileRows.Add(new JsonObject
            {
                ["path"] = name,
                ["role"] = entry.Role,
                ["kind"] = entry.Kind,
                ["bytes"] = info.Length,
                ["sha256"] = "sha256:" + FileSha256.Hex(entry.Source)
            });
        }
        var manifest = Manifest(projectEntry, fileRows);
        var partial = archivePath + ".partial";
        if (File.Exists(partial))
            File.Delete(partial);
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var (name, entry) in entries)
                {
                    var item = zip.CreateEntry(name, CompressionLevel.Optimal);
                    item.LastWriteTime = FixedTime;
                    using var target = item.Open();
                    using var source = File.OpenRead(entry.Source);
                    source.CopyTo(target);
                }
                var manifestEntry = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
                manifestEntry.LastWriteTime = FixedTime;
                using var writer = manifestEntry.Open();
                var bytes = Encoding.UTF8.GetBytes(manifest.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
                writer.Write(bytes);
            }
            // The sources could change while they were copied: hash what landed in the zip against the manifest.
            Verify(partial);
            File.Move(partial, archivePath);
        }
        catch
        {
            if (File.Exists(partial))
                File.Delete(partial);
            throw;
        }
        return manifest;
    }

    /// <summary>Re-read a bundle: the entry set must equal the manifest's file list and every entry its size and hash.</summary>
    /// <summary>Target checks for the native packager: a new .zip outside the project folder.</summary>
    public static void CheckNativeTarget(string projectFile, string archivePath)
    {
        projectFile = Path.GetFullPath(projectFile);
        archivePath = Path.GetFullPath(archivePath);
        if (!File.Exists(projectFile))
            throw new ProjectPackageException(404, "PROJECT_FILE_NOT_FOUND", projectFile);
        if (!archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ProjectPackageException(400, "PACKAGE_PATH_INVALID", "archive_path must end in .zip.");
        if (File.Exists(archivePath) || Directory.Exists(archivePath))
            throw new ProjectPackageException(409, "PACKAGE_EXISTS", "archive_path already exists; a package is never overwritten.", new { archive_path = archivePath });
        if (Inside(archivePath, Path.GetDirectoryName(projectFile)!))
            throw new ProjectPackageException(400, "PACKAGE_INSIDE_PROJECT", "archive_path must be outside the folder that holds the project.");
    }

    /// <summary>Read back a zip written by Altium's Project Packager: every entry name is relative and stays inside
    /// the archive, and the project file and every member document are present (matched by file name).</summary>
    public static JsonObject InspectNative(string archivePath, string projectFile, IReadOnlyList<string> memberPaths)
    {
        if (!File.Exists(archivePath))
            throw new ProjectPackageException(422, "PACKAGE_NATIVE_NO_ARCHIVE", "The native packager wrote no archive.");
        string[] entries;
        using (var zip = ZipFile.OpenRead(archivePath))
            entries = zip.Entries.Where(entry => entry.FullName.Length != 0 && !entry.FullName.EndsWith('/')).Select(entry => entry.FullName.Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
        var unsafeEntries = entries.Where(name => name.StartsWith('/') || name.Contains(':') || name.Split('/').Contains("..")).ToArray();
        if (unsafeEntries.Length != 0)
            throw new ProjectPackageException(422, "PACKAGE_NATIVE_ENTRY_UNSAFE", "The archive holds entries that leave its root.", new { entries = unsafeEntries });
        var names = entries.ToLookup(name => name[(name.LastIndexOf('/') + 1)..], StringComparer.OrdinalIgnoreCase);
        var projectName = Path.GetFileName(projectFile);
        var missing = new[] { projectFile }.Concat(memberPaths).Select(Path.GetFileName).Where(name => !names.Contains(name!)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length != 0)
            throw new ProjectPackageException(422, "PACKAGE_NATIVE_INCOMPLETE", "The archive lacks project files.", new { missing });
        return new JsonObject
        {
            ["archive_sha256"] = FileSha256.Prefixed(archivePath),
            ["archive_size"] = new FileInfo(archivePath).Length,
            ["entry_count"] = entries.Length,
            ["entries"] = new JsonArray(entries.Select(name => (JsonNode)JsonValue.Create(name)!).ToArray()),
            ["project_entry"] = names[projectName].First(),
            ["missing_members"] = new JsonArray()
        };
    }

    public static JsonObject Verify(string archivePath)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        var manifest = ReadManifest(zip);
        var rows = manifest["files"]!.AsArray();
        var declared = rows.Select(row => row!["path"]!.GetValue<string>()).ToArray();
        var present = zip.Entries.Select(entry => entry.FullName).Where(name => name != ManifestName).Order(StringComparer.Ordinal).ToArray();
        foreach (var name in present)
            EntryName(name);
        if (!declared.SequenceEqual(present, StringComparer.Ordinal))
            throw new ProjectPackageException(422, "PACKAGE_ENTRY_SET_MISMATCH", "Zip entries differ from the manifest.", new
            {
                undeclared = present.Except(declared, StringComparer.Ordinal).ToArray(),
                absent = declared.Except(present, StringComparer.Ordinal).ToArray()
            });
        var mismatched = new List<string>();
        foreach (var row in rows)
        {
            var entry = zip.GetEntry(row!["path"]!.GetValue<string>())!;
            using var stream = entry.Open();
            var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (entry.Length != row["bytes"]!.GetValue<long>() || hash != row["sha256"]!.GetValue<string>())
                mismatched.Add(entry.FullName);
        }
        if (mismatched.Count != 0)
            throw new ProjectPackageException(422, "PACKAGE_HASH_MISMATCH", "Zip entries do not match their manifest hashes.", new { mismatched });
        var expected = Manifest(manifest["project"]!.GetValue<string>(), rows.DeepClone().AsArray())["package_hash"]!.GetValue<string>();
        if (manifest["package_hash"]?.GetValue<string>() != expected)
            throw new ProjectPackageException(422, "PACKAGE_HASH_MISMATCH", "manifest package_hash does not match its file list.");
        return new JsonObject
        {
            ["verified"] = true,
            ["files"] = rows.Count,
            ["bytes"] = rows.Sum(row => row!["bytes"]!.GetValue<long>()),
            ["package_hash"] = expected,
            ["project"] = manifest["project"]!.GetValue<string>()
        };
    }

    /// <summary>Verify, then extract every manifest entry into an empty <paramref name="destination"/>; returns the
    /// verification plus the full path of the unpacked project file.</summary>
    public static JsonObject Unpack(string archivePath, string destination)
    {
        var verification = Verify(archivePath);
        destination = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            throw new ProjectPackageException(409, "UNPACK_ROOT_NOT_EMPTY", "Unpacking needs an empty destination folder.", new { destination });
        Directory.CreateDirectory(destination);
        using var zip = ZipFile.OpenRead(archivePath);
        foreach (var entry in zip.Entries.OrderBy(entry => entry.FullName, StringComparer.Ordinal))
        {
            var target = Path.GetFullPath(Path.Combine(destination, EntryName(entry.FullName).Replace('/', Path.DirectorySeparatorChar)));
            if (!Inside(target, destination))
                throw new ProjectPackageException(422, "PACKAGE_ENTRY_UNSAFE", entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: false);
        }
        verification["destination"] = destination;
        verification["project_path"] = Path.Combine(destination, "project", verification["project"]!.GetValue<string>().Replace('/', Path.DirectorySeparatorChar));
        return verification;
    }

    /// <summary>Normalise a relative path to a zip entry name; refuse rooted names, empty, "." and ".." segments.</summary>
    public static string EntryName(string relative)
    {
        var name = relative.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('/') || Path.IsPathRooted(relative) || name.Contains(':')
            || name.Split('/').Any(part => part is "" or "." or ".."))
            throw new ProjectPackageException(422, "PACKAGE_ENTRY_UNSAFE", relative);
        return name;
    }

    static JsonObject Manifest(string project, JsonArray files)
    {
        var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(files.ToJsonString()))).ToLowerInvariant();
        return new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["project"] = project,
            ["package_hash"] = hash,
            ["files"] = files
        };
    }

    static JsonObject ReadManifest(ZipArchive zip)
    {
        var entry = zip.GetEntry(ManifestName) ?? throw new ProjectPackageException(422, "PACKAGE_MANIFEST_MISSING", ManifestName);
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        JsonObject manifest;
        try { manifest = JsonNode.Parse(reader.ReadToEnd())!.AsObject(); }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException or NullReferenceException)
        { throw new ProjectPackageException(422, "PACKAGE_MANIFEST_INVALID", error.Message); }
        if (manifest["schema"]?.GetValue<string>() != Schema || manifest["version"]?.GetValue<int>() != Version || manifest["files"] is not JsonArray
            || manifest["project"] is null)
            throw new ProjectPackageException(422, "PACKAGE_MANIFEST_INVALID", "Unknown manifest schema or version.");
        return manifest;
    }

    /// <summary>Deepest folder holding every given folder; refuses a drive or share root.</summary>
    public static string BundleRoot(IEnumerable<string> folders)
    {
        string? root = null;
        foreach (var folder in folders.Select(value => Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
        {
            root ??= folder;
            while (!string.Equals(root, folder, StringComparison.OrdinalIgnoreCase) && !Inside(folder, root))
                root = Path.GetDirectoryName(root) ?? throw new ProjectPackageException(422, "PACKAGE_ROOT_UNSAFE", "The project and its documents share no folder.");
        }
        var trimmed = root?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(trimmed) || string.Equals(Path.GetPathRoot(root)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), trimmed, StringComparison.OrdinalIgnoreCase))
            throw new ProjectPackageException(422, "PACKAGE_ROOT_UNSAFE", "The project and its documents only share a drive root.", new { bundle_root = root });
        return root!;
    }

    static bool Inside(string path, string folder)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}
