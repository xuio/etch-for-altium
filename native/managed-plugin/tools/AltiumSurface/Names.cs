using Microsoft.CodeAnalysis;

namespace Etch.AltiumSurface;

/// <summary>One textual type format, shared with the runtime probe (reflection side): namespace + nested '+' + metadata
/// name (generic arity as `N), arrays [] / [,], pointers *, by-ref &amp;, type parameters !N (type) / !!N (method).</summary>
public static class Names
{
    public static string T(ITypeSymbol t) => t switch
    {
        IArrayTypeSymbol a => T(a.ElementType) + (a.Rank == 1 ? "[]" : "[" + new string(',', a.Rank - 1) + "]"),
        IPointerTypeSymbol p => T(p.PointedAtType) + "*",
        ITypeParameterSymbol tp => (tp.TypeParameterKind == TypeParameterKind.Method ? "!!" : "!") + tp.Ordinal,
        INamedTypeSymbol n when n.IsGenericType && !n.IsDefinition => T(n.OriginalDefinition) + "<" + string.Join(",", n.TypeArguments.Select(T)) + ">",
        INamedTypeSymbol n => Def(n),
        IDynamicTypeSymbol => "System.Object",
        _ => t.ToDisplayString()
    };

    static string Def(INamedTypeSymbol n)
    {
        var chain = new List<string>();
        for (var c = n; c != null; c = c.ContainingType) chain.Insert(0, c.MetadataName);
        var ns = n.ContainingNamespace is { IsGlobalNamespace: false } x ? x.ToDisplayString() + "." : "";
        return ns + string.Join("+", chain);
    }

    public static string P(IParameterSymbol p) => T(p.Type) + (p.RefKind != RefKind.None ? "&" : "");

    /// <summary>Call-graph node key of a source symbol: declaring type, metadata name, arity, parameter types and kind.
    /// The declaring type is part of the key: two types with a same-named member are two nodes.</summary>
    public static string Key(ISymbol s)
    {
        var d = s.OriginalDefinition;
        var type = d.ContainingType is { } ct ? T(ct) : "";
        var sig = d is IMethodSymbol m ? "`" + m.Arity + "(" + string.Join(",", m.Parameters.Select(P)) + ")"
            : d is IPropertySymbol { Parameters.Length: > 0 } ip ? "[" + string.Join(",", ip.Parameters.Select(P)) + "]" : "";
        return type + "::" + d.MetadataName + sig + "#" + d.Kind;
    }
}
