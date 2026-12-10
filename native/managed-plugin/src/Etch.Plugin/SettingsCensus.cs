using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using DXP;
using R = RT_ClientServerInterface;

namespace Etch.Plugin;

/// <summary>
/// Machine census of the Altium preference surface (read-only). Advanced Settings names come from
/// <c>IInternalOptionsReader.GetOptions()</c>; every name is checked against a fail-closed deny filter
/// (account, licence, sign-in, Altium 365, workspace/server connections, credentials, proxy/SSL/connectivity,
/// publishing) BEFORE anything else about it is read. Scalar values are read for the remaining keys; string
/// values are never read. Typed preference interfaces are reflected for public getter/setter pairs; values are
/// read only from the global receivers. <c>IOptionsManager</c> sections are probed by name per server module
/// and only key names are kept. Nothing is written.
/// </summary>
internal static class SettingsCensus
{
    private static readonly Regex CensusDenied = new(
        "proxy|ssl|tls|certificat|connectivity|connection|network|publish|server|unified.?login|telemetry|usage.?data|e.?mail|smtp|http|url|uri\\b|upload|share|collaborat|a365|enterprise|nexus|concord|octopart|supplier|mcad.?codesign|^EDMS\\.|^WSM\\.|^Comments\\.|ansys|nexar|product.?improvement|instance.?id|adoption",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool Denied(string name) => SettingsActions.IsDeniedName(name) || CensusDenied.IsMatch(name);

    // Global receivers (values read) and document-scoped contracts (shape only, no receiver opened).
    private static readonly string[] SectionProbes = ["", "General", "Options", "Preferences", "Settings", "Defaults", "Display", "System"];

    internal static object Census(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "altium.settings.census params");
        var started = Stopwatch.StartNew();
        var advanced = Advanced(client);
        var typed = Typed(client);
        var sections = OptionsSections(client);
        var rows = advanced.Concat(typed).Concat(sections).ToList();
        int Count(Func<Dictionary<string, object?>, bool> filter) => rows.Count(filter);
        return new
        {
            schema = "org.etch.altium-settings-census",
            version = "1.0.0",
            altium_version = SettingsActions.AltiumVersionStamp(),
            etch_version = typeof(SettingsCensus).Assembly.GetName().Version?.ToString(),
            elapsed_ms = started.ElapsedMilliseconds,
            deny_filter = "reviewed-name deny list + census deny list; a denied name is recorded by name only, nothing else is read",
            counts = new
            {
                total = rows.Count,
                advanced = advanced.Count,
                advanced_denied = advanced.Count(row => Equals(row["risk"], "D")),
                advanced_reviewed = advanced.Count(row => Equals(row["reviewed"], true)),
                typed = typed.Count,
                typed_reviewed = typed.Count(row => Equals(row["reviewed"], true)),
                typed_writable = typed.Count(row => Equals(row["writable"], true)),
                options_manager_keys = sections.Count,
                denied = Count(row => Equals(row["risk"], "D")),
            },
            entries = rows,
            authority = "public IInternalOptionsReader.GetOptions / IInternalOptions reads, reflection over public typed preference interfaces, IOptionsReader.ReadSection key names; read-only"
        };
    }

    private static Dictionary<string, object?> Row(string domain, string owner, string key, string type, string valueType) => new()
    {
        ["domain"] = domain, ["owner"] = owner, ["key"] = key, ["type"] = type, ["value_type"] = valueType,
        ["value"] = null, ["default"] = null, ["read_route"] = null, ["write_route"] = null, ["writable"] = false,
        ["reviewed"] = false, ["risk"] = null, ["effect"] = "?"
    };

    private static List<Dictionary<string, object?>> Advanced(IClient client)
    {
        var result = new List<Dictionary<string, object?>>();
        var raw = client.Internal_GetInternalOptions() ?? throw new ApiException(503, "SETTINGS_OPTIONS_UNAVAILABLE", "");
        var options = raw as R.IInternalOptions ?? throw new ApiException(503, "SETTINGS_OPTIONS_UNAVAILABLE", "IInternalOptions");
        var reader = raw as R.IInternalOptionsReader ?? throw new ApiException(503, "SETTINGS_OPTIONS_UNAVAILABLE", "IInternalOptionsReader");
        var beta = raw as DXP.IInternalOptions;
        var writable = raw is R.IInternalOptionsWriter;
        var names = reader.GetOptions() ?? throw new ApiException(503, "SETTINGS_OPTIONS_LIST_UNAVAILABLE", "GetOptions");
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < names.GetCount(); index++)
        {
            var name = names.GetItem(index);
            if (!string.IsNullOrWhiteSpace(name))
                keys.Add(name);
        }
        foreach (var key in keys)
        {
            var row = Row("global", "IInternalOptions", key, "advanced", "?");
            row["reviewed"] = SettingsActions.IsReviewedAdvanced(key);
            if (Denied(key))
            {
                row["risk"] = "D";
                row["value_type"] = "not read";
                result.Add(row);
                continue;
            }
            row["read_route"] = "IInternalOptions.Read*";
            try
            {
                var type = reader.GetOptionType(key) ?? "?";
                row["value_type"] = type;
                row["visible"] = options.OptionVisible(key);
                row["beta"] = beta?.IsOptionInBetaStage(key);
                row["in_development"] = beta?.InDevelopment(key);
                var description = reader.GetOptionDescription(key) ?? "";
                row["description_mentions_restart"] = Regex.IsMatch(description, "restart|relaunch|re-?start", RegexOptions.IgnoreCase);
                switch (type)
                {
                    case "bool": row["value"] = options.ReadBoolean(key); row["default"] = reader.ReadDefaultBoolean(key); break;
                    case "int": row["value"] = options.ReadInteger(key); row["default"] = reader.ReadDefaultInteger(key); break;
                    case "double": row["value"] = Finite(options.ReadDouble(key)); row["default"] = Finite(reader.ReadDefaultDouble(key)); break;
                    default: row["value"] = "<string not read>"; break;
                }
                row["writable"] = writable && type is "bool" or "int" or "double";
                row["write_route"] = (bool)row["writable"]! ? "IInternalOptionsWriter.Write*" : null;
                row["risk"] = Risk(key);
            }
            catch (Exception error) { row["error"] = error.GetType().Name; }
            result.Add(row);
        }
        return result;
    }

    private static object? Finite(double value) => double.IsFinite(value) ? value : value.ToString(CultureInfo.InvariantCulture);

    private static string Risk(string key) =>
        Regex.IsMatch(key, "^(UI\\.|System\\.UI\\.|Schematic\\.UI\\.|Draftsman\\.UI\\.)|Rendering|Display|Show|Panel|Theme|AntiAliasing", RegexOptions.IgnoreCase) ? "R0"
        : Regex.IsMatch(key, "Polygon|Rules|DRC|PasteMask|SolderMask|MBAEngine|OCC|Gloss|Pad\\.Custom|Netlist|Compiler|Annotat|BOM|Output|Export|Gerber|Variant", RegexOptions.IgnoreCase) ? "R2"
        : "R1";

    private static readonly (string Domain, string Owner, Type Contract, Func<object?> Receiver)[] Contracts =
    [
        ("global", "PCB", typeof(PCB.IPCB_SystemOptions), () => PcbServer() is { } s ? PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(s) : null),
        ("global", "PCB", typeof(PCB.IPCB_InteractiveRoutingOptions), () => PcbServer() is { } s ? PCB.IPCB_ServerInterfaceHelper.GetState_InteractiveRoutingOptions(s) : null),
        ("global", "PCB", typeof(PCB.IPCB_ModelOptions), () => PcbServer() is { } s && PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(s) is { } o ? PCB.IPCB_SystemOptionsHelper.GetState_ModelOptions(o) : null),
        ("global", "SCH", typeof(SCH.ISch_Preferences), () => SCH.GlobalVars.SchServer is { } s ? SCH.ISch_ServerInterfaceHelper.GetState_SchPreferences(s) : null),
        ("document", "PcbDoc", typeof(PCB.IPCB_OutputOptions), () => null),
        ("document", "PcbDoc", typeof(PCB.IPCB_GerberOptions), () => null),
        ("document", "PcbDoc", typeof(PCB.IPCB_PrinterOptions), () => null),
        ("document", "PcbDoc", typeof(PCB.IPCB_ECOOptions), () => null),
        ("document", "PcbDoc", typeof(PCB.IPCB_AdvancedPlacerOptions), () => null),
        ("document", "PcbDoc", typeof(PCB.IPCB_BoardRoutingOptions), () => null),
    ];

    private static PCB.IPCB_ServerInterface? PcbServer() => PCB.GlobalVars.PCBServer;

    // Reflection over the contracts' own MethodInfo list (no member names chosen at run time).
    private static List<Dictionary<string, object?>> Typed(IClient client)
    {
        client.StartServer("PCB");
        client.StartServer("SCH");
        var result = new List<Dictionary<string, object?>>();
        foreach (var (domain, owner, contract, receiverOf) in Contracts)
        {
            object? receiver = null;
            try { receiver = receiverOf(); } catch (Exception) { receiver = null; }
            var methods = contract.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Concat(contract.GetInterfaces().SelectMany(item => item.GetMethods(BindingFlags.Public | BindingFlags.Instance))).ToArray();
            foreach (var getter in methods.Where(method => method.GetParameters().Length == 0 && method.ReturnType != typeof(void) &&
                         (method.Name.StartsWith("GetState_", StringComparison.Ordinal) || method.Name.StartsWith("Get_", StringComparison.Ordinal) ||
                          method.Name.StartsWith("Internal_GetState_", StringComparison.Ordinal)))
                         .GroupBy(method => method.Name).Select(group => group.First()).OrderBy(method => method.Name, StringComparer.Ordinal))
            {
                var key = SettingsActions.KeyOfGetter(getter.Name);
                var kind = ValueKind(getter.ReturnType);
                var row = Row(domain, owner, key, contract.Name, kind);
                row["reviewed"] = SettingsActions.IsReviewedTyped(contract, getter.Name);
                var setter = methods.FirstOrDefault(method => method.ReturnType == typeof(void) && method.GetParameters().Length == 1 &&
                    (method.Name == "SetState_" + key || method.Name == "Internal_SetState_" + key || method.Name == "Set_" + key));
                row["read_route"] = $"{contract.Name}.{getter.Name}";
                row["write_route"] = setter is null ? null : $"{contract.Name}.{setter.Name}";
                row["writable"] = setter is not null;
                if (Denied(key)) { row["risk"] = "D"; row["value_type"] = "not read"; result.Add(row); continue; }
                if (contract == typeof(PCB.IPCB_InteractiveRoutingOptions))
                {
                    // Reviewed: transient interactive-routing geometry (start/mid/end points, arc state), not a preference.
                    row["reviewed"] = true; row["risk"] = "state"; row["note"] = "transient routing state; never written by settings.*";
                    result.Add(row);
                    continue;
                }
                row["risk"] = Risk(key);
                if (receiver is not null && kind is "bool" or "int" or "double" or "enum")
                {
                    try
                    {
                        var value = getter.Invoke(receiver, []);
                        row["value"] = value is double d ? Finite(d) : value is Enum ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : value;
                    }
                    catch (Exception error) { row["error"] = (error.InnerException ?? error).GetType().Name; }
                }
                else if (kind == "string")
                    row["value"] = "<string not read>";
                result.Add(row);
            }
        }
        return result;
    }

    private static string ValueKind(Type type) =>
        type == typeof(bool) ? "bool" : type == typeof(int) || type == typeof(uint) || type == typeof(short) || type == typeof(byte) ? "int"
        : type == typeof(double) || type == typeof(float) ? "double" : type.IsEnum ? "enum" : type == typeof(string) ? "string" : "object:" + type.Name;

    private static List<Dictionary<string, object?>> OptionsSections(IClient client)
    {
        var result = new List<Dictionary<string, object?>>();
        if (client.Internal_GetOptionsManager() is not DXP.IOptionsManager manager)
        {
            var row = Row("global", "IOptionsManager", "<unavailable>", "options_manager", "?");
            row["error"] = "OPTIONS_MANAGER_UNAVAILABLE";
            result.Add(row);
            return result;
        }
        var modules = new SortedSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < client.GetCount(); index++)
            if (client.GetServerModule(index)?.GetModuleName() is { Length: > 0 } name)
                modules.Add(name);
        foreach (var server in modules)
        {
            if (Denied(server))
            {
                var denied = Row("global", server, "<server denied>", "options_manager", "not read");
                denied["risk"] = "D";
                result.Add(denied);
                continue;
            }
            if (!manager.OptionsExist(server, "") || manager.Internal_GetOptionsReader(server, "") is not DXP.IOptionsReader reader)
                continue;
            foreach (var section in SectionProbes.Append(server).Distinct())
            {
                if (Denied(section) || (section.Length > 0 && !reader.SectionExists(section)))
                    continue;
                string text;
                try { text = reader.ReadSection(section) ?? ""; }
                catch (Exception) { continue; }
                // Keep names only: anything after '=' is dropped unread into the output.
                foreach (var name in text.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                             .Select(item => item.Split('=', 2)[0].Trim()).Where(item => item.Length is > 0 and < 160).Distinct(StringComparer.Ordinal))
                {
                    var row = Row("global", server, $"{(section.Length == 0 ? "<root>" : section)}/{name}", "options_manager", "names only");
                    row["read_route"] = "IOptionsManager.GetOptionsReader.Read*";
                    row["write_route"] = "IOptionsManager.GetOptionsWriter.Write*+Flush";
                    row["risk"] = Denied(name) ? "D" : Risk(name);
                    result.Add(row);
                }
            }
        }
        return result;
    }

    /// <summary>Census fingerprint over every non-denied scalar value (advanced + global typed receivers).</summary>
    private static string ValueFingerprint(IClient client)
    {
        var lines = Advanced(client).Concat(Typed(client))
            .Where(row => !Equals(row["risk"], "D") && row["value"] is bool or int or double)
            .Select(row => $"{row["owner"]}/{row["type"]}/{row["key"]}={Convert.ToString(row["value"], CultureInfo.InvariantCulture)}")
            .OrderBy(line => line, StringComparer.Ordinal);
        return "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines)))).ToLowerInvariant();
    }

    /// <summary><c>altium.settings.backup_probe</c>: Altium's own SaveSettingsToFiles into the instance work root.</summary>
    internal static object BackupProbe(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "altium.settings.backup_probe params", "load_verify");
        var loadVerify = JsonFields.Bool(parameters, "load_verify", false);
        var folder = Path.Combine(InstanceConfiguration.WorkRoot, "settings-backup-probe", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "preferences.DXPPrf");
        string route;
        R.IServerInternalOptionsManager? manager = null;
        if (client is R.IClient rawClient) { manager = rawClient.GetInternalOptionsManager(); route = "IClient(raw).GetInternalOptionsManager"; }
        else
        {
            route = "unavailable";
            for (var index = 0; index < client.GetCount() && manager is null; index++)
                if (client.GetServerModule(index) is R.IServerModule module && module.GetClient() is { } viaModule)
                {
                    manager = viaModule.GetInternalOptionsManager();
                    route = "IServerModule(raw).GetClient.GetInternalOptionsManager";
                }
        }
        if (manager is null)
            throw new ApiException(503, "SETTINGS_BACKUP_ROUTE_UNAVAILABLE", "No public IServerInternalOptionsManager was reachable.", new { route });
        var before = ValueFingerprint(client);
        var watch = Stopwatch.StartNew();
        manager.SaveSettingsToFiles(new ProbeStrings(file));
        var saveMs = watch.ElapsedMilliseconds;
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => new { name = Path.GetRelativePath(folder, path), bytes = new FileInfo(path).Length }).ToArray();
        var afterSave = ValueFingerprint(client);
        object? load = null;
        if (loadVerify && File.Exists(file))
        {
            watch.Restart();
            manager.LoadSettingsFromFiles(new ProbeStrings(file), "");
            var afterLoad = ValueFingerprint(client);
            load = new { elapsed_ms = watch.ElapsedMilliseconds, fingerprint_after = afterLoad, unchanged = afterLoad == before };
        }
        // A probe, not a backup: on 26.12.2.9 the public call returns without writing anything. Say so at the top
        // level and leave no empty probe folders behind.
        var written = File.Exists(file);
        // Remove the probe folder only when Altium left nothing in it at all (no file, no subfolder); otherwise keep
        // it and report it, never fail the job on cleanup.
        var folderKept = Directory.EnumerateFileSystemEntries(folder).Any();
        if (!folderKept)
            Directory.Delete(folder);
        return new
        {
            schema = "org.etch.altium-settings-backup-probe",
            version = "1.0.0",
            outcome = written ? "file-written" : "no-file-written",
            finding = written
                ? "Altium wrote the preferences file; this is still a diagnostic, not a supported backup route."
                : "Altium's SaveSettingsToFiles returned without writing a file; no backup exists. Use settings.export for a settings copy.",
            altium_version = SettingsActions.AltiumVersionStamp(),
            route,
            folder_relative = folderKept ? Path.GetRelativePath(InstanceConfiguration.WorkRoot, folder) : null,
            save = new { elapsed_ms = saveMs, file_written = written, files, fingerprint_unchanged = afterSave == before },
            load,
            fingerprint_before = before,
            dialogs = "global dialog policy (fail fast); a dialog fails the job with DIALOG_POLICY_UNKNOWN",
            authority = "public IServerInternalOptionsManager.SaveSettingsToFiles/LoadSettingsFromFiles; file contents never read by etch"
        };
    }

    /// <summary>Minimal managed string list handed to Altium as its string-list interface.</summary>
    private sealed class ProbeStrings : RT_CommonInterfaces.IStrings
    {
        private readonly List<string> items;
        internal ProbeStrings(string single) { items = new List<string> { single }; }
        public int GetCount() => items.Count;
        public string GetItem(int index) => items[index];
        public int IndexOf(string value) => items.IndexOf(value);
        public int Add(string value) { items.Add(value); return items.Count - 1; }
    }
}
