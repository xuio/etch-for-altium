using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Etch.AltiumSurface;

public sealed record CheckReason(string K, string? Type, string? Name, string Why);
public sealed record ActionVerdict(string State, List<CheckReason> Reasons);

/// <summary>Offline check of a manifest against another set of Altium assemblies (metadata only, nothing is loaded
/// for execution). The in-process probe applies the same rules to the running Altium; this is the maintainer's and
/// the tests' view. Interface members bind on the exact referenced interface; class members search the base chain.</summary>
public static class SurfaceCheck
{
    static readonly HashSet<string> Unverified = ["reflect", "process", "binding"];

    public static (Dictionary<string, ActionVerdict> actions, ActionVerdict host) Run(SurfaceDocument doc, IEnumerable<MetadataReference> altium)
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
        var refs = altium.ToList();
        var comp = CSharpCompilation.Create("surface-check", references: tpa.Concat(refs));
        var asms = refs.Select(comp.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>().GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.First());
        var why = doc.Items.Select(i => Check(i, asms)).ToList();
        ActionVerdict Verdict(IEnumerable<int> idx)
        {
            var list = idx.ToList();
            var reasons = list.Where(i => why[i] != null).Select(i => new CheckReason(doc.Items[i].K, doc.Items[i].Type, doc.Items[i].Name, why[i]!)).ToList();
            var unverified = list.Any(i => Unverified.Contains(doc.Items[i].K) || doc.Items[i] is { K: "composite", Name: "*" });
            return new ActionVerdict(reasons.Count > 0 ? "incompatible" : unverified ? "compatible-unverified" : "compatible", reasons);
        }
        return (doc.Actions.ToDictionary(kv => kv.Key, kv => Verdict(kv.Value), StringComparer.Ordinal), Verdict(doc.Host));
    }

    static string? Check(SurfaceItem it, Dictionary<string, IAssemblySymbol> asms)
    {
        if (it.K is "reflect" or "process" or "binding" or "pinvoke" or "composite") return null;
        if (it.Asm == null || it.Type == null || !asms.TryGetValue(it.Asm, out var asm)) return "type-missing";
        var name = it.Type.IndexOf('<') is var lt and >= 0 ? it.Type[..lt] : it.Type;
        var t = asm.GetTypeByMetadataName(name);
        if (t == null) return "type-missing";
        switch (it.K)
        {
            case "type": return null;
            case "qi":
                var g = t.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "GuidAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;
                return string.Equals(g, it.Iid, StringComparison.OrdinalIgnoreCase) ? null : "iid-changed";
            case "enum-name":
                return t.GetMembers(it.Name!).OfType<IFieldSymbol>().Any() ? null : "enum-member-missing";
            case "const":
                var c = t.GetMembers(it.Name!).OfType<IFieldSymbol>().FirstOrDefault(f => f.IsConst);
                if (c == null) return "member-missing";
                return Convert.ToString(c.ConstantValue, CultureInfo.InvariantCulture) == it.Value ? null : "const-changed";
        }
        var members = Chain(t).SelectMany(x => x.GetMembers()).Where(m => m.MetadataName == it.Name).ToList();   // indexers: Name "this[]", MetadataName "Item"
        if (members.Count == 0) return "member-missing";
        return it.K switch
        {
            "field" => members.OfType<IFieldSymbol>().Any(f => Names.T(f.Type) == it.Ret) ? null : "signature-changed",
            "property" => members.OfType<IPropertySymbol>().Any(p => Names.T(p.Type) == it.Ret && p.Parameters.Select(Names.P).SequenceEqual(it.Params ?? [])) ? null : "signature-changed",
            "method" or "ctor" => members.OfType<IMethodSymbol>().Any(m => m.Arity == it.Arity && Names.T(m.ReturnType) == it.Ret && m.Parameters.Select(Names.P).SequenceEqual(it.Params ?? [])) ? null : "signature-changed",
            _ => "unknown-kind"
        };
    }

    static IEnumerable<INamedTypeSymbol> Chain(INamedTypeSymbol t)
    {
        if (t.TypeKind == TypeKind.Interface) { yield return t; yield break; }
        for (var c = t; c != null; c = c.BaseType) yield return c;
    }
}
