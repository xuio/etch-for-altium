using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Table of dynamically resolved Altium bindings (<c>config/native-bindings.json</c>, embedded).
/// The build entry is selected by the running Altium version (X2.exe file version), and every
/// operation is then bound to the exact SHA-256 of its module file, so a different binary of the
/// same version resolves nothing. The resolver never guesses or scans.
/// <para>Every entry is classified <c>CORE</c> (exact public .NET signature, DispId or declared
/// export) or <c>OPTIONAL-RE</c> (reverse-engineered: fixed RVA/layout, undeclared export,
/// internal type). OPTIONAL-RE entries resolve only when the build includes the
/// <c>OptionalRe/</c> module (MSBuild <c>EtchOptionalRe</c>, default on), which implements
/// <c>RegisterOptionalRe</c>; a public build without it reports them unavailable.</para>
/// </summary>
internal static partial class NativeBindings
{
    internal const string Core = "CORE";
    internal const string OptionalRe = "OPTIONAL-RE";
    private const string BindingsResource = "Etch.NativeBindings.json";

    /// <summary>A resolved declaration. <see cref="Source"/> says where it came from (<see cref="NativeBindingsCore.Sources"/>);
    /// an <c>automatic</c> entry has no pinned module hash: its exact name/signature check on the running module is the proof.</summary>
    internal sealed record Entry(string Operation, string StabilityClass, string Classification, string Module, string ModuleSha256, JsonElement Binding,
        string Source = NativeBindingsCore.Sources.Embedded)
    {
        internal bool Automatic => Source == NativeBindingsCore.Sources.Automatic;

        internal JsonElement Resolution => Binding.GetProperty("resolution");
    }

    internal sealed record DeclaredMethod(Type Type, string Name, string ResultField);

    private sealed record Table(string AltiumVersion, string? BuildKey, bool BuildFound, IReadOnlyDictionary<string, string> ModuleHashes, IReadOnlyDictionary<string, Entry> Operations,
        string Source, IReadOnlyDictionary<string, string> Off, IReadOnlyDictionary<string, Entry> Pending, object? Update, object? Discovery)
    {
        /// <summary>Exact embedded build, or an unknown build that resolves through the newest embedded build's declarations.</summary>
        internal bool Usable => BuildFound || Source == NativeBindingsCore.Sources.Automatic;
    }

    // Parsed once and re-read only after a verified update or a discovery run changed the local data.
    private static Lazy<Table> loaded = new(Load);

    private static void Reload() => Interlocked.Exchange(ref loaded, new Lazy<Table>(Load));
    private static readonly ConcurrentDictionary<(string Path, long Length, DateTime WrittenUtc), string> ModuleHashes = new();

    /// <summary>S1/S4 verification, present only in builds that include the private overlay.</summary>
    internal static IOptionalNativeResolver? OptionalResolver => ReOverlay.Current?.NativeResolver;

    internal static bool OptionalReInBuild => OptionalResolver is not null;

    /// <summary>The declared entry for <paramref name="operation"/> on this exact build. Throws when the
    /// build or operation is undeclared, or when an OPTIONAL-RE entry is used without the module.</summary>
    internal static Entry Require(string operation)
    {
        var table = Current;
        if (!table.Usable || !table.Operations.TryGetValue(operation, out var entry))
        {
            // A self-discovered entry that is not yet validated is usable only inside its live validation run.
            if (openRun is { } run && table.Pending.TryGetValue(operation, out var pending))
                return BeginAttempt(run, pending);
            throw new ApiException(409, "NATIVE_BINDING_DECLARATION_MISSING", operation,
                new { altium_version = table.AltiumVersion, source = table.Source, off_reason = table.Off.GetValueOrDefault(operation) });
        }
        if (entry.Classification == OptionalRe && !OptionalReInBuild)
            throw new ApiException(501, "OPTIONAL_RE_NOT_IN_BUILD", "This etch build excludes reverse-engineered native routes.", new { operation });
        return entry;
    }

    /// <summary>The managed methods an S3 entry declares, located among the loaded assemblies.</summary>
    internal static DeclaredMethod[] DeclaredMethods(string operation)
    {
        var entry = Require(operation);
        if (entry.StabilityClass != "S3")
            throw new ApiException(409, "NATIVE_BINDING_CLASS_MISMATCH", operation, new { expected = "S3", actual = entry.StabilityClass });
        return Rows(entry.Resolution).Select(row =>
        {
            var typeName = row.GetProperty("type").GetString() ?? "";
            var type = FindLoadedType(typeName) ?? throw new ApiException(409, "NATIVE_BINDING_TYPE_MISSING", typeName);
            var name = row.GetProperty("method").GetString() ?? "";
            return new DeclaredMethod(type, name, row.TryGetProperty("result_field", out var field) ? field.GetString() ?? name : name);
        }).ToArray();
    }

    /// <summary>The single exact public instance method of a non-composite S3 entry, bound to the
    /// declared module hash and full signature (the caller cannot pick another overload).</summary>
    internal static MethodInfo ExactInstanceMethod(string operation)
    {
        var entry = Require(operation);
        if (entry.StabilityClass != "S3" || entry.Resolution.TryGetProperty("methods", out _))
            throw new ApiException(409, "NATIVE_BINDING_CLASS_OR_COMPOSITE_UNSUPPORTED", operation);
        var declared = DeclaredMethods(operation).Single();
        var path = declared.Type.Assembly.Location;
        if (!Path.GetFileName(path).Equals(entry.Module, StringComparison.OrdinalIgnoreCase) || (!entry.Automatic && ModuleHash(path) != entry.ModuleSha256))
            throw new ApiException(409, "NATIVE_BINDING_LOADED_MODULE_MISMATCH", operation);
        var expected = entry.Resolution.GetProperty("parameters").EnumerateArray().Select(value => value.GetString()).ToArray();
        return declared.Type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).SingleOrDefault(value =>
            value.Name == declared.Name && value.ReturnType.FullName == entry.Resolution.GetProperty("returns").GetString() &&
            value.GetParameters().Select(parameter => parameter.ParameterType.FullName).SequenceEqual(expected))
            ?? throw new ApiException(409, "NATIVE_BINDING_EXACT_INSTANCE_SIGNATURE_MISSING", operation);
    }

    /// <summary>A declared structure-layout offset of an entry.</summary>
    internal static int DeclaredLayout(string operation, string field) =>
        Require(operation).Resolution.GetProperty("layout").GetProperty(field).GetInt32();

    /// <summary>Throw unless every operation resolves on the running module set (presence only; nothing is invoked).</summary>
    internal static void RequireOperations(IClient client, params string[] operations)
    {
        var results = operations.Select(operation => Check(client, operation)).ToArray();
        if (results.Any(value => value.Status != "ok"))
            throw new ApiException(409, "NATIVE_BINDING_PRESENCE_REQUIRED", "Every requested native operation must resolve on the exact running module set before invocation.", results);
    }

    /// <summary><c>system.native_bindings.status</c>: presence-only report of every (or the requested) declared operation.</summary>
    internal static object Status(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.native_bindings.status params", "operations", "artifact_path", "discover");
        object? discovery = null;
        if (parameters.TryGetProperty("discover", out var discover) && discover.ValueKind == JsonValueKind.True)
            discovery = Discover();
        var table = Current;
        var requested = parameters.TryGetProperty("operations", out _)
            ? JsonFields.Strings(parameters, "operations").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            : table.Operations.Keys.Order(StringComparer.Ordinal).ToArray();
        var results = table.Usable ? requested.Select(operation => Check(client, operation)).ToArray() : [];
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.altium-native-binding-resolution",
            version = "2.0.0",
            altium_version = table.AltiumVersion,
            table_build = table.BuildKey,
            table_build_found = table.BuildFound,
            table_source = table.Source,
            summary = Summary(),
            re_overlay = ReOverlay.Status,
            operations = results,
            off = table.Off,
            pending_validation = table.Pending.Keys.Order(StringComparer.Ordinal).ToArray(),
            signed_update = table.Update,
            self_discovery = table.Discovery,
            discovery_run = discovery,
            status = !table.Usable ? "missing" : results.All(value => value.Status == "ok") ? "ok"
                : results.Any(value => value.Status == "mismatch") ? "mismatch" : "missing",
            invoked_native_operation = false,
            authority = "running Altium version selects the build entry; exact module hashes; exact managed signatures/DispIds/IIDs; OPTIONAL-RE entries come from and verify through the private overlay only; an unknown build resolves S1-S3 by exact name/signature, S4 from a validated self-discovery or a verified signed update, else off"
        });
    }

    internal sealed record CheckResult(string Operation, string StabilityClass, string Classification, string Status, string Reason, string? ModulePath, string? ModuleSha256,
        string Source = NativeBindingsCore.Sources.Embedded);

    private static CheckResult Check(IClient client, string operation)
    {
        var table = Current;
        if (!table.Usable || !table.Operations.TryGetValue(operation, out var entry))
            return new(operation, "", "", table.Off.ContainsKey(operation) ? "off" : "missing",
                table.Off.GetValueOrDefault(operation) ?? "Operation is absent from this exact build entry.", null, null, NativeBindingsCore.Sources.Off);
        if (entry.Classification == OptionalRe && OptionalResolver is null)
            return new(operation, entry.StabilityClass, entry.Classification, "unavailable", "This build excludes the OPTIONAL-RE module.", null, null);
        var path = ModulePath(client, entry);
        if (path is null || !File.Exists(path))
            return new(operation, entry.StabilityClass, entry.Classification, "missing", "Module is not present at the declared locator.", path, null);
        var hash = ModuleHash(path);
        if (!entry.Automatic && !hash.Equals(entry.ModuleSha256, StringComparison.OrdinalIgnoreCase))
            return new(operation, entry.StabilityClass, entry.Classification, "mismatch", $"Module hash differs: expected {entry.ModuleSha256}, actual {hash}.", path, hash);
        // Some routes depend on further modules (for example a factory and the assembly of its result type).
        if (entry.Binding.TryGetProperty("required_modules", out var required))
            foreach (var name in required.EnumerateArray().Select(value => value.GetString() ?? ""))
            {
                var dependency = Path.Combine(Path.GetDirectoryName(path)!, name);
                var expected = table.ModuleHashes.GetValueOrDefault(name, "");
                if (!File.Exists(dependency) || (!entry.Automatic && !ModuleHash(dependency).Equals(expected, StringComparison.OrdinalIgnoreCase)))
                    return new(operation, entry.StabilityClass, entry.Classification, "mismatch", $"Required module {name} is missing or differs from the declared hash.", path, hash);
            }
        try
        {
            var (status, reason) = entry.StabilityClass switch
            {
                "S3" => CheckManaged(entry),
                "S1" or "S4" when OptionalResolver is not null => OptionalResolver.Check(entry, path, hash),
                "S1" or "S4" => ("unavailable", "S1/S4 verification lives in the OPTIONAL-RE module."),
                "S2" => ("missing", "S2 needs a live target object; the table declares no S2 target factory."),
                _ => ("mismatch", "Unsupported stability class; S5 scans are never performed.")
            };
            return new(operation, entry.StabilityClass, entry.Classification, status, reason, path, hash, entry.Source);
        }
        catch (Exception error) when (error is ApiException or InvalidOperationException or KeyNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            return new(operation, entry.StabilityClass, entry.Classification, "mismatch", error.GetType().Name + ": " + error.Message, path, hash, entry.Source);
        }
    }

    private static (string Status, string Reason) CheckManaged(Entry entry)
    {
        var verified = new List<string>();
        foreach (var row in Rows(entry.Resolution))
        {
            var typeName = row.GetProperty("type").GetString() ?? "";
            var methodName = row.GetProperty("method").GetString() ?? "";
            var type = FindLoadedType(typeName);
            if (type is null)
                return ("missing", $"Managed type {typeName} is not loaded.");
            var parameterNames = row.GetProperty("parameters").EnumerateArray().Select(value => value.GetString() ?? "").ToArray();
            var method = type.GetMethods().Where(value => value.Name == methodName).SingleOrDefault(value =>
                value.GetParameters().Select(parameter => parameter.ParameterType.FullName ?? parameter.ParameterType.Name).SequenceEqual(parameterNames, StringComparer.Ordinal));
            if (method is null)
                return ("missing", $"Exact method {typeName}.{methodName}({string.Join(",", parameterNames)}) is absent.");
            var expectedReturn = row.GetProperty("returns").GetString() ?? "";
            var actualReturn = method.ReturnType.FullName ?? method.ReturnType.Name;
            var expectedDispId = row.TryGetProperty("disp_id", out var dispId) ? (int?)dispId.GetInt32() : null;
            var actualDispId = method.GetCustomAttribute<DispIdAttribute>()?.Value;
            if (actualReturn != expectedReturn || actualDispId != expectedDispId)
                return ("mismatch", $"{typeName}.{methodName}: expected return/DispId {expectedReturn}/{expectedDispId}; observed {actualReturn}/{actualDispId?.ToString() ?? "none"}.");
            if (row.TryGetProperty("interface_iid", out var iid) &&
                (!type.IsInterface || type.GUID != Guid.Parse(iid.GetString()!) || type.GetCustomAttribute<InterfaceTypeAttribute>()?.Value != ComInterfaceType.InterfaceIsIUnknown))
                return ("mismatch", $"{typeName}: declared IUnknown interface identity differs.");
            verified.Add($"{typeName}.{methodName}/{actualDispId}");
        }
        return ("ok", "Exact managed signatures and DispIds are present: " + string.Join(", ", verified) + ".");
    }

    /// <summary>The module an entry lives in: next to a named server's executable, or Altium's System folder.</summary>
    internal static string? ModulePath(IClient client, Entry entry)
    {
        if (entry.Binding.TryGetProperty("module_locator", out var locator))
        {
            var serverName = locator.GetProperty("server").GetString() ?? "";
            _ = client.StartServer(serverName);
            var server = IClientHelper.GetServerRecordByName(client, serverName);
            return server is null ? null : Path.Combine(Path.GetDirectoryName(server.GetExePath())!, locator.GetProperty("sibling").GetString() ?? entry.Module);
        }
        return Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "System", entry.Module);
    }

    /// <summary>SHA-256 of a module file, cached per path, length and write time (modules are large).</summary>
    internal static string ModuleHash(string path)
    {
        var info = new FileInfo(path);
        return ModuleHashes.GetOrAdd((info.FullName.ToUpperInvariant(), info.Length, info.LastWriteTimeUtc), _ =>
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        });
    }

    private static JsonElement[] Rows(JsonElement resolution) =>
        resolution.TryGetProperty("methods", out var methods) ? methods.EnumerateArray().ToArray() : [resolution];

    private static Type? FindLoadedType(string typeName) =>
        AppDomain.CurrentDomain.GetAssemblies().Select(value => value.GetType(typeName, false, false)).FirstOrDefault(value => value is not null);

    private static Table Load()
    {
        // Numeric parts only: the display string of the version resource is not normative.
        var file = System.Diagnostics.FileVersionInfo.GetVersionInfo(Environment.ProcessPath!);
        var version = $"{file.FileMajorPart}.{file.FileMinorPart}.{file.FileBuildPart}.{file.FilePrivatePart}";
        using var document = JsonDocument.Parse(ReadResource(typeof(NativeBindings).Assembly, BindingsResource));
        var builds = document.RootElement.GetProperty("builds").EnumerateObject()
            .Where(value => value.Value.GetProperty("altium_version").GetString() == version).ToArray();
        if (builds.Length > 1)
            throw new InvalidDataException("NATIVE_BINDING_BUILD_AMBIGUOUS: " + version);
        if (builds.Length == 0)
            return LoadUnknown(version, document.RootElement);
        var build = builds[0].Value;
        var modules = build.GetProperty("modules");
        var operations = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var operation in build.GetProperty("operations").EnumerateObject())
        {
            var value = operation.Value;
            var module = value.GetProperty("module").GetString() ?? throw new InvalidDataException("NATIVE_BINDING_MODULE_MISSING: " + operation.Name);
            var classification = value.GetProperty("classification").GetString();
            if (classification is not (Core or OptionalRe))
                throw new InvalidDataException("NATIVE_BINDING_CLASSIFICATION_INVALID: " + operation.Name);
            operations[operation.Name] = new(operation.Name, value.GetProperty("class").GetString() ?? "", classification, module,
                modules.GetProperty(module).GetString() ?? "", value.Clone());
        }
        var moduleHashes = modules.EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetString() ?? "", StringComparer.OrdinalIgnoreCase);
        MergeOverlayOperations(builds[0].Name, moduleHashes, operations);
        return new(version, builds[0].Name, true, moduleHashes, operations, NativeBindingsCore.Sources.Embedded,
            new Dictionary<string, string>(), new Dictionary<string, Entry>(), null, null);
    }

    /// <summary>The overlay's operations for the same build key (same JSON shape); a public build has none.</summary>
    private static void MergeOverlayOperations(string buildKey, Dictionary<string, string> moduleHashes, Dictionary<string, Entry> operations)
    {
        if (ReOverlay.Current?.NativeBindingsJson is not { } json)
            return;
        using var overlay = JsonDocument.Parse(json);
        if (!overlay.RootElement.GetProperty("builds").TryGetProperty(buildKey, out var build))
            return;
        // Module hashes come from both tables; the overlay adds the modules only its operations use.
        if (build.TryGetProperty("modules", out var overlayModules))
            foreach (var module in overlayModules.EnumerateObject())
                if (!moduleHashes.TryAdd(module.Name, module.Value.GetString() ?? "") && moduleHashes[module.Name] != module.Value.GetString())
                    throw new InvalidDataException("NATIVE_BINDING_OVERLAY_MODULE_CONFLICT: " + module.Name);
        foreach (var operation in build.GetProperty("operations").EnumerateObject())
        {
            var value = operation.Value;
            var module = value.GetProperty("module").GetString() ?? throw new InvalidDataException("NATIVE_BINDING_MODULE_MISSING: " + operation.Name);
            if (value.GetProperty("classification").GetString() != OptionalRe || operations.ContainsKey(operation.Name))
                throw new InvalidDataException("NATIVE_BINDING_OVERLAY_ENTRY_INVALID: " + operation.Name);
            operations[operation.Name] = new(operation.Name, value.GetProperty("class").GetString() ?? "", OptionalRe, module,
                moduleHashes.TryGetValue(module, out var hash) ? hash : throw new InvalidDataException("NATIVE_BINDING_MODULE_MISSING: " + operation.Name), value.Clone());
        }
    }

    private static string ReadResource(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new ApiException(503, "NATIVE_BINDING_RESOURCE_MISSING", name);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

/// <summary>Verification of reverse-engineered (S1 undeclared export, S4 fixed-RVA) entries.
/// Implemented only by the OPTIONAL-RE module.</summary>
internal interface IOptionalNativeResolver
{
    /// <summary>Presence check without invoking anything.</summary>
    (string Status, string Reason) Check(NativeBindings.Entry entry, string modulePath, string moduleSha256);

    /// <summary>The verified address of a fixed-RVA (S4) entry in a loaded module.</summary>
    nint FixedAddress(NativeBindings.Entry entry, nint module, string modulePath, string moduleSha256);

    /// <summary>SHA-256 of the self-discovery rules (a cache made with other rules is stale); null without rules.</summary>
    string? DiscoveryRulesSha256 { get; }

    /// <summary>Self-discovery of S4 entries on the running build from the module files (nothing is invoked); returns the
    /// candidate document (modules, build, report, operations, seconds).</summary>
    string Discover(Func<string, string?> modulePath, TimeSpan limit);
}
