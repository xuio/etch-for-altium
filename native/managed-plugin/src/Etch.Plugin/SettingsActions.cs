using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DXP;
using R = RT_ClientServerInterface;

namespace Etch.Plugin;

/// <summary>
/// Altium preferences through public typed interfaces only: Advanced Settings via
/// <c>IClient.Internal_GetInternalOptions()</c> (<c>IInternalOptions</c> reader/writer), PCB editor options via
/// <c>IPCB_SystemOptions</c> and schematic preferences via <c>ISch_Preferences</c>. Only reviewed keys are
/// read or written (no profile dump, no preference files, no registry); license/account/sign-in/Workspace
/// names are denied before any access. Preferences are global to the Windows user and Altium writes them
/// to disk when it exits normally.
/// </summary>
internal static partial class SettingsActions
{
    internal const string Advanced = "advanced";
    internal const string PcbEditor = "pcb_editor";
    internal const string SchEditor = "sch_editor";

    private static readonly Regex DeniedName = new(
        "license|licence|licensing|seat|account|signin|sign.?in|sign.?on|log.?in|log.?on|altium.?365|altium.?live|workspace|vault|cloud|credential|password|token|secret|oauth|authenticat|subscription|entitlement|activation",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Reviewed keys, their risk class and the derived key lists live in SettingsCatalogue.cs.

    /// <summary>Settings that change geometry, rule evaluation or multi-board behaviour; their fingerprint
    /// is recorded with canary results.</summary>
    internal static readonly (string Section, string Key)[] EngineKeys =
    [
        (Advanced, "PCB.Rules.RuleSets"), (Advanced, "PCB.Polygon.AdvancedPour"), (Advanced, "PCB.Polygon.AdvancedDynamicPour"),
        (Advanced, "PCB.Rendering.DrawArcBaseGeometry"), (Advanced, "PCB.SolderMaskZeroExpansion"), (Advanced, "PCB.Rules.ZAxisClearanceRule"),
        (Advanced, "System.MBAEngine.UseOpenCascade"), (PcbEditor, "PolygonRepour")
    ];

    private sealed record Setting(string Section, string Key, string Type, object? Value, object? Default, bool? Visible, bool? Beta, bool Writable);

    /// <summary><c>altium.settings.get</c>: census of the reviewed settings (or only the engine set).</summary>
    internal static object Get(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "altium.settings.get params", "engine_only");
        var engineOnly = JsonFields.Bool(parameters, "engine_only", false);
        var census = Census(client, engineOnly ? EngineKeys : null);
        return Describe(census, engineOnly);
    }

    /// <summary><c>altium.settings.apply</c>: write reviewed settings, each guarded by its expected current value.</summary>
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "altium.settings.apply params", "changes", "allow_other_altium");
        var allowOtherAltium = JsonFields.Bool(parameters, "allow_other_altium", false);
        if (!parameters.TryGetProperty("changes", out var changesElement) || changesElement.ValueKind != JsonValueKind.Array || changesElement.GetArrayLength() is < 1 or > 64)
            throw new ApiException(400, "SETTINGS_CHANGES_REQUIRED", "Provide 1-64 changes as {section, key, from, to}.");
        var changes = changesElement.EnumerateArray().Select(value =>
        {
            JsonFields.Only(value, "altium.settings.apply change", "section", "key", "from", "to");
            return (Section: JsonFields.String(value, "section") ?? "", Key: JsonFields.String(value, "key") ?? "", From: value.GetProperty("from"), To: value.GetProperty("to"));
        }).ToArray();
        RequireOtherAltium(allowOtherAltium);
        return ApplyCore(client, changes).Result;
    }

    /// <summary>The write-back hazard text shared by both apply routes and their receipts.</summary>
    internal const string WriteBackWarning =
        "Other Altium processes of this Windows user run. Measured on Altium 26.12: Advanced Settings are stored at once " +
        "(they survive a forced kill), while PCB/schematic editor preferences live in the process's memory (a forced kill " +
        "loses them) and Altium saves them when that process exits normally. So another instance that exits normally later " +
        "can write its older editor preferences back; re-check with settings.inspect after the other instances close.";

    internal static int OtherAltiumProcesses() => Math.Max(0, Process.GetProcessesByName("X2").Length - 1);

    internal static void RequireOtherAltium(bool allowOtherAltium)
    {
        var others = OtherAltiumProcesses();
        if (others > 0 && !allowOtherAltium)
            throw new ApiException(409, "SETTINGS_OTHER_ALTIUM_RUNNING", "Close every other Altium instance before changing global preferences, or pass allow_other_altium (see the write-back warning).", new { altium_processes = others + 1, warning = WriteBackWarning });
    }

    internal sealed record Applied(object Result, IReadOnlyList<(string Section, string Key, string Type, object? From, object? To, object? Readback)> Changes);

    /// <summary>Typed write of expected-value-bound changes: readback per key, full rollback on any failure.</summary>
    internal static Applied ApplyCore(IClient client, IReadOnlyList<(string Section, string Key, JsonElement From, JsonElement To)> changes)
    {
        var altiumProcesses = OtherAltiumProcesses() + 1;
        if (changes.Select(value => (value.Section, value.Key)).Distinct().Count() != changes.Count)
            throw new ApiException(400, "SETTINGS_CHANGE_DUPLICATE", "Each setting may appear once.");
        var before = Census(client, changes.Select(value => (value.Section, value.Key)).ToArray()).ToDictionary(value => (value.Section, value.Key));
        var plan = changes.Select(change =>
        {
            if (!before.TryGetValue((change.Section, change.Key), out var current))
                throw new ApiException(404, "SETTINGS_KEY_NOT_AVAILABLE", $"{change.Section}/{change.Key} is not a reviewed, present setting.");
            if (!current.Writable)
                throw new ApiException(409, "SETTINGS_KEY_NOT_WRITABLE", $"{change.Section}/{change.Key} has no public setter.");
            var from = Typed(change.From, current.Type, change.Key);
            var to = Typed(change.To, current.Type, change.Key);
            if (!Equals(from, current.Value))
                throw new ApiException(409, "SETTINGS_STALE", $"{change.Section}/{change.Key} is {Token(current.Value)}, not {Token(from)}.", new { section = change.Section, key = change.Key, actual = current.Value });
            return (current, to);
        }).Where(item => !Equals(item.current.Value, item.to)).ToArray();

        var written = new List<Setting>();
        var readbacks = new Dictionary<(string, string), object?>();
        try
        {
            foreach (var (current, to) in plan)
            {
                Write(client, current, to);
                written.Add(current);
                var readback = Census(client, [(current.Section, current.Key)]).Single();
                readbacks[(current.Section, current.Key)] = readback.Value;
                if (!Equals(readback.Value, to))
                    throw new ApiException(422, "SETTINGS_WRITE_NOT_ADOPTED", $"Altium did not adopt {current.Section}/{current.Key}.", new { section = current.Section, key = current.Key, requested = to, readback = readback.Value });
            }
        }
        catch (Exception error)
        {
            var rollback = new List<object>();
            foreach (var original in Enumerable.Reverse(written))
            {
                try
                {
                    Write(client, original, original.Value);
                    var restored = Census(client, [(original.Section, original.Key)]).Single();
                    rollback.Add(new { section = original.Section, key = original.Key, restored = Equals(restored.Value, original.Value) });
                }
                catch (Exception rollbackError) { rollback.Add(new { section = original.Section, key = original.Key, restored = false, error = rollbackError.Message }); }
            }
            if (rollback.Any(value => !(bool)value.GetType().GetProperty("restored")!.GetValue(value)!)) // etch-self-reflection
                throw new ApiException(500, "SETTINGS_ROLLBACK_FAILED", "A setting change failed and at least one original value could not be restored.", new { error = error.Message, rollback });
            if (error is ApiException api)
                throw new ApiException(api.HttpStatus, api.Code, api.Message, new { details = api.Details, rolled_back = rollback });
            throw new ApiException(422, "SETTINGS_APPLY_FAILED", error.Message, new { rolled_back = rollback });
        }
        var after = Census(client, null);
        var result = new
        {
            schema = "org.etch.altium-settings-apply",
            version = "1.0.0",
            status = plan.Length == 0 ? "unchanged" : "applied",
            changes = plan.Select(item => new { section = item.current.Section, key = item.current.Key, from = item.current.Value, to = item.to }).ToArray(),
            settings = Describe(after, false),
            persisted = "Altium writes preferences to disk when it exits normally; some engine settings take effect only after a restart.",
            other_altium_processes = altiumProcesses - 1,
            shared_preferences_warning = altiumProcesses > 1 ? WriteBackWarning : null,
            authority = "public IInternalOptions writer / IPCB_SystemOptions / ISch_Preferences setters with per-key expected value, readback and rollback"
        };
        return new Applied(result, plan.Select(item => (item.current.Section, item.current.Key, item.current.Type, item.current.Value, (object?)item.to, readbacks.GetValueOrDefault((item.current.Section, item.current.Key)))).ToArray());
    }

    /// <summary>Reviewed rows (optionally only <paramref name="only"/>) as plain records for the settings.* umbrella.</summary>
    internal static IReadOnlyList<(string Section, string Key, string Type, object? Value, object? Default, bool Writable)> Rows(IClient client, (string Section, string Key)[]? only) =>
        Census(client, only).Select(value => (value.Section, value.Key, value.Type, value.Value, value.Default, value.Writable)).ToArray();

    internal static string FingerprintOf(IClient client, (string Section, string Key)[]? only) => Fingerprint(Census(client, only));

    /// <summary>Risk class of a reviewed key (R0/R1/R2), or null when the key is not reviewed.</summary>
    internal static string? RiskOf(string section, string key) => section switch
    {
        Advanced => AdvancedRisk.GetValueOrDefault(key),
        PcbEditor => PcbRisk.FirstOrDefault(item => KeyOf(item.Key) == key).Value,
        SchEditor => SchRisk.FirstOrDefault(item => KeyOf(item.Key) == key).Value,
        _ => null
    };

    internal static bool IsDeniedName(string name) => DeniedName.IsMatch(name) || ReviewedDenied.Contains(name);
    internal static bool IsReviewedAdvanced(string key) => AdvancedKeys.Contains(key, StringComparer.Ordinal);
    internal static bool IsReviewedTyped(Type contract, string getter) =>
        contract == typeof(PCB.IPCB_SystemOptions) ? PcbGetters.Contains(getter, StringComparer.Ordinal)
        : contract == typeof(SCH.ISch_Preferences) && SchGetters.Contains(getter, StringComparer.Ordinal);
    internal static string KeyOfGetter(string getter) => KeyOf(getter);
    internal static string AltiumVersionStamp() => AltiumVersion();

    /// <summary>The engine settings fingerprint for receipts (read-only).</summary>
    internal static object EngineSummary(IClient client) => Describe(Census(client, EngineKeys), true);

    private static object Describe(IReadOnlyList<Setting> census, bool engineOnly) => new
    {
        schema = "org.etch.altium-settings",
        version = "1.0.0",
        altium_version = AltiumVersion(),
        scope = engineOnly ? "engine" : "reviewed",
        fingerprint = Fingerprint(census),
        engine_fingerprint = Fingerprint(census.Where(value => EngineKeys.Contains((value.Section, value.Key))).ToArray()),
        settings = census.Select(value => new
        {
            section = value.Section, key = value.Key, type = value.Type, value = value.Value, default_value = value.Default,
            visible = value.Visible, beta = value.Beta, writable = value.Writable
        }).ToArray(),
        authority = "public typed IInternalOptions / IPCB_SystemOptions / ISch_Preferences reads of a reviewed catalog; denied names never read"
    };

    private static List<Setting> Census(IClient client, (string Section, string Key)[]? only)
    {
        bool Wanted(string section, string key) => only is null || only.Contains((section, key));
        var result = new List<Setting>();
        if (only is null || only.Any(value => value.Section == Advanced))
        {
            var raw = client.Internal_GetInternalOptions() ?? throw new ApiException(503, "SETTINGS_OPTIONS_UNAVAILABLE", "");
            var options = raw as R.IInternalOptions ?? throw new ApiException(503, "SETTINGS_OPTIONS_UNAVAILABLE", "IInternalOptions");
            var reader = raw as R.IInternalOptionsReader ?? throw new ApiException(503, "SETTINGS_OPTIONS_UNAVAILABLE", "IInternalOptionsReader");
            var beta = raw as DXP.IInternalOptions;
            var writable = raw is R.IInternalOptionsWriter;
            foreach (var key in AdvancedKeys.Where(key => Wanted(Advanced, key)))
            {
                if (SettingsCensus.Denied(key) || !options.OptionExists(key))
                    continue;
                var type = reader.GetOptionType(key);
                (object? value, object? fallback) = type switch
                {
                    "bool" => ((object?)options.ReadBoolean(key), (object?)reader.ReadDefaultBoolean(key)),
                    "int" => (options.ReadInteger(key), reader.ReadDefaultInteger(key)),
                    "double" => (options.ReadDouble(key), reader.ReadDefaultDouble(key)),
                    _ => (null, null)   // strings need their own semantic review; never read them here
                };
                if (value is null)
                    continue;
                result.Add(new(Advanced, key, type, value, fallback, options.OptionVisible(key), beta?.IsOptionInBetaStage(key), writable && type is "bool" or "int" or "double"));
            }
        }
        if (only is null || only.Any(value => value.Section == PcbEditor))
        {
            client.StartServer("PCB");
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
            var receiver = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(503, "SETTINGS_PCB_OPTIONS_UNAVAILABLE", "");
            result.AddRange(Editor(PcbEditor, typeof(PCB.IPCB_SystemOptions), receiver, PcbGetters, Wanted));
        }
        if (only is null || only.Any(value => value.Section == SchEditor))
        {
            client.StartServer("SCH");
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            var receiver = SCH.ISch_ServerInterfaceHelper.GetState_SchPreferences(server) ?? throw new ApiException(503, "SETTINGS_SCH_PREFERENCES_UNAVAILABLE", "");
            result.AddRange(Editor(SchEditor, typeof(SCH.ISch_Preferences), receiver, SchGetters, Wanted));
        }
        return result;
    }

    // Reflection names chosen at run time: the reviewed getter lists PcbGetters and SchGetters.
    [AltiumSurface("PCB.IPCB_SystemOptions", "*"), AltiumSurface("SCH.ISch_Preferences", "*")]
    private static IEnumerable<Setting> Editor(string section, Type contract, object receiver, string[] getters, Func<string, string, bool> wanted)
    {
        foreach (var getter in getters)
        {
            var key = KeyOf(getter);
            if (!wanted(section, key))
                continue;
            var method = contract.GetMethod(getter, BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
                ?? throw new ApiException(409, "SETTINGS_GETTER_MISSING", $"{contract.Name}.{getter}");
            object? value;
            try { value = method.Invoke(receiver, []); }
            catch (TargetInvocationException error) { throw error.InnerException ?? error; }
            if (value is double number && !double.IsFinite(number))
                throw new ApiException(409, "SETTINGS_VALUE_NONFINITE", key);
            // Colours (TColor) come back as uint: carried as int (24-bit values) and converted back on write.
            if (value is uint colour)
                value = unchecked((int)colour);
            var type = method.ReturnType == typeof(bool) ? "bool" : method.ReturnType == typeof(int) || method.ReturnType == typeof(uint) ? "int" : "double";
            yield return new(section, key, type, value, null, null, null, Setter(contract, getter, method.ReturnType) is not null);
        }
    }

    private static MethodInfo? Setter(Type contract, string getter, Type valueType)
    {
        var key = KeyOf(getter);
        foreach (var name in new[] { "SetState_" + key, "Internal_SetState_" + key, "Set_" + key })
        {
            var candidate = contract.GetMethods(BindingFlags.Public | BindingFlags.Instance).SingleOrDefault(method =>
                method.Name == name && method.ReturnType == typeof(void) && method.GetParameters().Length == 1 &&
                (method.GetParameters()[0].ParameterType == valueType ||
                 (valueType == typeof(int) && (method.GetParameters()[0].ParameterType.IsEnum || method.GetParameters()[0].ParameterType == typeof(uint))) ||
                 (valueType == typeof(uint) && method.GetParameters()[0].ParameterType == typeof(uint))));
            if (candidate is not null)
                return candidate;
        }
        return null;
    }

    private static void Write(IClient client, Setting setting, object? value)
    {
        if (setting.Section == Advanced)
        {
            var writer = client.Internal_GetInternalOptions() as R.IInternalOptionsWriter ?? throw new ApiException(503, "SETTINGS_OPTIONS_UNAVAILABLE", "IInternalOptionsWriter");
            switch (value)
            {
                case bool flag: writer.WriteBoolean(setting.Key, flag); break;
                case int number: writer.WriteInteger(setting.Key, number); break;
                case double number: writer.WriteDouble(setting.Key, number); break;
                default: throw new ApiException(400, "SETTINGS_VALUE_TYPE", setting.Key);
            }
            return;
        }
        var (contract, getters, receiver) = setting.Section == PcbEditor
            ? (typeof(PCB.IPCB_SystemOptions), PcbGetters, (object)PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(PCB.GlobalVars.PCBServer!)!)
            : (typeof(SCH.ISch_Preferences), SchGetters, (object)SCH.ISch_ServerInterfaceHelper.GetState_SchPreferences(SCH.GlobalVars.SchServer!)!);
        var getter = getters.Single(name => KeyOf(name) == setting.Key);
        var valueType = setting.Type switch { "bool" => typeof(bool), "int" => typeof(int), _ => typeof(double) };
        var setter = Setter(contract, getter, valueType) ?? throw new ApiException(409, "SETTINGS_KEY_NOT_WRITABLE", setting.Key);
        var parameter = setter.GetParameters()[0].ParameterType;
        var argument = parameter.IsEnum ? Enum.ToObject(parameter, (int)value!) : parameter == typeof(uint) ? unchecked((uint)(int)value!) : value;
        try { setter.Invoke(receiver, [argument]); }
        catch (TargetInvocationException error) { throw error.InnerException ?? error; }
    }

    private static string KeyOf(string getter) =>
        getter.StartsWith("Internal_GetState_", StringComparison.Ordinal) ? getter["Internal_GetState_".Length..]
        : getter.StartsWith("GetState_", StringComparison.Ordinal) ? getter["GetState_".Length..]
        : getter.StartsWith("Get_", StringComparison.Ordinal) ? getter["Get_".Length..] : getter;

    internal static object TypedValue(JsonElement value, string type, string key) => Typed(value, type, key);

    private static object Typed(JsonElement value, string type, string key) => (type, value.ValueKind) switch
    {
        ("bool", JsonValueKind.True or JsonValueKind.False) => value.GetBoolean(),
        ("int", JsonValueKind.Number) when value.TryGetInt32(out var number) => number,
        ("double", JsonValueKind.Number) when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
        _ => throw new ApiException(400, "SETTINGS_VALUE_TYPE", $"{key} expects a {type} value.")
    };

    private static string Token(object? value) => value switch
    {
        bool flag => flag ? "true" : "false",
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value?.ToString() ?? "null"
    };

    /// <summary>SHA-256 over sorted "section/key=type:value" lines; doubles in round-trip form.</summary>
    private static string Fingerprint(IReadOnlyCollection<Setting> census) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(census
            .OrderBy(value => value.Section, StringComparer.Ordinal).ThenBy(value => value.Key, StringComparer.Ordinal)
            .Select(value => $"{value.Section}/{value.Key}={value.Type}:{Token(value.Value)}\n"))))).ToLowerInvariant();

    private static string AltiumVersion()
    {
        var file = FileVersionInfo.GetVersionInfo(Environment.ProcessPath!);
        return $"{file.FileMajorPart}.{file.FileMinorPart}.{file.FileBuildPart}.{file.FilePrivatePart}";
    }
}
