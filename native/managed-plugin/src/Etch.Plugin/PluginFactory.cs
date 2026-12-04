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
    public object InvokePluginFactory(IClient client) => new Etch.Plugin.AutomationModule(client);
}
