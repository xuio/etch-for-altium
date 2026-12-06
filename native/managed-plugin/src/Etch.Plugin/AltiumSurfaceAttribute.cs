namespace Etch.Plugin;

/// <summary>Names the Altium member that this member reaches through reflection with a name that is not a compile-time
/// constant (for example a property name chosen at run time). The build-time Altium surface manifest records it as a
/// reflect item; without the annotation such a reflection call fails the build. "*" stands for an untyped COM object.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = true, Inherited = false)]
internal sealed class AltiumSurfaceAttribute(string type, string member) : Attribute
{
    public string Type { get; } = type;
    public string Member { get; } = member;
}
