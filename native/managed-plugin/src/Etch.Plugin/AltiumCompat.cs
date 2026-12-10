using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>Per-feature Altium compatibility on the host (contract: API state per action from the surface probe; write
/// qualification per family from records). The probe runs at host load and once per worker generation, cached by
/// (worker hash, Altium version, module hashes).</summary>
internal static class AltiumCompat
{
    internal const string IncompatibleMaturity = "unavailable-altium-incompatible";
    internal const string RecordsFileName = "altium-qualification.json";
    private const string SerialFileName = "altium-compat-serial.json";
    private const string SigningKeyResource = "Etch.UpdateSigningKey.pub";

    internal sealed record Snapshot(string Key, string AltiumVersion, IReadOnlyDictionary<string, string> Modules, string? SurfaceSha256,
        DateTimeOffset ProbedUtc, long DurationMs, SurfaceVerdict Host, IReadOnlyDictionary<string, SurfaceVerdict> Actions, string? Error);

    private static readonly object Gate = new();
    private static Snapshot? _snapshot;
    private static bool _hostNoticeWritten;
    private static (DateTime, long)? _recordsStamp;
    private static JsonArray _records = [];
    private static string? _recordsError;

    internal static string RecordsPath => Path.Combine(ServerConfig.Root, "upgrade-gate", RecordsFileName);
    private static string SerialPath => Path.Combine(ServerConfig.Root, "upgrade-gate", SerialFileName);
    private static string SystemDirectory => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "System");
    internal static string EtchVersion => typeof(AltiumCompat).Assembly.GetName().Version?.ToString(3) ?? "unknown";

    internal static string RunningAltiumVersion()
    {
        var file = System.Diagnostics.FileVersionInfo.GetVersionInfo(Environment.ProcessPath!);
        return $"{file.FileMajorPart}.{file.FileMinorPart}.{file.FileBuildPart}.{file.FilePrivatePart}";
    }

    /// <summary>The probe for the active worker generation (recomputed when the worker, the Altium version or a module changes).</summary>
    internal static Snapshot Current()
    {
        var hostManifest = HostManifest.Value;
        var worker = ReloadableWorkerHost.BriefStatus();
        var version = SafeVersion();
        var modules = RunningModules(hostManifest);
        var key = $"{worker.generation}|{worker.sha256}|{version}|{string.Join(",", modules.Select(p => p.Key + "=" + p.Value))}";
        lock (Gate)
        {
            if (_snapshot?.Key == key)
                return _snapshot;
        }
        var snapshot = Probe(key, version, modules, hostManifest, ReloadableWorkerHost.ActiveWorkerResource(SurfaceManifest.ResourceName));
        lock (Gate)
        {
            _snapshot = snapshot;
            if (snapshot.Host.State == "incompatible" && !_hostNoticeWritten)
            {
                _hostNoticeWritten = true;
                AutomationModule.WriteDiagnostic("altium-host-incompatible", $"etch {EtchVersion} on Altium {version}: {AltiumCompatCore.HostIncompatibleMessage}; " +
                    string.Join("; ", snapshot.Host.Reasons.Select(r => $"{r.Type}.{r.Name} {r.Why}")));
            }
        }
        return snapshot;
    }

    private static string SafeVersion()
    {
        try { return RunningAltiumVersion(); } catch { return "unknown"; }
    }

    private static readonly Lazy<SurfaceManifest?> HostManifest = new(() =>
    {
        try { return SurfaceManifest.FromAssembly(typeof(AltiumCompat).Assembly); }
        catch (Exception ex) { AutomationModule.WriteDiagnostic("altium-surface-manifest-invalid", ex.Message); return null; }
    });

    /// <summary>SHA-256 of the running Altium modules the manifest was compiled against (keys as in compiled_against).</summary>
    private static SortedDictionary<string, string> RunningModules(SurfaceManifest? manifest)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in manifest?.ModulesSha256.Keys ?? [])
        {
            var path = Path.Combine(SystemDirectory, name);
            try { result[name] = File.Exists(path) ? NativeBindings.ModuleHash(path) : "missing"; }
            catch (IOException) { result[name] = "unreadable"; }
            catch (UnauthorizedAccessException) { result[name] = "unreadable"; }
        }
        return result;
    }

    private static Snapshot Probe(string key, string version, IReadOnlyDictionary<string, string> modules, SurfaceManifest? hostManifest, byte[]? workerBytes)
    {
        var started = DateTimeOffset.UtcNow;
        try
        {
            SurfaceManifest? workerManifest = workerBytes is null ? null : SurfaceManifest.FromGzip(workerBytes);
            if (hostManifest is null && workerManifest is null)
                return new(key, version, modules, null, started, 0, SurfaceVerdict.Compatible, new Dictionary<string, SurfaceVerdict>(), "this etch build carries no Altium surface manifest");
            var host = hostManifest is null ? null : AltiumSurfaceProbe.Run(hostManifest, LoadedAltiumAssembly);
            var work = workerManifest is null ? null : AltiumSurfaceProbe.Run(workerManifest, LoadedAltiumAssembly);
            // Worker actions come from the worker's manifest (its code runs them); host-handled actions from the plugin's.
            var actions = new Dictionary<string, SurfaceVerdict>(work?.Actions ?? new Dictionary<string, SurfaceVerdict>(), StringComparer.Ordinal);
            foreach (var pair in host?.Actions ?? new Dictionary<string, SurfaceVerdict>())
                actions.TryAdd(pair.Key, pair.Value);
            var surface = workerManifest?.Sha256 ?? hostManifest!.Sha256;
            return new(key, version, modules, surface, started, (host?.DurationMs ?? 0) + (work?.DurationMs ?? 0), host?.Host ?? SurfaceVerdict.Compatible, actions, null);
        }
        catch (Exception ex)
        {
            // A probe that cannot run hides nothing (the owner rule: only what is really broken stops); it is reported.
            AutomationModule.WriteDiagnostic("altium-surface-probe-error", ex.ToString());
            return new(key, version, modules, null, started, 0, SurfaceVerdict.Compatible, new Dictionary<string, SurfaceVerdict>(), ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>An Altium assembly of the running process by simple name. One that is not loaded yet is resolved by name
    /// in the default load context, exactly as the CLR does when the action first touches one of its types.</summary>
    private static Assembly? LoadedAltiumAssembly(string name)
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
        if (loaded is not null)
            return loaded;
        try { return System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(name)); }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException) { return null; }
    }

    internal static bool HostIncompatible
    {
        get { try { return Current().Host.State == "incompatible"; } catch { return false; } }
    }

    /// <summary>The catalogue with incompatible actions marked unavailable-altium-incompatible (reasons attached).</summary>
    internal static ActionCapability[] Apply(ActionCapability[] capabilities)
    {
        Snapshot snapshot;
        try { snapshot = Current(); } catch { return capabilities; }
        return CapabilityCatalog.WithSurface(capabilities, snapshot.Actions);
    }

    // ---------------------------------------------------------------- qualification records

    internal static JsonArray Records(out string? error)
    {
        var path = RecordsPath;
        lock (Gate)
        {
            try
            {
                var info = new FileInfo(path);
                (DateTime, long)? stamp = info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
                if (stamp != _recordsStamp)
                {
                    _recordsStamp = stamp;
                    _recordsError = null;
                    _records = stamp is null ? [] : AltiumCompatCore.ParseRecords(File.ReadAllText(path));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException or FormatException)
            {
                _recordsStamp = null;
                _records = [];
                _recordsError = $"{path}: {ex.Message}";
            }
            error = _recordsError;
            return _records;
        }
    }

    internal static Dictionary<string, (string Kind, string? At)> Qualification(Snapshot snapshot, IEnumerable<string> families) =>
        AltiumCompatCore.Qualification(Records(out _), snapshot.AltiumVersion, snapshot.Modules, families);

    // ---------------------------------------------------------------- dispatcher preflight

    /// <summary>Before any lease: 409 ALTIUM_SURFACE_INCOMPATIBLE for an action the probe hid (reads and writes), and
    /// 409 ALTIUM_FAMILY_UNQUALIFIED for a write in a family no record qualifies on this Altium build, unless the job is
    /// an `etch upgrade check` write whose every target path is inside its own canary work dir.</summary>
    internal static void Preflight(string action, ActionCapability capability, SelfTestMarker? selfTest)
    {
        var snapshot = Current();
        var refusal = AltiumCompatCore.Refusal(action, capability.Family, capability.Mutating, snapshot.AltiumVersion, snapshot.Host,
            snapshot.Actions.GetValueOrDefault(action), () => Qualification(snapshot, [capability.Family]).ContainsKey(capability.Family),
            selfTest is null ? null : (selfTest.Allowed, selfTest.Reason));
        if (refusal is { } r)
            throw new ApiException(409, r.Code, r.Message, r.Details);
    }

    /// <summary>The one-line job warning while the action's family has no qualification record on this build.</summary>
    internal static string? Warning(ActionCapability capability)
    {
        try
        {
            var snapshot = Current();
            return Qualification(snapshot, [capability.Family]).ContainsKey(capability.Family) ? null
                : AltiumCompatCore.UnqualifiedHint(snapshot.AltiumVersion, capability.Family);
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- GET /v1/altium-compat (contract B)

    internal static object Summary(ActionCapability[] catalogue)
    {
        var snapshot = Current();
        var families = catalogue.Select(c => c.Family).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var qualified = Qualification(snapshot, families);
        Records(out var recordsError);
        var actions = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var capability in catalogue)
        {
            var verdict = snapshot.Actions.GetValueOrDefault(capability.Action) ?? SurfaceVerdict.Compatible;
            actions[capability.Action] = new { state = verdict.State, reasons = verdict.Reasons.Select(r => new { k = r.K, type = r.Type, name = r.Name, why = r.Why }), unverified = verdict.Unverified };
        }
        int Count(string state) => catalogue.Count(c => (snapshot.Actions.GetValueOrDefault(c.Action) ?? SurfaceVerdict.Compatible).State == state);
        return new
        {
            schema = "org.etch.altium-probe",
            version = 1,
            altium_version = snapshot.AltiumVersion,
            modules_sha256 = snapshot.Modules,
            surface_sha256 = snapshot.SurfaceSha256,
            etch_version = EtchVersion,
            probed_utc = snapshot.ProbedUtc,
            duration_ms = snapshot.DurationMs,
            probe_error = snapshot.Error,
            host = new { state = snapshot.Host.State, reasons = snapshot.Host.Reasons.Select(r => new { k = r.K, type = r.Type, name = r.Name, why = r.Why }), message = snapshot.Host.State == "incompatible" ? AltiumCompatCore.HostIncompatibleMessage : null },
            actions,
            families = families.ToDictionary(f => f, f => qualified.TryGetValue(f, out var q)
                ? new { qualification = q.Kind, record_at = q.At } : new { qualification = "unqualified", record_at = (string?)null }),
            counts = new { compatible = Count("compatible"), incompatible = Count("incompatible"), unverified = Count("compatible-unverified") },
            native_bindings = NativeBindings.Summary(),
            records_path = RecordsPath,
            records_error = recordsError
        };
    }
    /// <summary>The new-version notice's view of the probe: the same counts as GET /v1/altium-compat (unverified counts as compatible).</summary>
    internal static AltiumCompatNotice.Input NoticeInput(Snapshot snapshot, ActionCapability[] catalogue)
    {
        var states = catalogue.Select(c => (c.Action, State: (snapshot.Actions.GetValueOrDefault(c.Action) ?? SurfaceVerdict.Compatible).State)).ToArray();
        return new(snapshot.AltiumVersion, snapshot.Modules, snapshot.Host.State == "incompatible", states.Length,
            states.Count(s => s.State != "incompatible"), states.Where(s => s.State == "incompatible").Select(s => s.Action).ToArray(),
            catalogue.Select(c => c.Family).Distinct(StringComparer.Ordinal).Count());
    }

    // ---------------------------------------------------------------- POST /v1/altium-compat/records

    /// <summary>Qualification records from an authenticated client (a Mac client cannot write the host's ProgramData).
    /// The plugin fills in the running build itself. op "append": kind manual (reason required), selftest, or maintainer
    /// (only with the signed list: the plugin verifies its Ed25519 signature with the update key it ships, refuses a lower
    /// serial and takes the families from the entries for this etch version and exactly this Altium build).
    /// op "revoke-manual": removes the manual records of "by" for the running build. op "revoke-manual-families": only
    /// those whose families are ALL in record.families (a wildcard record or one covering other families stays).
    /// op "revoke-manual-records": only the records named by "select" ([{at, families, reason}], the client's dry-run
    /// selection); each selector removes at most one manual record of "by" for the running build with the same families
    /// and reason, the one recorded at "at" or else the closest to it (the plugin stamps its own copy).</summary>
    internal static object AcceptRecord(JsonElement body, ActionCapability[] catalogue)
    {
        JsonFields.Only(body, "altium-compat record request", "op", "record", "list", "bindings", "select");
        var op = JsonFields.String(body, "op") ?? "append";
        if (op == "native-bindings")
            return InstallNativeBindings(body);
        var snapshot = Current();
        if (snapshot.Modules.Count == 0 || snapshot.Modules.Values.Any(v => v is "missing" or "unreadable"))
            throw new ApiException(409, "ALTIUM_BUILD_UNKNOWN", "The running Altium build (module hashes) is unknown; no record was written.");
        if (!body.TryGetProperty("record", out var record) || record.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "record");
        JsonFields.Only(record, "record", "kind", "families", "by", "reason", "evidence", "etch_version");
        var by = JsonFields.String(record, "by") is { Length: > 0 } b ? b : throw new ApiException(400, "FIELD_REQUIRED", "record.by");
        lock (WriteGate)
        {
            var existing = Records(out var error);
            if (error is not null)
                throw new ApiException(409, "ALTIUM_QUALIFICATION_UNREADABLE", "The qualification file cannot be read; etch never rewrites a file it cannot read.", new { error, path = RecordsPath });
            if (op == "revoke-manual")
            {
                var keep = existing.Where(r => !((string?)r?["kind"] == "manual" && (string?)r?["by"] == by && AltiumCompatCore.Applies(r, snapshot.AltiumVersion, snapshot.Modules))).ToArray();
                var removed = existing.Count - keep.Length;
                if (removed > 0)
                    Save(keep);
                return new { status = "revoked", removed, path = RecordsPath };
            }
            if (op == "revoke-manual-families")
            {
                var scope = record.TryGetProperty("families", out _) ? JsonFields.Strings(record, "families").Select(f => f.Trim()).Where(f => f.Length > 0).ToHashSet(StringComparer.Ordinal) : [];
                if (scope.Count == 0 || scope.Contains("*"))
                    throw new ApiException(400, "FIELD_REQUIRED", "record.families (named families; op revoke-manual removes every family)");
                bool InScope(JsonNode? r)
                {
                    var covered = (r?["families"] as JsonArray)?.Select(f => (string?)f ?? "").ToArray() ?? [];
                    return covered.Length > 0 && !covered.Contains("*") && covered.All(scope.Contains);
                }
                var keep = existing.Where(r => !((string?)r?["kind"] == "manual" && (string?)r?["by"] == by && AltiumCompatCore.Applies(r, snapshot.AltiumVersion, snapshot.Modules) && InScope(r))).ToArray();
                var removed = existing.Count - keep.Length;
                if (removed > 0)
                    Save(keep);
                return new { status = "revoked", removed, families = scope.Order(StringComparer.Ordinal).ToArray(), path = RecordsPath };
            }
            if (op == "revoke-manual-records")
            {
                if (!body.TryGetProperty("select", out var select) || select.ValueKind != JsonValueKind.Array || select.GetArrayLength() == 0)
                    throw new ApiException(400, "FIELD_REQUIRED", "select (the records to remove: [{at, families, reason}])");
                var gone = new HashSet<JsonNode?>(ReferenceEqualityComparer.Instance);
                foreach (var item in select.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new ApiException(400, "INVALID_REQUEST", "select items must be objects {at, families, reason}.");
                    JsonFields.Only(item, "select item", "at", "families", "reason");
                    var wantFamilies = item.TryGetProperty("families", out _) ? JsonFields.Strings(item, "families").Select(f => f.Trim()).Where(f => f.Length > 0).Order(StringComparer.Ordinal).ToArray() : [];
                    if (wantFamilies.Length == 0)
                        throw new ApiException(400, "FIELD_REQUIRED", "select[].families");
                    var wantReason = JsonFields.String(item, "reason") ?? "";
                    var at = DateTimeOffset.TryParse(JsonFields.String(item, "at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : (DateTimeOffset?)null;
                    var match = existing.Where(r => !gone.Contains(r) && (string?)r?["kind"] == "manual" && (string?)r?["by"] == by
                            && AltiumCompatCore.Applies(r, snapshot.AltiumVersion, snapshot.Modules) && ((string?)r?["reason"] ?? "") == wantReason
                            && ((r?["families"] as JsonArray)?.Select(f => (string?)f ?? "").Order(StringComparer.Ordinal).SequenceEqual(wantFamilies) ?? false))
                        .OrderBy(r => at is { } t && DateTimeOffset.TryParse((string?)r?["at"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var w) ? Math.Abs((w - t).TotalSeconds) : double.MaxValue)
                        .FirstOrDefault();
                    if (match is not null)
                        gone.Add(match);
                }
                if (gone.Count > 0)
                    Save(existing.Where(r => !gone.Contains(r)).ToArray());
                return new { status = "revoked", removed = gone.Count, path = RecordsPath };
            }
            if (op != "append")
                throw new ApiException(400, "INVALID_REQUEST", "op must be append, revoke-manual, revoke-manual-families or revoke-manual-records.");
            var kind = JsonFields.String(record, "kind") ?? "";
            if (Array.IndexOf(AltiumCompatCore.Kinds, kind) < 0)
                throw new ApiException(400, "ALTIUM_QUALIFICATION_KIND", "kind must be maintainer, selftest or manual.");
            var reason = JsonFields.String(record, "reason") ?? "";
            if (kind == "manual" && reason.Trim().Length == 0)
                throw new ApiException(400, "ALTIUM_QUALIFICATION_REASON", "A manual qualification needs a reason.");
            var known = catalogue.Select(c => c.Family).ToHashSet(StringComparer.Ordinal);
            string[] families;
            JsonNode? evidence = record.TryGetProperty("evidence", out var e) ? JsonNode.Parse(e.GetRawText()) : null;
            if (kind == "maintainer")
            {
                (families, by, evidence) = VerifiedList(body, snapshot);
            }
            else
            {
                families = record.TryGetProperty("families", out _) ? JsonFields.Strings(record, "families").Select(f => f.Trim()).Where(f => f.Length > 0).Distinct().Order(StringComparer.Ordinal).ToArray() : [];
                if (families.Length == 0)
                    throw new ApiException(400, "FIELD_REQUIRED", "record.families");
                if (families.Contains("*"))
                    families = ["*"];
                else if (families.FirstOrDefault(f => !known.Contains(f)) is { } unknown)
                    throw new ApiException(400, "ALTIUM_QUALIFICATION_FAMILY", $"Unknown family {unknown}.");
            }
            var entry = new JsonObject
            {
                ["kind"] = kind,
                ["altium_version"] = snapshot.AltiumVersion,
                ["modules_sha256"] = new JsonObject(snapshot.Modules.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
                ["etch_version"] = JsonFields.String(record, "etch_version") ?? EtchVersion,
                ["families"] = new JsonArray(families.Select(f => (JsonNode?)f).ToArray()),
                ["at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                ["by"] = by,
                ["reason"] = reason,
                ["evidence"] = evidence
            };
            var duplicate = kind == "maintainer" && existing.Any(r => (string?)r?["kind"] == "maintainer" && AltiumCompatCore.Applies(r, snapshot.AltiumVersion, snapshot.Modules)
                && JsonNode.DeepEquals(r?["evidence"], evidence) && JsonNode.DeepEquals(r?["families"], entry["families"]));
            if (!duplicate)
                Save(existing.Append(entry).ToArray());
            return new { status = duplicate ? "present" : "recorded", record = AltiumCompatCore.Sorted(entry), path = RecordsPath };
        }
    }

    private static readonly object WriteGate = new();

    /// <summary>op "native-bindings": a signed binding update ({"bindings": {"data_base64", "signature_base64"}}) for build-specific
    /// native routes on Altium builds this etch does not embed; verified and serial-checked by the plugin itself.</summary>
    private static object InstallNativeBindings(JsonElement body)
    {
        if (!body.TryGetProperty("bindings", out var bindings) || bindings.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "bindings (the signed binding update and its signature)");
        JsonFields.Only(bindings, "bindings", "data_base64", "signature_base64");
        try
        {
            return NativeBindings.InstallUpdate(Convert.FromBase64String(JsonFields.String(bindings, "data_base64") ?? ""),
                Convert.FromBase64String(JsonFields.String(bindings, "signature_base64") ?? ""));
        }
        catch (FormatException) { throw new ApiException(400, "INVALID_REQUEST", "bindings.data_base64 and bindings.signature_base64 must be base64."); }
    }

    private static (string[] Families, string By, JsonNode Evidence) VerifiedList(JsonElement body, Snapshot snapshot)
    {
        if (!body.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "list (the maintainer list and its signature)");
        JsonFields.Only(list, "list", "data_base64", "signature_base64");
        byte[] data, signature;
        try
        {
            data = Convert.FromBase64String(JsonFields.String(list, "data_base64") ?? "");
            signature = Convert.FromBase64String(JsonFields.String(list, "signature_base64") ?? "");
        }
        catch (FormatException) { throw new ApiException(400, "INVALID_REQUEST", "list.data_base64 and list.signature_base64 must be base64."); }
        if (!Ed25519Verify.Verify(SigningKey.Value, data, signature))
            throw new ApiException(409, "ALTIUM_COMPAT_SIGNATURE_INVALID", "The maintainer list's Ed25519 signature does not verify with the update key this etch ships; it was ignored.");
        var parsed = AltiumCompatCore.MaintainerFamilies(data, EtchVersion, snapshot.SurfaceSha256, snapshot.AltiumVersion, snapshot.Modules)
            ?? throw new ApiException(409, "ALTIUM_COMPAT_LIST_INVALID", "The maintainer list is not an org.etch.altium-compat version 1 document.");
        var stored = StoredSerial();
        if (parsed.Serial < stored)
            throw new ApiException(409, "ALTIUM_COMPAT_SERIAL_ROLLBACK", $"The maintainer list has serial {parsed.Serial}, lower than the stored {stored}; it was ignored.");
        if (parsed.Families.Length == 0)
            throw new ApiException(409, "ALTIUM_COMPAT_NO_ENTRY", $"The maintainer list has no entry for etch {EtchVersion} on exactly this Altium {snapshot.AltiumVersion} build.");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
        WriteAtomic(SerialPath, AltiumCompatCore.Sorted(new JsonObject { ["serial"] = parsed.Serial, ["sha256"] = sha })!.ToJsonString() + "\n");
        return (parsed.Families, $"maintainer list serial {parsed.Serial}", new JsonObject { ["list_sha256"] = sha, ["serial"] = parsed.Serial });
    }

    private static long StoredSerial()
    {
        try { return File.Exists(SerialPath) ? JsonNode.Parse(File.ReadAllText(SerialPath))?["serial"]?.GetValue<long>() ?? 0 : 0; }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or FormatException) { return long.MaxValue; }   // unreadable: accept nothing
    }

    internal static readonly Lazy<byte[]> SigningKey = new(() =>
    {
        using var stream = typeof(AltiumCompat).Assembly.GetManifestResourceStream(SigningKeyResource)
            ?? throw new ApiException(503, "ALTIUM_COMPAT_KEY_MISSING", "This etch build carries no update signing key.");
        using var reader = new StreamReader(stream);
        return Ed25519Verify.PublicKeyFromPem(reader.ReadToEnd());
    });

    private static void Save(IEnumerable<JsonNode?> records) => WriteAtomic(RecordsPath, AltiumCompatCore.RecordsDocument(records));

    internal static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stage = path + ".stage-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(stage, text, new System.Text.UTF8Encoding(false));
        File.Move(stage, path, true);
    }

    // ---------------------------------------------------------------- POST /v1/upgrade-check/cleanup

    /// <summary>Delete one finished self-test work dir (only C:\Etch\canaries\upgrade-check-&lt;stamp&gt;; never through a link).</summary>
    internal static object RemoveSelfTestWorkDir(JsonElement body)
    {
        JsonFields.Only(body, "upgrade-check cleanup request", "work_dir");
        var requested = JsonFields.String(body, "work_dir") ?? throw new ApiException(400, "FIELD_REQUIRED", "work_dir");
        var dir = AltiumCompatCore.SelfTestWorkDir(requested, ServerConfig.InstanceId)
            ?? throw new ApiException(400, "UPGRADE_CHECK_WORK_DIR_INVALID", $"work_dir must be {AltiumCompatCore.CanaryRoot}\\upgrade-check-<stamp>.");
        var info = new DirectoryInfo(dir);
        if (!info.Exists)
            return new { status = "absent", work_dir = dir };
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ApiException(409, "UPGRADE_CHECK_WORK_DIR_LINK", "The work dir is a link; nothing was deleted.");
        try { AltiumCompatCore.ClearReadOnly(dir); info.Delete(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ApiException(409, "UPGRADE_CHECK_WORK_DIR_BUSY", "The work dir could not be deleted (a document may still be open in Altium): " + ex.Message, new { work_dir = dir });
        }
        return new { status = "removed", work_dir = dir };
    }
}


/// <summary>The top-level "self_test" field of a job request ({"work_dir", "run"}), with the plugin's verdict.</summary>
internal sealed record SelfTestMarker(string WorkDir, string Run, bool Allowed, string Reason)
{
    /// <summary>The field's raw JSON text as sent; the version-2 job signature covers it.</summary>
    internal string Raw { get; init; } = "";

    internal static SelfTestMarker From(JsonElement value, JsonElement parameters)
    {
        JsonFields.Only(value, "self_test", "work_dir", "run");
        var workDir = JsonFields.String(value, "work_dir") ?? throw new ApiException(400, "FIELD_REQUIRED", "self_test.work_dir");
        var run = JsonFields.String(value, "run") ?? throw new ApiException(400, "FIELD_REQUIRED", "self_test.run");
        var allowed = AltiumCompatCore.SelfTestTargetsInside(parameters, workDir, out var reason, ServerConfig.InstanceId);
        return new SelfTestMarker(workDir, run, allowed, allowed ? "inside the self-test work dir" : reason) { Raw = value.GetRawText() };
    }
}
