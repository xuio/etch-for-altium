using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Etch.AltiumSurface;

/// <summary>Fixture tests: a fake Altium assembly (v1, and a mutated v2) and a small etch-shaped compilation, compiled
/// in memory. Prints one PASS/FAIL line per case; exit code 1 when any case fails.</summary>
public static class SelfTest
{
    const string AltiumV1 = """
        using System.Runtime.InteropServices;
        namespace Fake {
          public enum TKind { A = 1, B = 2, C = 3 }
          public struct TCoord { public int X; }
          [Guid("11111111-1111-1111-1111-111111111111")] public interface IObj { int Count { get; } void Run(); void Other(); }
          [Guid("22222222-2222-2222-2222-222222222222")] public interface IQi { void Q(); }
          public interface IWithDefault { void Plain(); void Def() { } }
          public class Conv { public static implicit operator int(Conv c) => 0; }
          public class Coll { public Enumerator GetEnumerator() => default; public struct Enumerator { public int Current => 0; public bool MoveNext() => false; } }
          public class ServerModule { public virtual void Init() { } }
          public static class Consts { public const int Max = 7; }
          public class ResultSet<T> { public T this[int i] => default!; }
        }
        """;

    // v1 with: IObj.Run removed, TKind.B renamed, IQi's IID changed, Consts.Max changed (cf. the study's probe-mutated case).
    static readonly string AltiumV2 = AltiumV1.Replace(" void Run();", "").Replace("B = 2", "B2 = 2")
        .Replace("22222222-2222-2222-2222-222222222222", "33333333-3333-3333-3333-333333333333").Replace("Max = 7", "Max = 8");

    const string Etch = """
        using System;
        using System.Collections.Generic;
        using System.Text.Json;
        using Fake;
        namespace Etch.Plugin {
          internal sealed record ActionCapability(string Action, string Family, string Maturity, bool Mutating, string Description);
          internal static class CapabilityCatalog {
            internal static readonly ActionCapability[] All = [
              /*CATALOGUE*/
              new("a.one", "f", "available", false, ""), new("b.two", "f", "available", false, ""), new("s.struct", "f", "available", false, ""),
              new("s.each", "f", "available", false, ""), new("s.implicit", "f", "available", false, ""), new("s.enums", "f", "available", false, ""),
              new("s.lookup", "f", "available", false, ""), new("s.qi", "f", "available", false, ""), new("s.const", "f", "available", false, ""),
              new("s.bind", "f", "available", false, ""), new("s.refl", "f", "available", false, ""), new("c.const", "f", "available", true, ""),
              new("c.any", "f", "available", true, ""), new("h.default", "f", "available", false, ""), new("o.one", "f", "available", false, ""),
              new("o.two", "f", "available", false, ""), new("s.index", "f", "available", false, ""), new("s.names", "f", "available", false, ""), new("h.host", "system", "available", false, ""),
            ];
          }
          [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
          internal sealed class AltiumSurfaceAttribute(string type, string member) : Attribute { public string Type => type; public string Member => member; }
          internal static class A { public static object Run(IObj o) { o.Run(); return 0; } }
          internal static class B { public static object Run(IObj o) { o.Other(); return 0; } }
          internal static class S {
            public static object Struct() { var c = new TCoord(); return c.X; }
            public static object Each(Coll c) { var n = 0; foreach (var x in c) n += x; return n; }
            public static object Implicit(Conv c) => Take(c);
            static int Take(int v) => v;
            public static object Enums() => TKind.A;
            public static object Lookup() => AltiumEnum.Value<TKind>("B");
            public static object Names(TKind k)
            {
              var a = AltiumEnum.IsAny(k, "A", "C") || AltiumEnum.TryValue<TKind>("C", out _);
              var b = AltiumEnum.NameOf(k) switch { "A" => 1, "B" => 2, _ => 0 };
              var n = AltiumEnum.NameOf(k);
              switch (n) { case "C": break; }
              return a || AltiumEnum.NameOf(k) is "B" or "C" || n == "A" ? b : 0;
            }
            public static object Qi(object o) => (IQi)o;
            public static object Const() => Consts.Max;
            public static object Index(ResultSet<int> r) => r[0];
            public static object Bind() => NativeBindings.Resolve("S3.Op", 1) ?? NativeBindings.RequireOperations(null, "S1.A", "S1.B");
            [AltiumSurface("Fake.IObj", "Count")]
            public static object? Refl(object o, string n) => o.GetType().GetProperty(n.Trim())?.GetValue(o);
            /*EXTRA*/
          }
          internal static class NativeBindings { public static object Resolve(string operation, int x) => typeof(NativeBindings).GetMethod(operation)!; public static object RequireOperations(object? client, params string[] operations) => operations; }
          internal static class AltiumEnum {
            public static T Value<T>(string name) where T : struct, Enum => Enum.Parse<T>(name);
            public static bool TryValue<T>(string name, out T value) where T : struct, Enum => Enum.TryParse(name, out value);
            public static bool IsAny<T>(T value, params string[] names) where T : struct, Enum => names.Contains(value.ToString());
            public static string? NameOf<T>(T value) where T : struct, Enum => Enum.GetName(value);
            static class Cache<T> { public static object? Find(string n) => typeof(T).GetField(n); }
          }
          internal sealed class Handler : IWithDefault { public void Plain() { } }
          internal sealed class Module : ServerModule { public override void Init() { } }
          internal static class ReOverlay { internal static object Action(string action, object client, JsonElement p) => Table.Actions[action](client, p); }
          internal static class Table {
            internal static readonly Dictionary<string, Func<object, JsonElement, object>> Actions = new() { ["o.one"] = (c, p) => S.Const(), ["o.two"] = (c, p) => S.Enums() };
          }
          internal sealed class Job { public string Action = ""; }
          internal static class Host { internal static object Run(Job job) => job.Action switch { "h.host" => 1, _ => ManagedActions.Execute(job, job.Action, default) }; }
          internal static class ManagedActions {
            internal static object Execute(object client, string action, JsonElement parameters) => Dispatch(client, action, parameters);
            private static object Dispatch(object client, string action, JsonElement parameters) => action switch {
              "a.one" => A.Run(null!), "b.two" => B.Run(null!), "s.struct" => S.Struct(), "s.each" => S.Each(null!), "s.implicit" => S.Implicit(null!),
              "s.enums" => S.Enums(), "s.lookup" => S.Lookup(), "s.qi" => S.Qi(null!), "s.const" => S.Const(), "s.bind" => S.Bind(), "s.index" => S.Index(null!), "s.names" => S.Names(TKind.A),
              "s.refl" => S.Refl(null!, "x") ?? 0, "c.const" => Execute(client, "a.one", parameters), "c.any" => Execute(client, parameters.GetString()!, parameters),
              "h.default" => new Handler(), "o.one" => ReOverlay.Action("o.one", client, parameters), "o.two" => ReOverlay.Action("o.two", client, parameters),
              _ => throw new InvalidOperationException() };
          }
        }
        """;

    static int failed, passed;

    static void Expect(bool ok, string name)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        if (ok) passed++; else failed++;
    }

    static IEnumerable<MetadataReference> Tpa() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));

    static MetadataReference Fake(string src)
    {
        var c = CSharpCompilation.Create("Altium.Fake", [CSharpSyntaxTree.ParseText(src)], Tpa(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var ms = new MemoryStream();
        var r = c.Emit(ms);
        if (!r.Success) throw new InvalidDataException("fake Altium: " + string.Join("; ", r.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return MetadataReference.CreateFromImage(ms.ToArray());
    }

    static SurfaceResult Build(MetadataReference altium, string source)
    {
        var comp = CSharpCompilation.Create("Etch.Fixture", [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            Tpa().Append(altium), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var errs = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errs.Count > 0) throw new InvalidDataException("fixture: " + string.Join("; ", errs));
        return new SurfaceBuilder(comp, new SurfaceOptions { IsAltium = a => a.Name.StartsWith("Altium.", StringComparison.Ordinal), AltiumVersion = "1.0.0.0" }).Build();
    }

    public static int Run()
    {
        var v1 = Fake(AltiumV1);
        var r = Build(v1, Etch);
        var doc = r.Document;
        Expect(r.Errors.Count == 0, "fixture builds without errors " + string.Join(" | ", r.Errors));
        bool Has(string action, Func<SurfaceItem, bool> p) => doc.Actions.TryGetValue(action, out var idx) && idx.Any(i => p(doc.Items[i]));
        bool M(SurfaceItem i, string k, string type, string? name = null) => i.K == k && i.Type == type && (name == null || i.Name == name);

        Expect(Names.Key(Sym(v1, "A", "Run")) != Names.Key(Sym(v1, "B", "Run")), "node keys include the declaring type");
        Expect(Has("a.one", i => M(i, "method", "Fake.IObj", "Run")) && !Has("a.one", i => M(i, "method", "Fake.IObj", "Other")), "same-named methods of two types stay separate (a.one)");
        Expect(Has("b.two", i => M(i, "method", "Fake.IObj", "Other")) && !Has("b.two", i => M(i, "method", "Fake.IObj", "Run")), "same-named methods of two types stay separate (b.two)");
        Expect(!Has("s.struct", i => i.K == "ctor") && Has("s.struct", i => M(i, "type", "Fake.TCoord")) && Has("s.struct", i => M(i, "field", "Fake.TCoord", "X")), "struct default constructor is a type, not a ctor item");
        Expect(Has("s.each", i => M(i, "method", "Fake.Coll", "GetEnumerator")) && Has("s.each", i => M(i, "method", "Fake.Coll+Enumerator", "MoveNext"))
            && Has("s.each", i => M(i, "property", "Fake.Coll+Enumerator", "Current")), "foreach records GetEnumerator/MoveNext/Current");
        Expect(Has("s.implicit", i => M(i, "method", "Fake.Conv", "op_Implicit")), "implicit user-defined conversion is a method item");
        Expect(Has("s.enums", i => M(i, "enum-name", "Fake.TKind", "A") && i.Value == null), "baked enum member is an enum-name item without value");
        Expect(Has("s.lookup", i => M(i, "enum-name", "Fake.TKind", "B")), "AltiumEnum.Value<T>(\"B\") is an enum-name item");
        Expect(Has("s.names", i => M(i, "enum-name", "Fake.TKind", "A")) && Has("s.names", i => M(i, "enum-name", "Fake.TKind", "B")) && Has("s.names", i => M(i, "enum-name", "Fake.TKind", "C"))
            && !Has("s.names", i => i.K == "reflect"), "IsAny/TryValue literals and NameOf string cases are enum-name items");
        var nameCases = Build(v1, Etch.Replace("AltiumEnum.IsAny(k, \"A\", \"C\") || AltiumEnum.TryValue<TKind>(\"C\", out _)", "true"));
        Expect(nameCases.Document.Actions["s.names"].Select(i => nameCases.Document.Items[i]).Count(i => i.K == "enum-name") == 3, "NameOf switch / local switch / is / == cases alone give A, B and C");
        Expect(Has("s.qi", i => M(i, "qi", "Fake.IQi") && i.Iid == "22222222-2222-2222-2222-222222222222"), "explicit interface cast is a qi item with IID");
        Expect(Has("s.const", i => M(i, "const", "Fake.Consts", "Max") && i.Value == "7"), "Altium const is a const item with value");
        Expect(Has("s.bind", i => i is { K: "binding", Name: "S3.Op" }) && Has("s.bind", i => i is { K: "binding", Name: "S1.B" }) && !Has("s.bind", i => i.K == "reflect"), "binding operation is a binding item, not a reflection false positive");
        Expect(Has("s.refl", i => i is { K: "reflect", Type: "Fake.IObj", Name: "Count", Asm: "Altium.Fake" }), "[AltiumSurface] annotation becomes the reflect item");
        Expect(Has("c.const", i => i is { K: "composite", Name: "a.one" }) && Has("c.const", i => M(i, "method", "Fake.IObj", "Run")), "constant composite includes the sub-action");
        Expect(Has("c.any", i => i is { K: "composite", Name: "*" }) && !Has("c.any", i => M(i, "method", "Fake.IObj", "Run")), "non-constant ManagedActions.Execute is cut as composite *");
        Expect(Has("h.default", i => M(i, "method", "Fake.IWithDefault", "Def")) && Has("h.default", i => M(i, "method", "Fake.IWithDefault", "Plain")), "implemented interface records its default members");
        Expect(Has("o.one", i => M(i, "const", "Fake.Consts", "Max")) && !Has("o.one", i => M(i, "enum-name", "Fake.TKind", "A")), "overlay table entry is its own node");
        Expect(doc.Actions.ContainsKey("h.host"), "host-handled switch arms are actions");
        Expect(doc.Host.Any(i => M(doc.Items[i], "type", "Fake.ServerModule")) && doc.Host.Any(i => M(doc.Items[i], "method", "Fake.ServerModule", "Init")), "Altium base class and overrides are host items");
        Expect(doc.OverlayOnly.Count == 0, "overlay build has no overlay_only actions");

        var json = doc.ToJson();
        var again = Build(v1, Etch).Document.ToJson();
        var gz = SurfaceDocument.Gzip(json);
        Expect(json.AsSpan().SequenceEqual(again) && gz.AsSpan().SequenceEqual(SurfaceDocument.Gzip(again)), "output is deterministic (json and gz)");
        Expect(gz[4] == 0 && gz[5] == 0 && gz[6] == 0 && gz[7] == 0 && SurfaceDocument.Gunzip(gz).AsSpan().SequenceEqual(json), "gzip has mtime 0 and round-trips");
        var parsed = SurfaceDocument.Parse(json);
        Expect(parsed.ToJson().AsSpan().SequenceEqual(json), "json parses back to the same document");

        var (verdicts, host) = SurfaceCheck.Run(doc, [Fake(AltiumV2)]);
        var broken = verdicts.Where(v => v.Value.State == "incompatible").Select(v => v.Key).Order(StringComparer.Ordinal).ToList();
        Expect(string.Join(",", broken) == "a.one,c.const,o.one,s.const,s.lookup,s.names,s.qi", "mutated Altium hides exactly the affected actions: " + string.Join(",", broken));
        string Why(string a) => string.Join(",", verdicts[a].Reasons.Select(x => x.Why).Distinct().Order(StringComparer.Ordinal));
        Expect(Why("a.one") == "member-missing" && Why("s.lookup") == "enum-member-missing" && Why("s.qi") == "iid-changed" && Why("s.const") == "const-changed", "mutation reasons");
        Expect(verdicts["c.any"].State == "compatible-unverified" && verdicts["b.two"].State == "compatible" && host.State == "compatible", "unaffected actions stay compatible");
        var (self, _) = SurfaceCheck.Run(doc, [v1]);
        Expect(self.Values.All(v => v.State != "incompatible") && Has("s.index", i => M(i, "property", "Fake.ResultSet`1", "Item")), "manifest checks clean against its own Altium (generic indexer included)");

        var gap = Build(v1, Etch.Replace("/*EXTRA*/", "public static object? Bad(object o, string n) => o.GetType().GetMethod(n.Trim());"));
        Expect(gap.Errors.Any(e => e.Contains("reflection name is not a compile-time constant", StringComparison.Ordinal)), "unannotated non-constant reflection name fails the build");
        var stale = Build(v1, Etch.Replace("/*EXTRA*/", "[AltiumSurface(\"Fake.IObj\", \"Run\")] public static object Fine() => 0;"));
        Expect(stale.Errors.Any(e => e.Contains("stale [AltiumSurface] annotation", StringComparison.Ordinal)), "stale annotation fails the build");
        var cat = Build(v1, Etch.Replace("/*CATALOGUE*/", "new(\"z.none\", \"f\", \"available\", false, \"\"),"));
        Expect(cat.Errors.Any(e => e.Contains("'z.none' has no dispatch arm", StringComparison.Ordinal)), "catalogue action without an arm fails the build");
        var arm = Build(v1, Etch.Replace("new(\"b.two\", \"f\", \"available\", false, \"\"),", ""));
        Expect(arm.Errors.Any(e => e.Contains("'b.two' is not in the capability catalogue", StringComparison.Ordinal)), "dispatch arm outside the catalogue fails the build");
        var noOverlay = Build(v1, Etch.Replace("[\"o.one\"] = (c, p) => S.Const(), [\"o.two\"] = (c, p) => S.Enums()", ""));
        Expect(noOverlay.Errors.Count == 0 && string.Join(",", noOverlay.Document.OverlayOnly) == "o.one,o.two", "public build marks overlay-only actions");

        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    static ISymbol Sym(MetadataReference altium, string type, string member)
    {
        var comp = CSharpCompilation.Create("k", [CSharpSyntaxTree.ParseText(Etch, new CSharpParseOptions(LanguageVersion.Latest))], Tpa().Append(altium));
        return comp.GetTypeByMetadataName("Etch.Plugin." + type)!.GetMembers(member).Single();
    }
}
