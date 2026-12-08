using System.Runtime.InteropServices;
using DXP;

// Altium's managed loader resolves this conventional fully-qualified name.
// Keep the implementation itself in Etch.Plugin.
namespace CSharpPlugin;

/// <summary>The conventional Altium managed server entry point.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class PluginFactory
{
    /// <summary>Creates the server module for Altium's client host.</summary>
    /// <remarks>An instance with a host pin runs its own host build: see <see cref="Etch.Plugin.HostPin"/>.</remarks>
    public object InvokePluginFactory(IClient client) => Etch.Plugin.HostPin.Redirect(client) ?? new Etch.Plugin.AutomationModule(client);
}
