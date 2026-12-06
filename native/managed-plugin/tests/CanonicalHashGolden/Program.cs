using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Etch.ProviderData;

// Canonical content hashes are persisted (bundles, plans, states, receipts, render cache keys), so
// ProviderDocuments.Hash must never change its output. This harness hashes every tracked fixture JSON
// document (fixtures/**/*.json of the etch tree) and every nested object and array in it, and compares
// with golden.tsv: one row per file with the whole-document hash and a SHA-256 over all nested
// "path<TAB>hash" rows.
//
//   dotnet run -- verify            compare with golden.tsv (exit 1 on any difference)
//   dotnet run -- record            rewrite golden.tsv after an intended, reviewed change
//   dotnet run -- verify --golden <tsv> --repo <checkout> --inputs <pathspec file>
//                                   pin another checkout's JSON instead (keys relative to that checkout)
//
// Row keys are relative to the etch tree (the directory four levels above this project), so the same
// golden works in the etch repository, in a repository that vendors etch (e.g. vendor/etch) and in a plain
// export without git (fixtures/ is then enumerated on disk). An optional golden.extra-inputs file next
// to golden.tsv lists further git pathspecs (relative to the checkout root) for a repository that vendors
// etch with its own library data; their keys are etch-relative too (e.g. ../../hardware/...).
// Files that are missing or Git LFS pointers are skipped and counted. Only a tree without any fixture
// JSON skips cleanly (exit 0); verify fails when golden.tsv is missing, when no document is readable, or
// when golden.tsv has rows but none of them matched an input.
var mode = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "verify";
string? Option(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? Path.GetFullPath(args[index + 1]) : null;
}
var project = FindProjectDirectory(AppContext.BaseDirectory);
var etchRoot = Path.GetFullPath(Path.Combine(project, "..", "..", "..", ".."));
var golden = Option("--golden") ?? Path.Combine(project, "golden.tsv");
var externalRepo = Option("--repo");
if (externalRepo is not null)
{
    // Another checkout (for example a site repository with its own library data): only the pathspecs of
    // --inputs, keys relative to that checkout, no fixtures/ of the etch tree.
    var inputs = Option("--inputs");
    if (inputs is null || !File.Exists(inputs))
    {
        Console.Error.WriteLine("FAIL: --repo needs --inputs <pathspec file>");
        return 1;
    }
    etchRoot = externalRepo;
}
var repo = externalRepo ?? FindGitRoot(etchRoot);
var files = repo is null ? DiskJson(etchRoot)
    : TrackedJson(repo, etchRoot, externalRepo is null ? Path.Combine(project, "golden.extra-inputs") : Option("--inputs")!,
                  includeFixtures: externalRepo is null);
if (files.Length == 0)
{
    Console.WriteLine($"no fixture JSON documents under {Path.Combine(etchRoot, "fixtures")}; nothing to hash (skipped)");
    return 0;
}
var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);
var skipped = 0;
var nodes = 0L;
var timer = Stopwatch.StartNew();
foreach (var relative in files)
{
    var full = Path.GetFullPath(Path.Combine(etchRoot, relative));
    if (!File.Exists(full) || IsLfsPointer(full))
    {
        skipped++;
        continue;
    }
    JsonObject document;
    try { document = ProviderDocuments.Read(full); }
    catch { continue; } // not a JSON object document; nothing canonical to pin
    var nested = new StringBuilder();
    void Walk(JsonNode? node, string path, int depth)
    {
        if (node is null || depth > 8)
            return;
        if (node is JsonObject obj)
            foreach (var pair in obj)
                Visit(pair.Value, path + "/" + pair.Key, depth);
        else if (node is JsonArray array)
            for (var index = 0; index < array.Count; index++)
                Visit(array[index], path + "[" + index + "]", depth);
    }
    void Visit(JsonNode? node, string path, int depth)
    {
        if (node is not (JsonObject or JsonArray))
            return;
        nested.Append(path).Append('\t').Append(Hash(node)).Append('\n');
        nodes++;
        Walk(node, path, depth + 1);
    }
    Walk(document, "", 0);
    var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nested.ToString()))).ToLowerInvariant();
    rows[relative] = Hash(document) + "\t" + digest;
}
Console.WriteLine($"{rows.Count} documents, {nodes} nested nodes hashed in {timer.ElapsedMilliseconds} ms ({skipped} missing/LFS-pointer files skipped)");
if (mode == "record")
{
    File.WriteAllLines(golden, rows.Select(pair => pair.Key + "\t" + pair.Value));
    Console.WriteLine($"recorded {golden}");
    return 0;
}
if (rows.Count == 0)
{
    Console.Error.WriteLine("FAIL: no readable input document (all missing or Git LFS pointers)");
    return 1;
}
if (!File.Exists(golden))
{
    Console.Error.WriteLine($"FAIL: {golden} is missing (run 'record' after a reviewed change to create it)");
    return 1;
}
var expected = File.ReadAllLines(golden).Select(line => line.Split('\t')).ToDictionary(parts => parts[0], parts => parts[1] + "\t" + parts[2], StringComparer.Ordinal);
var differences = rows.Where(pair => expected.TryGetValue(pair.Key, out var value) && value != pair.Value).Select(pair => pair.Key).ToArray();
var unpinned = rows.Keys.Count(key => !expected.ContainsKey(key));
var matched = rows.Count - unpinned;
if (expected.Count > 0 && matched == 0)
{
    Console.Error.WriteLine($"FAIL: golden.tsv has {expected.Count} rows but none matched the {rows.Count} input documents (wrong key root?)");
    return 1;
}
foreach (var path in differences.Take(20))
    Console.Error.WriteLine($"HASH CHANGED {path}");
Console.WriteLine($"verified {rows.Count - unpinned} pinned documents: {differences.Length} changed; {unpinned} not in golden.tsv (new files, not a failure)");
return differences.Length == 0 ? 0 : 1;

static string Hash(JsonNode node)
{
    try { return ProviderDocuments.Hash(node); }
    catch (Exception error) { return "ERR:" + error.GetType().Name; }
}

static bool IsLfsPointer(string path)
{
    using var stream = File.OpenRead(path);
    var head = new byte[40];
    var read = stream.Read(head, 0, head.Length);
    return Encoding.ASCII.GetString(head, 0, read).StartsWith("version https://git-lfs.github.com/spec/", StringComparison.Ordinal);
}

static string FindProjectDirectory(string start)
{
    for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        if (File.Exists(Path.Combine(directory.FullName, "CanonicalHashGolden.csproj")))
            return directory.FullName;
    throw new DirectoryNotFoundException("CanonicalHashGolden.csproj not found above " + start);
}

static string? FindGitRoot(string start)
{
    for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        if (Directory.Exists(Path.Combine(directory.FullName, ".git")) || File.Exists(Path.Combine(directory.FullName, ".git")))
            return directory.FullName;
    return null;
}

static string[] DiskJson(string etchRoot)
{
    var fixtures = Path.Combine(etchRoot, "fixtures");
    if (!Directory.Exists(fixtures))
        return [];
    return Directory.EnumerateFiles(fixtures, "*.json", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(etchRoot, path).Replace('\\', '/'))
        .Order(StringComparer.Ordinal).ToArray();
}

static string[] TrackedJson(string repo, string etchRoot, string extraInputs, bool includeFixtures = true)
{
    var prefix = Path.GetRelativePath(repo, etchRoot).Replace('\\', '/');
    prefix = prefix == "." ? "" : prefix + "/";
    var pathspecs = new List<string>();
    if (includeFixtures)
        pathspecs.Add(prefix + "fixtures/*.json");
    if (File.Exists(extraInputs))
        pathspecs.AddRange(File.ReadAllLines(extraInputs).Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#')));
    var start = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true };
    foreach (var item in new[] { "ls-files", "--" }.Concat(pathspecs))
        start.ArgumentList.Add(item);
    var git = Process.Start(start)!;
    var output = git.StandardOutput.ReadToEnd();
    git.WaitForExit();
    return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(path => Path.GetRelativePath(etchRoot, Path.Combine(repo, path)).Replace('\\', '/'))
        .Order(StringComparer.Ordinal).ToArray();
}
