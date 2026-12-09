using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Per-instance host build. Altium loads the registered (shared) build of every instance; when this instance
/// has a host pin (<see cref="HostPinCore"/>), the registered build loads the pinned build from the admin-only
/// host-builds folder into its own load context and hands Altium that build's server module. Altium and .NET
/// assemblies resolve from the registered build's own context (the default one, or whichever context Altium loaded the
/// registered build into), so DXP types keep one identity. Only the copy in the <see cref="HostPinCore.PinContextName"/>
/// context is the pinned copy (HOSTPIN-NONDEFAULT). No pin: nothing changes. A pin that
/// cannot be loaded leaves the registered build running and is reported by <c>/v1/health</c> <c>host_build</c>
/// (doctor fails), never silently.</summary>
internal static class HostPin
{
    /// <summary>The Altium entry type of every Etch.Plugin build (the pinned build has the same one).</summary>
    private const string EntryType = $"{nameof(CSharpPlugin)}.PluginFactory";

    private static string? _error;

    private static AssemblyLoadContext OwnContext => AssemblyLoadContext.GetLoadContext(typeof(HostPin).Assembly) ?? AssemblyLoadContext.Default;

    private static string? OwnContextName => OwnContext.Name;

    /// <summary>The pinned build's server module, or null to run this (registered) build.</summary>
    internal static object? Redirect(IClient client)
    {
        if (!HostPinCore.ShouldRedirect(OwnContextName))
            return null;   // this is the pinned copy: never chain
        string id;
        Assembly? pinned = null;
        try { id = ServerConfig.InstanceId; }
        catch (Exception) { return null; }   // the registered build reports the bad instance id itself
        try
        {
            if (HostPinCore.Resolve(id, HostPinCore.PinRoot, HostPinCore.BuildRoot) is not { } resolved)
                return null;
            pinned = new PinLoadContext(resolved.Folder, OwnContext).LoadFromAssemblyPath(resolved.HostPath);
            var factory = pinned.GetType(EntryType, throwOnError: true)!; // etch-self-reflection
            var invoke = factory.GetMethod("InvokePluginFactory", BindingFlags.Instance | BindingFlags.Public) // etch-self-reflection
                ?? throw new InvalidOperationException("the pinned build has no PluginFactory.InvokePluginFactory");
            var module = invoke.Invoke(Activator.CreateInstance(factory), [client]) // etch-self-reflection
                ?? throw new InvalidOperationException("the pinned build returned no server module");
            // Only now is the pinned copy the host (HostPinCore.ActiveHosts): a failed start never counts.
            AppDomain.CurrentDomain.SetData(HostPinCore.ActiveDataKey, true);
            return module;
        }
        catch (Exception ex)
        {
            _error = (ex is TargetInvocationException { InnerException: { } inner } ? inner : ex).Message;
            if (pinned is not null)
                _error += AbandonPinned(pinned);
            return null;
        }
    }

    /// <summary>A pinned build whose start failed stays loaded (its load context cannot be unloaded) but must not keep the
    /// instance lease, the HTTP listener or the dispatch timer, or the registered build could not start. Asks the pinned
    /// copy to release them; a build without that hook (none is pinnable: the installer refuses pre-pin builds) is left as
    /// it is. Returns text appended to the load error, empty when the release worked.</summary>
    private static string AbandonPinned(Assembly pinned)
    {
        try
        {
            pinned.GetType("Etch.Plugin.AutomationModule", throwOnError: false) // etch-self-reflection
                ?.GetMethod(nameof(AutomationModule.AbandonFailedStart), BindingFlags.Static | BindingFlags.NonPublic) // etch-self-reflection
                ?.Invoke(null, null); // etch-self-reflection
            return "";
        }
        catch (Exception ex)
        {
            return "; releasing the failed pinned start also failed: " + (ex is TargetInvocationException { InnerException: { } inner } ? inner : ex).Message;
        }
    }

    /// <summary><c>/v1/health</c> <c>host_build</c>: the loaded build, where it came from, the registered build, this
    /// instance's pin (with the load error when it was not loaded) and the release pinned per instance.</summary>
    internal static object Health()
    {
        static string? Folder(Assembly? assembly)
        {
            try { return assembly is null ? null : Path.GetFileName(Path.GetDirectoryName(assembly.Location)); }
            catch (Exception) { return null; }
        }
        var registered = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(value =>
            value.GetName().Name == DialogRegistryLocator.HostAssemblyName && !HostPinCore.IsPinnedCopy(AssemblyLoadContext.GetLoadContext(value)?.Name));
        var pins = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        string? pinError = null;
        try
        {
            if (Directory.Exists(HostPinCore.PinRoot))
                foreach (var file in Directory.EnumerateFiles(HostPinCore.PinRoot, "*.json"))
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    if (id.Contains('.'))
                        continue;   // <id>.previous.json: rollback record, not a pin
                    try { pins[id] = HostPinCore.Parse(id, File.ReadAllBytes(file)).ReleaseId; }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        pins[id] = null;
                        if (id == ServerConfig.InstanceId) pinError = ex.Message;
                    }
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { pinError = ex.Message; }
        var hasPin = pins.TryGetValue(ServerConfig.InstanceId, out var ownPin);
        var loaded = Folder(typeof(HostPin).Assembly);
        var context = OwnContextName;
        var (pinLoaded, error) = HostPinCore.PinState(ownPin, loaded, context, pinError ?? _error);
        return new
        {
            release_id = loaded,
            version = typeof(HostPin).Assembly.GetName().Version?.ToString(),
            source = HostPinCore.HostSource(context),
            load_context = context,
            registered_release_id = Folder(registered),
            pin = hasPin || _error is not null
                ? new { release_id = ownPin, loaded = pinLoaded, error }
                : null,
            instance_pins = pins
        };
    }

    /// <summary>Resolves the pinned build's own assemblies (Etch.Plugin, Etch.ProviderData) from its folder; everything
    /// else (Altium, .NET) as the registered build sees it: from its own context, which falls back to the default one.</summary>
    private sealed class PinLoadContext(string folder, AssemblyLoadContext parent) : AssemblyLoadContext(HostPinCore.PinContextName, isCollectible: false)
    {
        private readonly AssemblyLoadContext _parent = parent;

        protected override Assembly? Load(AssemblyName name)
        {
            var file = Path.Combine(folder, name.Name + ".dll");
            if (name.Name is "Etch.Plugin" or "Etch.ProviderData")
                return File.Exists(file) ? LoadFromAssemblyPath(file) : null;
            return _parent == Default ? null : _parent.LoadFromAssemblyName(name);
        }
    }
}
