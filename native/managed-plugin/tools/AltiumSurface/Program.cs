using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Etch.AltiumSurface;

/// <summary>
/// altium-surface manifest --rsp F --base DIR --altium-system DIR --out-json F --out-gz F
///   Build the per-action Altium surface manifest of one compilation (src/AltiumSurface.targets runs it).
/// altium-surface check --manifest F --altium-system DIR [--out F]
///   Offline check of a manifest (.json or .json.gz) against another Altium's assemblies.
/// altium-surface selftest
///   Fixture tests (fake Altium assemblies compiled in memory).
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            var a = Args(args.Skip(1).ToArray());
            return args.FirstOrDefault() switch
            {
                "manifest" => Manifest(a),
                "check" => Check(a),
                "selftest" => SelfTest.Run(),
                _ => Usage()
            };
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or JsonException)
        {
            Console.Error.WriteLine("altium-surface: " + e.Message);
            return 2;
        }
    }

    static int Usage() { Console.Error.WriteLine("usage: altium-surface manifest|check|selftest ..."); return 2; }

    static Dictionary<string, string> Args(string[] a)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < a.Length; i += 2) d[a[i]] = a[i + 1];
        return d;
    }

    static string Need(Dictionary<string, string> a, string k) => a.TryGetValue(k, out var v) ? v : throw new ArgumentException("missing " + k);

    static int Manifest(Dictionary<string, string> a)
    {
        var sw = Stopwatch.StartNew();
        var baseDir = Need(a, "--base");
        var system = Path.GetFullPath(Need(a, "--altium-system"));
        var text = File.ReadAllText(Need(a, "--rsp"));
        var parsed = CSharpCommandLineParser.Default.Parse(CommandLineParser.SplitCommandLineIntoArguments(text, removeHashComments: false), baseDir, sdkDirectory: null);
        if (parsed.Errors.Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new ArgumentException("compiler arguments: " + string.Join("; ", parsed.Errors.Select(d => d.GetMessage())));
        var trees = parsed.SourceFiles.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f.Path), parsed.ParseOptions, f.Path)).ToList();
        var refs = parsed.ResolveMetadataReferences(new FileResolver(baseDir)).ToList();
        var comp = CSharpCompilation.Create("surface", trees, refs, parsed.CompilationOptions);
        var altium = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
        var modules = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in refs.OfType<PortableExecutableReference>())
            if (r.FilePath is { } p && Path.GetFullPath(p).StartsWith(system + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && comp.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol asm)
            {
                altium.Add(asm);
                modules[Path.GetFileName(p)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))).ToLowerInvariant();
            }
        var result = new SurfaceBuilder(comp, new SurfaceOptions { IsAltium = altium.Contains, AltiumVersion = AltiumVersion(system), ModulesSha256 = modules }).Build();
        foreach (var n in result.Notes) Console.Error.WriteLine("altium-surface: note: " + n);
        if (result.Errors.Count > 0)
        {
            foreach (var e in result.Errors) Console.Error.WriteLine("altium-surface: error: " + e);
            return 1;
        }
        var json = result.Document.ToJson();
        Write(Need(a, "--out-json"), json);
        var gz = SurfaceDocument.Gzip(json);
        Write(Need(a, "--out-gz"), gz);
        var d = result.Document;
        Console.WriteLine($"altium-surface: {d.Actions.Count} actions, {d.Items.Count} items, {d.Host.Count} host items, {altium.Count} Altium assemblies; {json.Length} bytes json, {gz.Length} bytes gz; {sw.ElapsedMilliseconds} ms");
        return 0;
    }

    static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); return; }
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>Altium's product version from X2.EXE's fixed file info (the System folder's parent); "unknown" if absent.</summary>
    internal static string AltiumVersion(string system)
    {
        var exe = Path.Combine(Path.GetDirectoryName(system.TrimEnd(Path.DirectorySeparatorChar))!, "X2.EXE");
        if (!File.Exists(exe)) return "unknown";
        var b = File.ReadAllBytes(exe);
        var i = b.AsSpan().IndexOf(new byte[] { 0xBD, 0x04, 0xEF, 0xFE });
        if (i < 0 || i + 16 > b.Length) return "unknown";
        var ms = BitConverter.ToUInt32(b, i + 8);
        var ls = BitConverter.ToUInt32(b, i + 12);
        return $"{ms >> 16}.{ms & 0xFFFF}.{ls >> 16}.{ls & 0xFFFF}";
    }

    static int Check(Dictionary<string, string> a)
    {
        var path = Need(a, "--manifest");
        var bytes = File.ReadAllBytes(path);
        var doc = SurfaceDocument.Parse(path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? SurfaceDocument.Gunzip(bytes) : bytes);
        var system = Need(a, "--altium-system");
        var refs = doc.Items.Select(i => i.Asm).OfType<string>().Distinct().Select(n => Path.Combine(system, n + ".dll")).Where(File.Exists)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));
        var (actions, host) = SurfaceCheck.Run(doc, refs);
        var counts = actions.Values.GroupBy(v => v.State).ToDictionary(g => g.Key, g => g.Count());
        var outDoc = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["altium_version"] = AltiumVersion(Path.GetFullPath(system)),
            ["host"] = host,
            ["counts"] = counts,
            ["actions"] = new SortedDictionary<string, ActionVerdict>(actions, StringComparer.Ordinal),
        };
        var text = JsonSerializer.Serialize(outDoc, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        if (a.TryGetValue("--out", out var o)) File.WriteAllText(o, text); else Console.WriteLine(text);
        Console.Error.WriteLine($"altium-surface: host {host.State}; " + string.Join(", ", counts.OrderBy(x => x.Key).Select(x => $"{x.Value} {x.Key}")));
        return host.State == "incompatible" ? 1 : 0;
    }

    sealed class FileResolver(string baseDir) : MetadataReferenceResolver
    {
        public override bool Equals(object? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => 1;
        public override System.Collections.Immutable.ImmutableArray<PortableExecutableReference> ResolveReference(string reference, string? baseFilePath, MetadataReferenceProperties properties)
        {
            var p = Path.IsPathRooted(reference) ? reference : Path.GetFullPath(Path.Combine(baseDir, reference));
            return File.Exists(p) ? [MetadataReference.CreateFromFile(p, properties)] : [];
        }
    }
}
