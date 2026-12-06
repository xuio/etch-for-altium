using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>One Altium API item of the embedded surface manifest (Etch.AltiumSurface.json.gz, format A).</summary>
internal sealed record SurfaceItem(string K, string? Asm, string? Type, string? Name, string[]? Params, string? Ret, string? Value, string? Iid, int Arity);

/// <summary>The per-action Altium surface manifest the build embeds in Etch.Plugin and Etch.Worker.</summary>
internal sealed record SurfaceManifest(string AltiumVersion, IReadOnlyDictionary<string, string> ModulesSha256, IReadOnlyList<SurfaceItem> Items,
    IReadOnlyDictionary<string, int[]> Actions, int[] Host, string Sha256)
{
    internal const string ResourceName = "Etch.AltiumSurface.json.gz";

    internal static SurfaceManifest? FromAssembly(Assembly assembly)
    {
        using var stream = assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
            return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return FromGzip(copy.ToArray());
    }

    internal static SurfaceManifest FromGzip(byte[] gz)
    {
        using var input = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress);
        using var json = new MemoryStream();
        input.CopyTo(json);
        return Parse(json.ToArray());
    }

    internal static SurfaceManifest Parse(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != "org.etch.altium-surface" || root.GetProperty("version").GetInt32() != 1)
            throw new InvalidDataException("not an org.etch.altium-surface version 1 document");
        static string? S(JsonElement e, string k) => e.TryGetProperty(k, out var v) ? v.GetString() : null;
        var compiled = root.GetProperty("compiled_against");
        return new SurfaceManifest(
            compiled.GetProperty("altium_version").GetString() ?? "unknown",
            compiled.GetProperty("modules_sha256").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal),
            root.GetProperty("items").EnumerateArray().Select(e => new SurfaceItem(e.GetProperty("k").GetString()!, S(e, "asm"), S(e, "type"), S(e, "name"),
                e.TryGetProperty("params", out var p) ? p.EnumerateArray().Select(x => x.GetString()!).ToArray() : null,
                S(e, "ret"), S(e, "value"), S(e, "iid"), e.TryGetProperty("arity", out var a) ? a.GetInt32() : 0)).ToArray(),
            root.GetProperty("actions").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(x => x.GetInt32()).ToArray(), StringComparer.Ordinal),
            root.GetProperty("host").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(json)).ToLowerInvariant());
    }
}

internal sealed record SurfaceReason(string K, string? Type, string? Name, string Why);

/// <summary>API state of one action: compatible | incompatible (reasons) | compatible-unverified (kinds the probe cannot check).</summary>
internal sealed record SurfaceVerdict(string State, IReadOnlyList<SurfaceReason> Reasons, IReadOnlyList<string> Unverified)
{
    internal static readonly SurfaceVerdict Compatible = new("compatible", [], []);
}

internal sealed record SurfaceProbeResult(IReadOnlyDictionary<string, SurfaceVerdict> Actions, SurfaceVerdict Host, long DurationMs);

/// <summary>Checks every manifest item against the running (or an offline metadata-loaded) Altium by CLR binding rules:
/// interface members bind on the exact referenced interface, class members search the base chain, constructors bind on
/// the exact type; enum members by name (values are looked up at run time); consts by value; COM interfaces by
/// GuidAttribute; P/Invoke entries by export. Items the probe cannot check (untyped reflection, process commands,
/// non-constant composites, bindings) make an action compatible-unverified, never incompatible. Interfaces etch
/// implements and the plugin's Altium base class are also checked for added abstract members, which a name check cannot
/// see (the CLR would refuse to load etch's type). A reflection failure while checking one item counts as unverified.</summary>
internal static class AltiumSurfaceProbe
{
    // Metadata of the accessible API only: protected members count (etch overrides ServerModule's), private and internal
    // members are dropped by Accessible() right after the lookup. Nothing found here is ever invoked.
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly; // public-member-reflection

    private static bool Accessible(MethodBase m) => m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly;
    private static bool Accessible(FieldInfo f) => f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly;
    private static bool Accessible(PropertyInfo p) => p.GetAccessors(true).Any(Accessible);
    private static readonly HashSet<string> UnverifiedKinds = new(StringComparer.Ordinal) { "reflect", "process", "binding" };

    /// <param name="manifest">The embedded surface manifest.</param>
    /// <param name="assembly">Altium assembly by simple name (null = not present).</param>
    /// <param name="export">P/Invoke export presence: true/false, or null when the library cannot be inspected (unverified).</param>
    internal static SurfaceProbeResult Run(SurfaceManifest manifest, Func<string, Assembly?> assembly, Func<string, string, bool?>? export = null)
    {
        var watch = Stopwatch.StartNew();
        var assemblies = new Dictionary<string, Assembly?>(StringComparer.Ordinal);
        var types = new Dictionary<(string, string), Type?>();
        Type? TypeOf(string asm, string name)
        {
            if (types.TryGetValue((asm, name), out var cached))
                return cached;
            if (!assemblies.TryGetValue(asm, out var a))
            {
                try { a = assembly(asm); } catch { a = null; }
                assemblies[asm] = a;
            }
            var lt = name.IndexOf('<');
            return types[(asm, name)] = a?.GetType(lt >= 0 ? name[..lt] : name, false);
        }
        var why = new string?[manifest.Items.Count];
        var unverified = new string?[manifest.Items.Count];
        for (var i = 0; i < manifest.Items.Count; i++)
        {
            var item = manifest.Items[i];
            try { (why[i], unverified[i]) = Check(item, TypeOf, export); }
            catch (Exception) { (why[i], unverified[i]) = (null, "probe-error"); }
        }
        var hostVerdict = Verdict(manifest, manifest.Host, why, unverified);
        var added = AddedAbstractMembers(manifest, TypeOf);
        if (added.Count > 0)
            hostVerdict = new SurfaceVerdict("incompatible", hostVerdict.Reasons.Concat(added).ToArray(), hostVerdict.Unverified);
        var actions = manifest.Actions.ToDictionary(pair => pair.Key, pair => Verdict(manifest, pair.Value, why, unverified), StringComparer.Ordinal);
        return new SurfaceProbeResult(actions, hostVerdict, watch.ElapsedMilliseconds);
    }

    private static SurfaceVerdict Verdict(SurfaceManifest manifest, int[] indexes, string?[] why, string?[] unverified)
    {
        var reasons = new List<SurfaceReason>();
        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var index in indexes.Distinct())
        {
            var item = manifest.Items[index];
            if (why[index] is { } w)
                reasons.Add(new SurfaceReason(item.K, item.Type, item.Name, w));
            else if (unverified[index] is { } u)
                kinds.Add(u);
        }
        if (reasons.Count > 0)
            return new SurfaceVerdict("incompatible", reasons, kinds.ToArray());
        return kinds.Count > 0 ? new SurfaceVerdict("compatible-unverified", [], kinds.ToArray()) : SurfaceVerdict.Compatible;
    }

    /// <summary>(why, unverified kind) of one item; both null = compatible.</summary>
    private static (string?, string?) Check(SurfaceItem item, Func<string, string, Type?> typeOf, Func<string, string, bool?>? export)
    {
        if (UnverifiedKinds.Contains(item.K))
            return (null, item.K);
        if (item.K == "composite")
            return (null, item.Name == "*" ? "composite" : null);
        if (item.K == "pinvoke")
        {
            if (export is null || item.Asm is null || item.Name is null)
                return (null, null);
            return export(item.Asm, item.Name) switch { true => (null, null), false => ("export-missing", null), null => (null, "pinvoke") };
        }
        if (item.Asm is null || item.Type is null || item.Type == "*" || item.Name == "*")
            return item.Type == "*" || item.Name == "*" ? (null, "reflect") : ("type-missing", null);
        var type = typeOf(item.Asm, item.Type);
        if (type is null)
            return ("type-missing", null);
        switch (item.K)
        {
            case "type":
                return (null, null);
            case "qi":
                var guid = type.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType.Name == "GuidAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;
                return (string.Equals(guid, item.Iid, StringComparison.OrdinalIgnoreCase) ? null : "iid-changed", null);
            case "enum-name":
                return (type.GetField(item.Name!, BindingFlags.Public | BindingFlags.Static) is null ? "enum-member-missing" : null, null);
            case "const":
                var constant = type.GetField(item.Name!, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (constant is null || !constant.IsLiteral)
                    return ("member-missing", null);
                return (Convert.ToString(constant.GetRawConstantValue(), CultureInfo.InvariantCulture) == item.Value ? null : "const-changed", null);
            case "ctor":
                var ctors = type.GetConstructors(All).Where(Accessible).ToArray();
                if (ctors.Length == 0)
                    return ("member-missing", null);
                return (ctors.Any(c => Params(c.GetParameters()).SequenceEqual(item.Params ?? [])) ? null : "signature-changed", null);
        }
        var chain = Chain(type).ToArray();
        switch (item.K)
        {
            case "field":
                var fields = chain.Select(t => t.GetField(item.Name!, All)).Where(f => f is not null && Accessible(f)).ToArray();
                if (fields.Length == 0)
                    return ("member-missing", null);
                return (fields.Any(f => Fmt(f!.FieldType) == item.Ret) ? null : "signature-changed", null);
            case "property":
                var properties = chain.SelectMany(t => t.GetProperties(All)).Where(p => p.Name == item.Name && Accessible(p)).ToArray();
                if (properties.Length == 0)
                    return ("member-missing", null);
                return (properties.Any(p => Fmt(p.PropertyType) == item.Ret && Params(p.GetIndexParameters()).SequenceEqual(item.Params ?? [])) ? null : "signature-changed", null);
            case "method":
                var methods = chain.SelectMany(t => t.GetMethods(All)).Where(m => m.Name == item.Name && Accessible(m)).ToArray();
                if (methods.Length == 0)
                    return ("member-missing", null);
                return (methods.Any(m => (m.IsGenericMethodDefinition ? m.GetGenericArguments().Length : 0) == item.Arity && Fmt(m.ReturnType) == item.Ret
                    && Params(m.GetParameters()).SequenceEqual(item.Params ?? [])) ? null : "signature-changed", null);
        }
        return (null, "unknown-kind");
    }

    /// <summary>Abstract members of the host interfaces and the Altium base class that the manifest does not list: an
    /// interface member Altium added (or a new abstract base member) that etch does not implement.</summary>
    private static List<SurfaceReason> AddedAbstractMembers(SurfaceManifest manifest, Func<string, string, Type?> typeOf)
    {
        var reasons = new List<SurfaceReason>();
        var host = manifest.Host.Select(i => manifest.Items[i]).ToArray();
        foreach (var group in host.Where(i => i.K is "qi" or "type" && i.Asm is not null && i.Type is not null).GroupBy(i => (i.Asm!, i.Type!)))
        {
            Type? type;
            try { type = typeOf(group.Key.Item1, group.Key.Item2); } catch { continue; }
            if (type is null || !(type.IsInterface || type.IsAbstract))
                continue;
            var listed = host.Where(i => i.Type == group.Key.Item2).ToArray();
            bool Covered(MethodInfo m)
            {
                if (m.IsSpecialName && (m.Name.StartsWith("get_", StringComparison.Ordinal) || m.Name.StartsWith("set_", StringComparison.Ordinal)))
                    return listed.Any(i => i.K == "property" && i.Name == m.Name[4..]) || listed.Any(i => i.K == "method" && i.Name == m.Name);
                return listed.Any(i => i.K == "method" && i.Name == m.Name && Params(m.GetParameters()).SequenceEqual(i.Params ?? []));
            }
            IEnumerable<MethodInfo> methods;
            try { methods = (type.IsInterface ? [type] : Chain(type)).SelectMany(t => t.GetMethods(All)).Where(m => m.IsAbstract && Accessible(m)).ToArray(); }
            catch { continue; }
            foreach (var method in methods.Where(m => !Covered(m)))
                reasons.Add(new SurfaceReason("method", Fmt(method.DeclaringType!), method.Name, "interface-member-added"));
        }
        return reasons;
    }

    private static IEnumerable<Type> Chain(Type type)
    {
        if (type.IsInterface) { yield return type; yield break; }
        for (var current = type; current is not null; current = current.BaseType)
            yield return current;
    }

    private static IEnumerable<string> Params(ParameterInfo[] parameters) => parameters.Select(p => Fmt(p.ParameterType));

    /// <summary>The manifest's textual type format (tools/AltiumSurface Names.T): namespace + nested '+' + metadata name,
    /// generic arguments in &lt;&gt;, arrays [] / [,], pointers *, by-ref &amp;, type parameters !N / !!N.</summary>
    internal static string Fmt(Type type)
    {
        if (type.IsByRef) return Fmt(type.GetElementType()!) + "&";
        if (type.IsArray) { var rank = type.GetArrayRank(); return Fmt(type.GetElementType()!) + (rank == 1 && type.IsSZArray ? "[]" : "[" + new string(',', rank - 1) + "]"); }
        if (type.IsPointer) return Fmt(type.GetElementType()!) + "*";
        if (type.IsGenericParameter) return (type.DeclaringMethod is not null ? "!!" : "!") + type.GenericParameterPosition;
        if (type.IsConstructedGenericType) return Fmt(type.GetGenericTypeDefinition()) + "<" + string.Join(",", type.GetGenericArguments().Select(Fmt)) + ">";
        var chain = new List<string>();
        for (var current = type; current is not null; current = current.IsNested ? current.DeclaringType : null)
            chain.Insert(0, current.Name);
        return (string.IsNullOrEmpty(type.Namespace) ? "" : type.Namespace + ".") + string.Join("+", chain);
    }
}
