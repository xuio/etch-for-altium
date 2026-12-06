using System.Collections.Concurrent;
using System.Reflection;

namespace Etch.Plugin;

/// <summary>
/// Altium enum values looked up by member name at run time, never baked into etch at compile time.
/// <para>
/// C# folds an enum member reference (<c>PCB.TV6_Layer.eV6_TopLayer</c>) into an integer constant at every use site,
/// so a build compiled against one Altium release keeps the old numbers when a later release renumbers the enum
/// (AD26.10 renumbered 48 <c>TWorkspaceObjectId</c> values; 26.12 shifted <c>Rt_Schematic.TObjectAttribute</c>).
/// Here the member is named by a string and resolved against the Altium assembly that is actually loaded: the
/// generic argument binds to the running Altium type, and its public static fields carry the running values.
/// </para>
/// <para>
/// Write the member name as a string literal (<c>AltiumEnum.Value&lt;PCB.TV6_Layer&gt;("eV6_TopLayer")</c>): the
/// build-time surface manifest records the literal as an <c>enum-name</c> item, and the start-up probe reports a
/// missing member as <c>enum-member-missing</c>. The ETCH001 analyzer rejects a direct Altium enum member reference.
/// </para>
/// <para>
/// Each enum type is reflected once per process (<see cref="Cache{TEnum}"/>); a lookup after that is one
/// reference-keyed dictionary probe for literal names. Hoist a lookup out of a hot loop into a local when the loop
/// runs per primitive.
/// </para>
/// </summary>
public static class AltiumEnum
{
    /// <summary>The running value of <typeparamref name="TEnum"/>.<paramref name="name"/>; throws
    /// <see cref="AltiumEnumMemberMissingException"/> when the loaded Altium has no such member.</summary>
    public static TEnum Value<TEnum>(string name) where TEnum : struct, Enum
        => Cache<TEnum>.TryGet(name, out var value) ? value : throw new AltiumEnumMemberMissingException(typeof(TEnum), name);

    /// <summary>The running value of the member, or false when the loaded Altium has no such member.</summary>
    public static bool TryValue<TEnum>(string name, out TEnum value) where TEnum : struct, Enum => Cache<TEnum>.TryGet(name, out value);

    /// <summary>True when <paramref name="value"/> (read from Altium) is the member <paramref name="name"/> of the running
    /// Altium. A missing member throws, like <see cref="Value{TEnum}"/>.</summary>
    public static bool Is<TEnum>(TEnum value, string name) where TEnum : struct, Enum
        => EqualityComparer<TEnum>.Default.Equals(value, Value<TEnum>(name));

    /// <summary>True when <paramref name="value"/> is any of the named members.</summary>
    public static bool IsAny<TEnum>(TEnum value, params string[] names) where TEnum : struct, Enum
    {
        foreach (var name in names)
            if (Is(value, name)) return true;
        return false;
    }

    /// <summary>The member name of a value read from Altium (the first declared member when several share the value),
    /// or null for a value that names no member (a combination of flags or an unknown number). Switch on this name
    /// instead of on baked case labels.</summary>
    public static string? NameOf<TEnum>(TEnum value) where TEnum : struct, Enum => Cache<TEnum>.NameOf(value);

    /// <summary>The member name of a raw number read from Altium (for example <c>Internal_GetState_ObjectID()</c>), or
    /// null. etch writes this name as the <c>*_kind</c> field next to every persisted or returned Altium enum number.</summary>
    public static string? KindName<TEnum>(long value) where TEnum : struct, Enum
        => Cache<TEnum>.NameOf((TEnum)Enum.ToObject(typeof(TEnum), value));

    /// <summary>
    /// Reads an Altium enum value that etch wrote to a file or a client sent back: the member name
    /// (<see cref="AltiumKindInput.Name"/>, the <c>*_kind</c> field) wins, because a later Altium may renumber the enum. The number is
    /// used only when the input carries no name (files written before names existed). A name the running Altium does not
    /// know is an error (<c>ALTIUM_KIND_UNKNOWN</c>); etch never falls back to a number that may come from another numbering.
    /// When both are present and the number matches a different member of the running Altium, the number is ignored:
    /// that is what a renumbered Altium looks like, and the name is the only field that survives it.
    /// </summary>
    /// <remarks>The name arrives as data (<see cref="AltiumKindInput"/>), so it is not an <c>enum-name</c> surface item:
    /// any member may arrive, and one this Altium lacks fails that input (422), not the action (409).</remarks>
    public static TEnum ReadKind<TEnum>(AltiumKindInput input) where TEnum : struct, Enum
    {
        var (name, number, field) = input;
        if (name is not null)
            return Cache<TEnum>.TryGet(name, out var named) ? named : throw new AltiumKindException(field, AltiumKindException.Unknown,
                $"{field} '{name}' is not a member of {typeof(TEnum).FullName} in the running Altium.");
        if (number is long raw)
            return (TEnum)Enum.ToObject(typeof(TEnum), raw);
        throw new AltiumKindException(field, AltiumKindException.Required, $"{field} needs a member name (or, deprecated, a number).");
    }

    /// <summary>The <see cref="AltiumEnumMemberMissingException"/> inside <paramref name="error"/> (also when wrapped
    /// by a type initializer or a reflection call), or null.</summary>
    public static AltiumEnumMemberMissingException? FindMissing(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
            if (current is AltiumEnumMemberMissingException missing) return missing;
        return null;
    }

    /// <summary>Number of enum types reflected so far in this process (each type once).</summary>
    public static int ReflectedTypeCount => _reflectedTypeCount;

    private static int _reflectedTypeCount;

    private static class Cache<TEnum> where TEnum : struct, Enum
    {
        private static readonly Dictionary<string, TEnum> ByName = new(StringComparer.Ordinal);
        private static readonly Dictionary<TEnum, string> ByValue = new();
        // String literals are interned, so the same call site always passes the same string instance: a reference-keyed
        // probe skips hashing the characters. Other strings fall back to the ordinal table.
        private static readonly ConcurrentDictionary<string, TEnum> ByReference = new(ReferenceEqualityComparer.Instance);

        static Cache()
        {
            // Declaration order: the first member wins NameOf when several members share one value.
            foreach (var field in typeof(TEnum).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.GetValue(null) is not TEnum value) continue;
                ByName[field.Name] = value;
                ByValue.TryAdd(value, field.Name);
            }
            Interlocked.Increment(ref _reflectedTypeCount);
        }

        public static bool TryGet(string name, out TEnum value)
        {
            if (ByReference.TryGetValue(name, out value)) return true;
            if (!ByName.TryGetValue(name, out value)) return false;
            if (string.IsInterned(name) is { } interned && ReferenceEquals(interned, name)) ByReference.TryAdd(name, value);
            return true;
        }

        public static string? NameOf(TEnum value) => ByValue.TryGetValue(value, out var name) ? name : null;
    }
}

/// <summary>An Altium enum value as a file or request carries it: the member name (<c>*_kind</c>), the number, and the
/// field name for errors.</summary>
public readonly record struct AltiumKindInput(string? Name, long? Number, string Field);

/// <summary>An Altium enum field in a file or request that cannot be read by name (HTTP 422).</summary>
public sealed class AltiumKindException(string field, string code, string message) : InvalidOperationException(message)
{
    /// <summary>The name is not a member of the enum in the running Altium.</summary>
    public const string Unknown = "ALTIUM_KIND_UNKNOWN";
    /// <summary>Neither a name nor a number was given.</summary>
    public const string Required = "ALTIUM_KIND_REQUIRED";
    /// <summary>HTTP status of the failed request.</summary>
    public const int HttpStatus = 422;

    /// <summary>The field that was read.</summary>
    public string Field { get; } = field;
    /// <summary><see cref="Unknown"/> or <see cref="Required"/>.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// The running Altium has no member of this name in this enum type (Altium renamed or removed it). The action that
/// needs it cannot run on this Altium: the start-up probe hides it (<c>enum-member-missing</c>), and a call that
/// still reaches the lookup fails with 409 <c>ALTIUM_SURFACE_INCOMPATIBLE</c>.
/// </summary>
public sealed class AltiumEnumMemberMissingException(Type enumType, string member)
    : InvalidOperationException($"The running Altium has no enum member {enumType.FullName}.{member} (enum-member-missing); this action is incompatible with this Altium version.")
{
    /// <summary>Error code of the job or request that hit the missing member.</summary>
    public const string Code = "ALTIUM_SURFACE_INCOMPATIBLE";
    /// <summary>Probe reason (<c>why</c>) for a missing enum member.</summary>
    public const string Why = "enum-member-missing";
    /// <summary>HTTP status of the failed request.</summary>
    public const int HttpStatus = 409;

    /// <summary>Full name of the Altium enum type.</summary>
    public string EnumType { get; } = enumType.FullName ?? enumType.Name;
    /// <summary>The member name that was looked up.</summary>
    public string Member { get; } = member;

    /// <summary>Error details in the probe's reason shape.</summary>
    public object Details => new { reasons = new[] { new { k = "enum-name", type = EnumType, name = Member, why = Why } } };
}
