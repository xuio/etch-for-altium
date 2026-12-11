using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using DXP;
using Etch.ProviderData;
using MBA = RT_MBA;
using MBA2 = RT_MBA2.SDK;

namespace Etch.Plugin;

internal static partial class MultiBoardAssemblyActions
{
    internal static object Initialize(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.assembly.initialize params", "path", "empty_template_path", "pcb_paths", "mba_paths");
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        MultiBoardPreflight.ForDocument("multiboard.assembly.initialize", path);
        // Without empty_template_path Altium creates the empty MbaDoc itself (OpenNewDocument of the MbaDoc kind).
        var template = JsonFields.String(parameters, "empty_template_path") is { Length: > 0 } supplied ? ServerConfig.Load().RequireAllowedPath(supplied) : null;
        var pcbs = JsonFields.Strings(parameters, "pcb_paths").Select(value => ServerConfig.Load().RequireAllowedPath(value)).ToArray();
        // Nested sub-assemblies: existing MbaDocs added as parts (IMBA2_SDK_Document.AddMBAPart).
        var mbas = parameters.TryGetProperty("mba_paths", out _) ? JsonFields.Strings(parameters, "mba_paths").Select(value => ServerConfig.Load().RequireAllowedPath(value)).ToArray() : [];
        return InitializeCore(client, path, pcbs, template, mbas);
    }

    internal static object InitializeCore(IClient client, string path, string[] pcbs, string? template, string[]? mbas = null)
    {
        if (!path.EndsWith(".MbaDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "MBADOC_EXTENSION_REQUIRED", path);
        if (File.Exists(path))
            throw new ApiException(409, "MBADOC_ALREADY_EXISTS", path);
        if (template is not null && (!File.Exists(template) || !template.EndsWith(".MbaDoc", StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(404, "EMPTY_MBADOC_TEMPLATE_NOT_FOUND", template);
        mbas ??= [];
        if (pcbs.Length + mbas.Length < 2 || pcbs.Length + mbas.Length > 8)
            throw new ApiException(400, "MBA_FIXTURE_PCB_COUNT_INVALID", "Initialize requires 2..8 parts (PcbDocs plus sub-assembly MbaDocs).");
        foreach (var mba in mbas)
            if (!File.Exists(mba) || !mba.EndsWith(".MbaDoc", StringComparison.OrdinalIgnoreCase) || string.Equals(mba, path, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(404, "SUBASSEMBLY_MBADOC_NOT_FOUND", mba);
        foreach (var pcb in pcbs)
            if (!File.Exists(pcb) || !pcb.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(404, "PCBDOC_NOT_FOUND", pcb);
        AutomationModule.LeaseDocumentPaths([path, .. pcbs, .. mbas]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        object? creation = null;
        if (template is not null)
            File.Copy(template, path, false);
        (MBA.IMBA_ServerModule Module, MBA.IMBA_ServerDocument Document, IServerDocument ClientDocument)? active = null;
        try
        {
            if (template is null)
                creation = NativeNewDocument.Create(client, path, "MultiBoardAssembly");
            var context = Open(client, path, allowEmpty: true);
            active = context;
            var sdk = (MBA2.IMBA2_SDK_Document)context.Document;
            var added = new List<object>();
            foreach (var pcb in pcbs)
            {
                var part = sdk.AddPCBPart(pcb) ?? throw new ApiException(422, "MBA_ADD_PCB_REJECTED", pcb);
                added.Add(Part(context.Document, part));
            }
            foreach (var mba in mbas)
            {
                var parts = sdk.AddMBAPart(mba) ?? throw new ApiException(422, "MBA_ADD_SUBASSEMBLY_REJECTED", mba);
                added.Add(new { subassembly = mba, native_part_count = parts.GetCount() });
            }
            var expectedParts = sdk.GetPartCount();
            if (expectedParts < pcbs.Length + mbas.Length)
                throw new ApiException(422, "MBA_INITIALIZE_PART_COUNT", path, new { expected_at_least = pcbs.Length + mbas.Length, actual = expectedParts });
            sdk.SetModified(true);
            context.ClientDocument.SetModified(true);
            PcbPreSave.Clear(context.ClientDocument);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(context.ClientDocument.DoSafeFileSave("")) || context.ClientDocument.GetModified())
                throw new ApiException(422, "MBADOC_SAVE_REJECTED", "MultiBoardAssembly document-owned FileSave rejected the initialized MbaDoc.");
            ForegroundLease.CloseDocument(client, context.ClientDocument);
            active = null;
            client.StopServer("MultiBoardAssembly", true);
            var reopened = Open(client, path);
            active = reopened;
            var readback = Inspect(client, JsonSerializer.SerializeToElement(new
            {
                path
            }, JsonOptions.Default));
            var count = JsonSerializer.SerializeToElement(readback, JsonOptions.Default).GetProperty("part_count").GetInt32();
            if (count != expectedParts)
                throw new ApiException(422, "MBA_INITIALIZE_READBACK_MISMATCH", "", new
                {
                    expected = expectedParts,
                    actual = count
                });
            ForegroundLease.CloseDocument(client, reopened.ClientDocument);
            active = null;
            client.StopServer("MultiBoardAssembly", true);
            return new
            {
                status = "initialized",
                path,
                sha256 = Hash(path),
                part_count = count,
                parts = added,
                readback,
                creation,
                authority = template is null
                    ? "IClient.OpenNewDocument (MbaDoc kind, no template) plus IMBA2_SDK_Document.AddPCBPart and target-document FileSave close/reopen readback"
                    : "native empty MbaDoc template plus IMBA2_SDK_Document.AddPCBPart and target-document FileSave close/reopen readback"
            };
        }
        catch (Exception error)
        {
            try
            {
                if (active is not null)
                    ForegroundLease.CloseDocument(client, active.Value.ClientDocument);
                client.StopServer("MultiBoardAssembly", true);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception cleanup) { throw new ApiException(500, "MBA_INITIALIZE_CLEANUP_FAILED", "", new { error = error.ToString(), cleanup = cleanup.ToString() }); }
            throw new ApiException(422, "MBA_INITIALIZE_FAILED", "Native lightweight MbaDoc initialization failed and was removed.", new
            {
                error = error.ToString(),
                native_code = (error as ApiException)?.Code,
                native_details = (error as ApiException)?.Details
            });
        }
    }

    internal static object MatingCandidates(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.assembly.mating_candidates params", "path", "part_ids", "ray_radius");
        var path = PathValue(parameters, "path");
        MultiBoardPreflight.ForDocument("multiboard.assembly.mating_candidates", path);
        var context = Open(client, path);
        var sdk = (MBA2.IMBA2_SDK_Document)context.Document;
        WaitLoaded(sdk);
        var requested = IntArray(parameters, "part_ids").ToHashSet();
        var radiusNm = JsonFields.LengthString(parameters, "ray_radius")?.Nm ?? 1_000_000;      // H170: unit string, default 1mm
        var radius = radiusNm / 1e6;                                                             // MBA SDK lengths are mm
        if (radiusNm <= 0)
            throw new ApiException(400, "MBA_RAY_RADIUS_INVALID", "");
        var rows = new List<object>();
        for (var index = 0; index < sdk.GetPartCount(); index++)
        {
            var part = sdk.GetPart(index);
            if (requested.Count > 0 && !requested.Contains(part.GetPartId()))
                continue;
            var bounds = BoundsValues(context.Document, part);
            var cx = (bounds.MinX + bounds.MaxX) / 2;
            var cy = (bounds.MinY + bounds.MaxY) / 2;
            var cz = (bounds.MinZ + bounds.MaxZ) / 2;
            var margin = Math.Max(10.0, Math.Max(bounds.MaxX - bounds.MinX, Math.Max(bounds.MaxY - bounds.MinY, bounds.MaxZ - bounds.MinZ)) + 10.0);
            var transform = part.GetTransform();
            var rays = new[] { ("left", TransformPosition(transform, new MBA2.TMBAVec3 { X = bounds.MinX - margin, Y = cy, Z = cz }), TransformDirection(transform, new MBA2.TMBAVec3 { X = 1, Y = 0, Z = 0 })), ("right", TransformPosition(transform, new MBA2.TMBAVec3 { X = bounds.MaxX + margin, Y = cy, Z = cz }), TransformDirection(transform, new MBA2.TMBAVec3 { X = -1, Y = 0, Z = 0 })), ("front", TransformPosition(transform, new MBA2.TMBAVec3 { X = cx, Y = bounds.MinY - margin, Z = cz }), TransformDirection(transform, new MBA2.TMBAVec3 { X = 0, Y = 1, Z = 0 })), ("back", TransformPosition(transform, new MBA2.TMBAVec3 { X = cx, Y = bounds.MaxY + margin, Z = cz }), TransformDirection(transform, new MBA2.TMBAVec3 { X = 0, Y = -1, Z = 0 })), ("bottom", TransformPosition(transform, new MBA2.TMBAVec3 { X = cx, Y = cy, Z = bounds.MinZ - margin }), TransformDirection(transform, new MBA2.TMBAVec3 { X = 0, Y = 0, Z = 1 })), ("top", TransformPosition(transform, new MBA2.TMBAVec3 { X = cx, Y = cy, Z = bounds.MaxZ + margin }), TransformDirection(transform, new MBA2.TMBAVec3 { X = 0, Y = 0, Z = -1 })) };
            foreach (var ray in rays)
                try
                {
                    var face = sdk.FindFaceOfPartByRay(part, ray.Item2, ray.Item3, radius);
                    if (face is null)
                        continue;
                    var item = sdk.FindNearestMatingItemOfFaceByRay(face, ray.Item2, ray.Item3);
                    if (item is null)
                        continue;
                    var component = face.GetComponent();
                    rows.Add(new
                    {
                        part_id = part.GetPartId(),
                        part = part.GetName(),
                        side = ray.Item1,
                        component_id = component?.GetComponentId(),
                        component = component?.GetName(),
                        face_id = face.GetFaceId(),
                        face_glyph_index = item.GetFaceGlyphIndex(),
                        ray_origin = LengthVector(ray.Item2),
                        ray_direction = Vector(ray.Item3),
                        ray_radius = LengthCore.FormatLength(radiusNm, "mm")
                    });
                }
                catch { }
        }
        return new
        {
            path,
            sha256 = Hash(path),
            candidate_count = rows.Count,
            candidates = rows,
            authority = "typed IMBA2 FindFaceOfPartByRay/FindNearestMatingItemOfFaceByRay stable native face resolution"
        };
    }

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.assembly.inspect params", "path", "artifact_path");
        var path = PathValue(parameters, "path");
        MultiBoardPreflight.ForDocument("multiboard.assembly.inspect", path);
        var context = Open(client, path);
        var sdk = context.Document as MBA2.IMBA2_SDK_Document ?? throw new ApiException(503, "MBA_SDK_DOCUMENT_UNAVAILABLE", context.Document.GetType().FullName ?? string.Empty);
        WaitLoaded(sdk);
        var parts = new List<object>();
        for (var index = 0; index < sdk.GetPartCount(); index++)
        {
            var part = sdk.GetPart(index);
            parts.Add(Part(context.Document, part));
        }
        var data = sdk.GetDataModel();
        var mates = data.GetMates();
        var core = context.Document.GetState_DataModel();
        var result = new
        {
            schema = "org.etch.multiboard-assembly-native",
            version = "1.0.0",
            path,
            sha256 = Hash(path),
            unit = sdk.GetDocumentUnit().ToString(),
            part_count = sdk.GetPartCount(),
            sdk_data_part_count = data.GetParts().GetCount(),
            super_assembly_count = core.GetSuperAssemblies().GetCount(),
            parts,
            mate_count = mates.GetCount(),
            mates = Rows(mates, Mate),
            supports_own_save = sdk.GetSupportsOwnSave(),
            authority = "AD26 MultiBoardAssembly IMBA_ServerDocument plus IMBA2_SDK_Document typed native model"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    /// <summary>
    /// Multi-board mechanical validation, schema 3.0.0 (C3 §3c/§3d, design rule). The
    /// etch-side cross-board BREP check (<see cref="MultiBoardBrepCheck"/>) is the primary verdict
    /// and gates <c>passed</c>; native MBA Check Collisions (command 27, ~700 s, misses
    /// same-component overlaps) runs only with <c>native_cross_check=true</c>, its findings are
    /// reported side by side, and any unwaived native collision also fails <c>passed</c> (a native
    /// violation is never overruled). The MBA engine (<c>System.MBAEngine.UseOpenCascade</c>) is read
    /// and tagged, never switched; <c>expected_engine</c> refuses a mismatch before native work.
    /// Read-only: the MbaDoc and every referenced source must be saved, hashes are re-checked and the
    /// MBA model state must be unchanged.
    /// </summary>
    internal static object Validate(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.assembly.validate params", "path", "waiver_path", "artifact_path", "expected_engine", "native_cross_check", "cross_board_check",
            "clearance_mm", "max_components", "frame_tolerance_mm", "scratch_directory");
        var path = PathValue(parameters, "path");
        MultiBoardPreflight.ForDocument("multiboard.assembly.validate", path);
        var engine = Engine(client);
        if (JsonFields.String(parameters, "expected_engine") is string expectedEngine)
        {
            if (expectedEngine is not ("opencascade" or "c3d"))
                throw new ApiException(400, "MBA_ENGINE_INVALID", expectedEngine, new { allowed = new[] { "opencascade", "c3d" } });
            if (engine.name != expectedEngine)
                throw new ApiException(409, "MBA_ENGINE_MISMATCH", "The active MultiBoardAssembly engine differs from expected_engine; etch never switches engines.", new { expected = expectedEngine, engine });
        }
        var nativeCrossCheck = JsonFields.Bool(parameters, "native_cross_check", false);
        var crossBoard = JsonFields.Bool(parameters, "cross_board_check", true);
        if (!nativeCrossCheck && !crossBoard)
            throw new ApiException(400, "MBA_VALIDATION_SCOPE_EMPTY", "Enable cross_board_check and/or native_cross_check.");
        var options = new MultiBoardBrepCheck.Options(JsonFields.Double(parameters, "clearance_mm", 0), JsonFields.Int(parameters, "max_components", 400),
            JsonFields.Double(parameters, "frame_tolerance_mm", 1e-4), JsonFields.String(parameters, "scratch_directory") is string scratch ? ServerConfig.Load().RequireAllowedPath(scratch) : null);
        if (!double.IsFinite(options.ClearanceMm) || options.ClearanceMm < 0 || options.ClearanceMm > 100)
            throw new ApiException(400, "MBA_CLEARANCE_INVALID", options.ClearanceMm.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (options.MaxComponents < 1 || options.MaxComponents > 5000)
            throw new ApiException(400, "MBA_MAX_COMPONENTS_INVALID", options.MaxComponents.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!double.IsFinite(options.FrameToleranceMm) || options.FrameToleranceMm <= 0 || options.FrameToleranceMm > 0.01)
            throw new ApiException(400, "MBA_FRAME_TOLERANCE_INVALID", options.FrameToleranceMm.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var mbaHash = Hash(path);
        var waivers = Waivers(path, parameters, mbaHash);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var context = Open(client, path);
        var sdk = context.Document as MBA2.IMBA2_SDK_Document ?? throw new ApiException(503, "MBA_SDK_DOCUMENT_UNAVAILABLE", context.Document.GetType().FullName ?? string.Empty);
        WaitLoaded(sdk);
        if (context.ClientDocument.GetModified())
            throw new ApiException(409, "MBA_INPUT_UNSAVED", "The MbaDoc has unsaved changes; validation and waivers bind to the saved file.", new { path });
        var identities = Identities(sdk);
        // Native first, while the MbaDoc view is still the shown document (command 27 is a view
        // command); the BREP check later opens and closes referenced PcbDocs.
        var nativeTimer = System.Diagnostics.Stopwatch.StartNew();
        var native = nativeCrossCheck ? ReOverlay.Require(o => o.MultiBoardAssembly, "multiboard_assembly.native_collisions").NativeCollisions(context.Document, path, identities) : null;
        nativeTimer.Stop();
        var brep = crossBoard ? MultiBoardBrepCheck.Run(client, path, context.Document, sdk, identities, options) : null;
        if (Hash(path) != mbaHash)
            throw new ApiException(500, "MBA_VALIDATE_MUTATED_FILE", path);
        if (context.ClientDocument.GetModified())
            throw new ApiException(500, "MBA_VALIDATE_DIRTIED_INPUT", "The read-only validation dirtied the MbaDoc.", new { path });
        var brepStatus = brep?.Status ?? "skipped";
        var errors = brep?.Errors.ToList() ?? [];
        // With the native cross-check on, every native cross-part collision is looked up in the etch
        // verdicts (C3 §3d.5). One the etch check calls clear (or never examined) contradicts its
        // frame: the etch results are discarded. Contact/unresolved verdicts are reported as not
        // confirmed (the native collision fails `passed` either way; it is never overruled).
        object? agreement = null;
        if (brep is not null && native is not null && brepStatus == "ran")
        {
            var crossPart = native.Where(n => n.LeftKey.Part != n.RightKey.Part && n.LeftKey.Part >= 0 && n.RightKey.Part >= 0).ToArray();
            string Verdict(NativeCollision n) => brep.Verdicts.TryGetValue(MultiBoardBrepCheck.PairKey(n.LeftKey, n.RightKey), out var v) ? v : "not-examined";
            var missed = crossPart.Where(n => Verdict(n) is "clear" or "not-examined").Select(n => new { collision_id = n.Id, etch_verdict = Verdict(n) }).ToArray();
            var notConfirmed = crossPart.Where(n => Verdict(n) is not ("overlap" or "clear" or "not-examined")).Select(n => new { collision_id = n.Id, etch_verdict = Verdict(n) }).ToArray();
            var nativeIds = native.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            agreement = new
            {
                native_cross_part = crossPart.Length,
                reproduced_as_overlap = crossPart.Count(n => Verdict(n) == "overlap"),
                not_confirmed = notConfirmed,
                contradicted = missed,
                etch_only_overlaps = brep.Findings.Count(f => f.Kind == "overlap" && !nativeIds.Contains(f.CollisionId))
            };
            if (missed.Length > 0)
            {
                brepStatus = "frame-unqualified";
                errors.Add(new { code = "MBA_OCC_FRAME_UNQUALIFIED", message = "Native cross-part collisions the etch check calls clear; its results are discarded.", native_collisions = missed });
            }
        }
        var findings = new List<Dictionary<string, object?>>();
        if (brepStatus == "ran")
            foreach (var finding in brep!.Findings)
                findings.Add(FindingRow(finding.CollisionId, finding.Left, finding.Right, "etch-native-brep", engine.name, waivers, new()
                {
                    ["kind"] = finding.Kind,
                    ["code"] = finding.Code,
                    ["distance_mm"] = finding.DistanceMm,
                    ["common_solids"] = finding.CommonSolids,
                    ["penetration_mm"] = null,
                    ["closest_points_mm"] = finding.ClosestPointsMm,
                    ["left_body_source"] = finding.LeftSource,
                    ["right_body_source"] = finding.RightSource,
                    ["detail"] = finding.Detail
                }));
        foreach (var finding in native ?? [])
            findings.Add(FindingRow(finding.Id, finding.Left, finding.Right, "native-check-collisions", engine.name, waivers, new() { ["kind"] = "collision" }));
        // Design rule: a contact (distance 0, no overlap) is reported but does not fail
        // `passed`; overlap, unresolved, below-clearance (clearance_mm > 0) and every native
        // collision still do. Suspect Commons stay unresolved.
        foreach (var row in findings)
            row["gating"] = !((string?)row["source"] == "etch-native-brep" && (string?)row["kind"] == "contact");
        int Unwaived(string source) => findings.Count(row => (string?)row["source"] == source && (string?)row["disposition"] != "waived" && (bool)row["gating"]!);
        var brepUnwaived = Unwaived("etch-native-brep");
        // The ids this run reported are the only ones multiboard.assembly.waivers.apply accepts for this MbaDoc hash.
        try { CollisionWaiverIds.Record(ServerConfig.Root, mbaHash, findings.Select(row => (string)row["collision_id"]!)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        var nativeUnwaived = Unwaived("native-check-collisions");
        var unwaived = brepUnwaived + nativeUnwaived;
        var contacts = findings.Count(row => !(bool)row["gating"]! && (string?)row["disposition"] != "waived");
        var brepPassed = brep is null || (brepStatus == "ran" && brepUnwaived == 0 && errors.Count == 0);
        var passed = brepPassed && nativeUnwaived == 0;
        timer.Stop();
        var result = new
        {
            schema = "org.etch.multiboard-mechanical-validation",
            version = "3.0.0",
            status = passed ? "passed" : "failed",
            passed,
            path,
            sha256 = mbaHash,
            engine,
            waiver_path = WaiverPath(path, parameters),
            part_count = sdk.GetPartCount(),
            collision_count = findings.Count,
            waived_collision_count = findings.Count(row => (string?)row["disposition"] == "waived"),
            unwaived_collision_count = unwaived,
            unwaived_contact_count = contacts,
            gating = "overlap, unresolved, below-clearance and native collisions fail passed; contact (distance 0) is reported only (design rule)",
            findings,
            cross_board = brep is null ? (object)new { status = "skipped" } : new { status = brepStatus, primary = true, unwaived = brepUnwaived, errors, native_agreement = agreement, report = brep.Report },
            native = native is null ? (object)new { status = "skipped", reason = "native_cross_check=false (design rule: optional slow cross-check)" } : new { status = "ran", collision_count = native.Count, unwaived = nativeUnwaived, elapsed_s = nativeTimer.Elapsed.TotalSeconds },
            elapsed_s = timer.Elapsed.TotalSeconds,
            authority = "etch-side native PCB BREP cross-board check in the installed OCC kernel (primary) plus optional AD26 native Check Collisions cross-check, hash-bound project-local reviewed waiver dispositions"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal sealed record NativeCollision(string Id, object Left, object Right, (int Part, int Component) LeftKey, (int Part, int Component) RightKey);
    private static Dictionary<string, object?> FindingRow(string id, object left, object right, string source, string engine, Dictionary<string, Waiver> waivers, Dictionary<string, object?> extra)
    {
        waivers.TryGetValue(id, out var waiver);
        var active = waiver is not null && (waiver.ExpiresUtc is null || waiver.ExpiresUtc > DateTimeOffset.UtcNow);
        var row = new Dictionary<string, object?>
        {
            ["collision_id"] = id,
            ["source"] = source,
            ["engine"] = engine,
            ["left"] = left,
            ["right"] = right,
            ["disposition"] = active ? "waived" : waiver is null ? "unwaived" : "waiver-expired",
            ["waiver"] = active ? waiver : null
        };
        foreach (var (key, value) in extra)
            row[key] = value;
        return row;
    }

    /// <summary>Active MBA engine, read from <c>System.MBAEngine.UseOpenCascade</c> (read only; never written).</summary>
    internal sealed record EngineInfo(bool? use_open_cascade, string name, string source);
    internal static EngineInfo Engine(IClient client)
    {
        const string key = "System.MBAEngine.UseOpenCascade";
        const string source = "IClient.Internal_GetInternalOptions IInternalOptions.ReadBoolean(System.MBAEngine.UseOpenCascade)";
        try
        {
            if (client.Internal_GetInternalOptions() is RT_ClientServerInterface.IInternalOptions options && options.OptionExists(key))
            {
                var value = options.ReadBoolean(key);
                return new(value, value ? "opencascade" : "c3d", source);
            }
        }
        catch (COMException) { }
        catch (InvalidCastException) { }
        return new(null, "unknown", source);
    }

    internal static object ApplyWaivers(JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.assembly.waivers.apply params", "path", "expected_sha256", "waiver_path", "waivers");
        var path = PathValue(parameters, "path");
        var hash = Hash(path);
        if (!FileSha256.Matches(Required(parameters, "expected_sha256"), hash))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                actual = hash
            });
        var target = WaiverPath(path, parameters);
        if (Path.GetDirectoryName(target) != Path.GetDirectoryName(path))
            throw new ApiException(409, "WAIVER_NOT_PROJECT_LOCAL", "Collision waivers must remain next to the MbaDoc.");
        if (!parameters.TryGetProperty("waivers", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "WAIVERS_REQUIRED", "");
        var rows = new List<object>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values.EnumerateArray())
        {
            // engine/source are provenance only (C3 §5.7): IDs are engine-independent and an etch
            // BREP finding shares the native ID of the same part/component pair.
            JsonFields.Only(value, "collision waiver", "collision_id", "reviewer", "reason", "expires_utc", "threshold", "engine", "source");
            var id = Required(value, "collision_id");
            if (!ids.Add(id))
                throw new ApiException(400, "DUPLICATE_COLLISION_WAIVER", id);
            var reviewer = Required(value, "reviewer");
            var reason = Required(value, "reason");
            if (reason.Length < 8)
                throw new ApiException(400, "WAIVER_REASON_TOO_SHORT", id);
            DateTimeOffset? expires = null;
            var expiryText = value.TryGetProperty("expires_utc", out var expiry) && expiry.ValueKind == JsonValueKind.String ? expiry.GetString() : null;
            if (expiryText is not null)
            {
                if (!DateTimeOffset.TryParse(expiryText, out var parsedExpiry))
                    throw new ApiException(400, "WAIVER_EXPIRY_INVALID", id);
                expires = parsedExpiry;
            }
            rows.Add(new
            {
                collision_id = id,
                reviewer,
                reason,
                expires_utc = expires,
                threshold = value.TryGetProperty("threshold", out var t) ? t.Clone() : JsonDocument.Parse("null").RootElement.Clone(),
                engine = JsonFields.String(value, "engine") is string engine ? engine is "opencascade" or "c3d" or "unknown" ? engine : throw new ApiException(400, "MBA_ENGINE_INVALID", engine) : null,
                source = JsonFields.String(value, "source") is string source ? source is "etch-native-brep" or "native-check-collisions" ? source : throw new ApiException(400, "WAIVER_SOURCE_INVALID", source) : null
            });
        }
        // A waiver names a collision the last validation of this exact MbaDoc reported; an invented id is refused.
        var requestedIds = values.EnumerateArray().Select(value => Required(value, "collision_id")).ToArray();
        var unknown = CollisionWaiverIds.UnknownIndexes(ServerConfig.Root, hash, requestedIds)
            ?? throw new ApiException(409, CollisionWaiverIds.ValidationRequiredCode,
                "Run multiboard.assembly.validate on this MbaDoc first: waivers name collision ids from the findings of a validation of the same file (sha256).");
        if (unknown.Length > 0)
            throw new ApiException(409, CollisionWaiverIds.UnknownCode,
                "The last multiboard.assembly.validate of this MbaDoc did not report these collision ids; waive only reported findings.", new
                {
                    unknown_count = unknown.Length,
                    waiver_indexes = unknown
                });
        var body = new
        {
            schema = "org.etch.multiboard-collision-waivers",
            version = "1.0.0",
            mbadoc_path = path,
            mbadoc_sha256 = hash,
            updated_utc = DateTimeOffset.UtcNow,
            waivers = rows
        };
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(body, JsonOptions.Indented), new UTF8Encoding(false));
        File.Move(temporary, target, true);
        return new
        {
            status = "applied",
            path = target,
            sha256 = Hash(target),
            mbadoc_sha256 = hash,
            waiver_count = rows.Count,
            authority = "versioned project-local sidecar bound to exact MbaDoc hash and stable collision IDs"
        };
    }

    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.assembly.plan params", "path", "expected_sha256", "part_transforms", "mate_updates", "mate_creates", "mate_removals", "step_parts");
        var path = PathValue(parameters, "path");
        var expected = Required(parameters, "expected_sha256");
        var actual = Hash(path);
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual
            });
        var transforms = Array(parameters, "part_transforms");
        var mates = Array(parameters, "mate_updates");
        var creates = Array(parameters, "mate_creates");
        var removals = IntArray(parameters, "mate_removals");
        foreach (var value in transforms)
        {
            JsonFields.Only(value, "part transform", "part_id", "matrix");
            MatrixValue(value.GetProperty("matrix"));
        }
        foreach (var value in mates)
            JsonFields.Only(value, "mate update", "mate_id", "mate_type", "orientation", "offset", "rotation");
        foreach (var value in creates)
        {
            JsonFields.Only(value, "mate create", "item_a", "item_b", "mate_type", "orientation", "offset", "rotation");
            ValidateMateItem(value.GetProperty("item_a"));
            ValidateMateItem(value.GetProperty("item_b"));
            _ = Enum.Parse<RT_MBA.Types.TMBAMateType>(Required(value, "mate_type"), true);
            _ = Enum.Parse<RT_MBA.Types.TMBAMateOrientation>(Required(value, "orientation"), true);
        }
        if (removals.Length != removals.Distinct().Count())
            throw new ApiException(400, "MBA_DUPLICATE_MATE_REMOVAL", "");
        var stepParts = StepParts(parameters);
        // Read-only BREP preflight when the PCB server (installed OCC) is already up; Apply always
        // repeats it before any write, so a CSG placeholder never reaches the MbaDoc.
        var preflight = stepParts.Length == 0 || PCB.GlobalVars.PCBServer is null ? null : stepParts.Select(step => MultiBoardBrepCheck.StepPreflight(step.Path)).ToArray();
        var plan = JsonSerializer.SerializeToNode(new
        {
            schema = "org.etch.multiboard-assembly-plan",
            version = "2.0.0",
            path,
            native_sha256 = actual,
            part_transforms = transforms,
            mate_updates = mates,
            mate_creates = creates,
            mate_removals = removals,
            preserves_unowned_parts = true,
            preserves_unowned_mates = true,
            mutation_scope = "existing part transforms plus stable-face native mate create/update/remove"
        }, JsonOptions.Default)!.AsObject();
        if (stepParts.Length > 0)
        {
            // Additive: plans without STEP parts keep their 2.0.0 shape and hash.
            plan["version"] = "2.1.0";
            plan["mutation_scope"] = "existing part transforms, stable-face native mate create/update/remove and add-only STEP parts";
            plan["step_parts"] = JsonSerializer.SerializeToNode(stepParts.Select(step => new { step_path = step.Path, step_sha256 = step.Sha256, matrix = Matrix(step.Matrix) }).ToArray(), JsonOptions.Default);
        }
        return new
        {
            plan,
            plan_hash = CanonicalJson.Hash(plan),
            step_preflight = preflight ?? (stepParts.Length == 0 ? null : (object)"deferred to apply (PCB server not started)"),
            authority = "typed IMBA2_SDK_Document native mutation plan with ray-resolved stable face identity"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        // Fail before any change when the request needs the overlay (mate removals).
        if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("mate_removals", out var requestedRemovals) &&
            requestedRemovals.ValueKind == JsonValueKind.Array && requestedRemovals.GetArrayLength() > 0)
            ReOverlay.Require(o => o.MultiBoardAssembly, "multiboard_assembly.mate_removals");
        JsonFields.Only(parameters, "multiboard.assembly.apply params", "path", "expected_sha256", "part_transforms", "mate_updates", "mate_creates", "mate_removals", "step_parts", "expected_plan_hash", "fault_after");
        MultiBoardPreflight.ForDocumentParameter("multiboard.assembly.apply", parameters);
        // Rollback proof hook (not part of the plan hash): a deliberate failure after the native save
        // ("save") or after the reopen readback ("readback"), so the byte-exact restore and the cold
        // native readback of the restored file are exercised on a real saved mutation.
        var faultAfter = JsonFields.String(parameters, "fault_after");
        if (faultAfter is not (null or "save" or "readback"))
            throw new ApiException(400, "MBA_FAULT_AFTER_INVALID", faultAfter, new { allowed = new[] { "save", "readback" } });
        var planParams = JsonSerializer.SerializeToElement(new
        {
            path = Required(parameters, "path"),
            expected_sha256 = Required(parameters, "expected_sha256"),
            part_transforms = parameters.TryGetProperty("part_transforms", out var p) ? p.Clone() : JsonDocument.Parse("[]").RootElement.Clone(),
            mate_updates = parameters.TryGetProperty("mate_updates", out var m) ? m.Clone() : JsonDocument.Parse("[]").RootElement.Clone(),
            mate_creates = parameters.TryGetProperty("mate_creates", out var c) ? c.Clone() : JsonDocument.Parse("[]").RootElement.Clone(),
            mate_removals = parameters.TryGetProperty("mate_removals", out var r) ? r.Clone() : JsonDocument.Parse("[]").RootElement.Clone(),
            step_parts = parameters.TryGetProperty("step_parts", out var sp) ? sp.Clone() : JsonDocument.Parse("[]").RootElement.Clone()
        }, JsonOptions.Default);
        var planned = JsonSerializer.SerializeToElement(Plan(planParams), JsonOptions.Default);
        var actualPlan = planned.GetProperty("plan_hash").GetString()!;
        if (!FileSha256.Matches(Required(parameters, "expected_plan_hash"), actualPlan))
            throw new ApiException(409, "MBA_PLAN_STALE", "", new
            {
                actual = actualPlan
            });
        var path = PathValue(parameters, "path");
        // Enclosure STEP parts (C3 §3e, add-only): BREP preflight before any write; a CSG BLOCK
        // placeholder (no solid) is refused here, never added.
        var stepParts = StepParts(parameters);
        var stepInfo = new List<MultiBoardBrepCheck.StepInfo>();
        if (stepParts.Length > 0)
        {
            client.StartServer("PCB");
            stepInfo.AddRange(stepParts.Select(step => MultiBoardBrepCheck.StepPreflight(step.Path)));
            AutomationModule.LeaseDocumentPaths(stepParts.Select(step => step.Path).ToArray());
        }
        var backup = Backup(path);
        var input = Hash(path);
        (MBA.IMBA_ServerModule Module, MBA.IMBA_ServerDocument Document, IServerDocument ClientDocument)? active = null;
        var phase = "open";
        var cacheMutations = new List<object>();
        string? coldBefore = null;
        try
        {
            var context = Open(client, path);
            active = context;
            var sdk = (MBA2.IMBA2_SDK_Document)context.Document;
            WaitLoaded(sdk);
            coldBefore = ColdState(sdk);
            LeaseReferencedParts(path, sdk);
            sdk.SetModified(true);
            var mateCountBefore = sdk.GetDataModel().GetMates().GetCount();
            var partsBefore = Enumerable.Range(0, sdk.GetPartCount()).Select(sdk.GetPart).ToDictionary(part => part.GetPartId(), part => part.GetTransform());
            phase = "part-transforms";
            foreach (var value in Array(parameters, "part_transforms"))
            {
                var id = value.GetProperty("part_id").GetInt32();
                if (!Enumerable.Range(0, sdk.GetPartCount()).Select(sdk.GetPart).Any(part => part.GetPartId() == id))
                    throw new ApiException(404, "MBA_PART_NOT_FOUND", id.ToString());
                sdk.SetPartTransformByPartId(id, MatrixValue(value.GetProperty("matrix")));
            }
            phase = "mate-removals";
            var mates = sdk.GetDataModel().GetMates();
            foreach (var id in IntArray(parameters, "mate_removals"))
                cacheMutations.Add(ReOverlay.Require(o => o.MultiBoardAssembly, "multiboard_assembly.mate_removals").RemoveMate(context.Document, path, FindMate(mates, id), id));
            var mateCountAfterRemovals = sdk.GetDataModel().GetMates().GetCount();
            if (mateCountAfterRemovals != mateCountBefore - IntArray(parameters, "mate_removals").Length)
                throw new ApiException(422, "MBA_MATE_REMOVE_IN_MEMORY_MISMATCH", "", new
                {
                    mate_count_before = mateCountBefore,
                    mate_count_after = mateCountAfterRemovals,
                    cache_mutations = cacheMutations
                });
            phase = "mate-updates";
            foreach (var value in Array(parameters, "mate_updates"))
            {
                var id = value.GetProperty("mate_id").GetInt32();
                var mate = FindMate(sdk.GetDataModel().GetMates(), id);
                if (JsonFields.String(value, "mate_type") is string type)
                    sdk.SetMateType(mate, Enum.Parse<RT_MBA.Types.TMBAMateType>(type, true));
                if (JsonFields.String(value, "orientation") is string orientation)
                    sdk.SetMateOrientation(mate, Enum.Parse<RT_MBA.Types.TMBAMateOrientation>(orientation, true));
                ApplyMateSettings(sdk, mate, value);
            }
            phase = "mate-creates";
            var created = new List<object>();
            foreach (var value in Array(parameters, "mate_creates"))
            {
                var itemA = ResolveMateItem(sdk, value.GetProperty("item_a"));
                var itemB = ResolveMateItem(sdk, value.GetProperty("item_b"));
                var mate = sdk.AddMate4(itemA, itemB, Enum.Parse<RT_MBA.Types.TMBAMateType>(Required(value, "mate_type"), true), Enum.Parse<RT_MBA.Types.TMBAMateOrientation>(Required(value, "orientation"), true)) ?? throw new ApiException(422, "MBA_MATE_CREATE_REJECTED", "");
                ApplyMateSettings(sdk, mate, value);
                created.Add(Mate(mate));
            }
            phase = "step-parts";
            foreach (var step in stepParts)
            {
                var added = sdk.AddSTEPPart(step.Path) ?? throw new ApiException(422, "MBA_ADD_STEP_REJECTED", step.Path);
                sdk.SetPartTransformByPartId(added.GetPartId(), step.Matrix);
            }
            // Every mate that must exist after the save, by content: native mate IDs are renumbered
            // on reopen (removing mate 0 of {0,1} turns the survivor into 0), and UpdateAllParts
            // after a transform can drop a remaining mate (seen live).
            var expectedMates = MateContents(sdk.GetDataModel().GetMates());
            phase = "save";
            if (Array(parameters, "part_transforms").Length > 0)
                sdk.UpdateAllParts();
            sdk.SetModified(true);
            context.ClientDocument.SetModified(true);
            PcbPreSave.Clear(context.ClientDocument);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(context.ClientDocument.DoSafeFileSave("")) || context.ClientDocument.GetModified())
                throw new ApiException(422, "MBADOC_SAVE_REJECTED", path, new
                {
                    native_save = "DXP.IServerDocument.DoSafeFileSave (document-owned save)"
                });
            if (faultAfter == "save")
                throw new ApiException(422, "MBA_FORCED_FAULT", "Deliberate fault after the native MbaDoc save.", new { fault_after = faultAfter, saved_sha256 = Hash(path) });
            phase = "reload";
            ForegroundLease.CloseDocument(client, context.ClientDocument);
            active = null;
            client.StopServer("MultiBoardAssembly", true);
            var reopened = Open(client, path);
            active = reopened;
            var reopenedSdk = (MBA2.IMBA2_SDK_Document)reopened.Document;
            WaitLoaded(reopenedSdk);
            phase = "readback";
            var afterMates = reopenedSdk.GetDataModel().GetMates();
            // The reopened mates must equal the intended set exactly (removed ones absent, updated
            // and created ones present with their values, every untouched mate preserved).
            var actualMates = MateContents(afterMates);
            if (!actualMates.SequenceEqual(expectedMates, StringComparer.Ordinal))
                throw new ApiException(422, "MBA_MATE_READBACK_MISMATCH", "The reopened mates differ from the intended result; nothing was kept.", new
                {
                    missing = expectedMates.Except(actualMates, StringComparer.Ordinal).ToArray(),
                    unexpected = actualMates.Except(expectedMates, StringComparer.Ordinal).ToArray(),
                    expected_count = expectedMates.Length,
                    actual_count = actualMates.Length,
                    cache_mutations = cacheMutations
                });
            var stepReadback = stepParts.Length == 0 ? null : StepReadback(reopenedSdk, reopened.Document, partsBefore, parameters, stepParts, stepInfo);
            if (faultAfter == "readback")
                throw new ApiException(422, "MBA_FORCED_FAULT", "Deliberate fault after the reopen readback.", new { fault_after = faultAfter, saved_sha256 = Hash(path) });
            var readback = Inspect(client, JsonSerializer.SerializeToElement(new
            {
                path
            }, JsonOptions.Default));
            var output = Hash(path);
            var operationCount = Array(parameters, "part_transforms").Length + Array(parameters, "mate_updates").Length + Array(parameters, "mate_creates").Length + IntArray(parameters, "mate_removals").Length + stepParts.Length;
            if (output == input && operationCount > 0)
                throw new ApiException(422, "MBADOC_NATIVE_NO_CHANGE", path, new
                {
                    mate_count_before = mateCountBefore,
                    mate_count_after_removals = mateCountAfterRemovals,
                    mate_count_after_reload = afterMates.GetCount(),
                    cache_mutations = cacheMutations
                });
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = input,
                output_sha256 = output,
                created_mates = created,
                removed_mate_ids = IntArray(parameters, "mate_removals"),
                added_step_parts = stepReadback,
                cache_mutations = cacheMutations,
                readback,
                preserves_unowned_mates = true,
                authority = "typed IMBA2 SetPartTransform/AddMate4/SetMate*, overlay mate/cache lifecycle for mate removals, target-document FileSave and forced server reload readback"
            };
        }
        catch (Exception error)
        {
            try
            {
                if (active is not null)
                    ForegroundLease.CloseDocument(client, active.Value.ClientDocument);
                client.StopServer("MultiBoardAssembly", true);
                File.Copy(backup, path, true);
                if (Hash(path) != input)
                    throw new IOException("restored MbaDoc hash mismatch");
                // Cold native readback of the restored file: parts, types, paths, matrices and mates
                // must equal the state read before the mutation.
                if (coldBefore is not null)
                {
                    var restored = Open(client, path);
                    string coldAfter;
                    try
                    {
                        var restoredSdk = (MBA2.IMBA2_SDK_Document)restored.Document;
                        WaitLoaded(restoredSdk);
                        coldAfter = ColdState(restoredSdk);
                    }
                    finally
                    {
                        ForegroundLease.CloseDocument(client, restored.ClientDocument);
                        client.StopServer("MultiBoardAssembly", true);
                    }
                    if (coldAfter != coldBefore)
                        throw new IOException("cold native readback of the restored MbaDoc differs from the pre-apply state: " + coldAfter);
                    if (Hash(path) != input)
                        throw new IOException("restored MbaDoc changed during the cold readback");
                }
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "", new { phase, error = error.ToString(), rollback = rollback.ToString(), backup }); }
            throw new ApiException(422, "MBA_APPLY_ROLLED_BACK", "Native multiboard apply failed; original restored and reloaded.", new
            {
                phase,
                error = error.ToString(),
                native_code = (error as ApiException)?.Code,
                native_details = (error as ApiException)?.Details,
                backup,
                restored_sha256 = input,
                cold_readback_equal = coldBefore is not null,
                cold_state = coldBefore
            });
        }
    }

    /// <summary>Cold native state for rollback readback: every part (id, type, path, all 16 matrix values) and every mate by content.</summary>
    private static string ColdState(MBA2.IMBA2_SDK_Document sdk) => JsonSerializer.Serialize(new
    {
        parts = Enumerable.Range(0, sdk.GetPartCount()).Select(sdk.GetPart).Select(part => new { id = part.GetPartId(), type = part.GetPartType().ToString(), path = part.GetDocumentPath(), components = part.GetComponents().GetCount(), matrix = Matrix(part.GetTransform()) }).ToArray(),
        mates = MateContents(sdk.GetDataModel().GetMates())
    }, JsonOptions.Default);

    private static (MBA.IMBA_ServerModule Module, MBA.IMBA_ServerDocument Document, IServerDocument ClientDocument) Open(IClient client, string path, bool allowEmpty = false)
    {
        // The native MBA server opens its document as a side effect of loading
        // the assembly. Declare that exact path to the lifecycle reconciler
        // before the open so candidate reads and writes do not look like an
        // unowned UI document leak.
        AutomationModule.LeaseDocumentPaths([path]);
        client.StartServer("MultiBoardAssembly");
        var server = IClientHelper.GetServerModuleByName(client, "MultiBoardAssembly") ?? throw new ApiException(503, "MBA_SERVER_UNAVAILABLE", "MultiBoardAssembly server did not start.");
        var module = server as MBA.IMBA_ServerModule ?? throw new ApiException(503, "MBA_SERVER_INTERFACE_UNAVAILABLE", server.GetType().FullName ?? string.Empty);
        var kind = client.GetDocumentKindFromDocumentPath(path);
        var clientDocument = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, kind, path) ?? throw new ApiException(422, "MBADOC_CLIENT_OPEN_FAILED", path, new
        {
            kind
        });
        ForegroundLease.ShowDocument(client, clientDocument);
        var document = module.GetAssemblyByPath(path) ?? module.LoadAssemblyByPath(path);
        if (document is null)
            throw new ApiException(422, "MBADOC_OPEN_FAILED", path);
        var sdk = document as MBA2.IMBA2_SDK_Document;
        if (sdk is null)
            throw new ApiException(503, "MBA_SDK_DOCUMENT_UNAVAILABLE", document.GetType().FullName ?? string.Empty);
        if (sdk.GetPartCount() == 0 && !document.DoFileLoad() && !allowEmpty)
            throw new ApiException(422, "MBADOC_LOAD_REJECTED", path);
        System.Windows.Forms.Application.DoEvents();
        return (module, document, clientDocument);
    }
    private static object Part(MBA.IMBA_ServerDocument document, MBA2.IMBA2_SDK_Part part)
    {
        var bounds = Bounds(document, part);
        var transform = part.GetTransform();
        return new
        {
            part_id = part.GetPartId(),
            name = part.GetName(),
            part_type = part.GetPartType().ToString(),
            design_file = part.GetDesignFileName(),
            document_path = part.GetDocumentPath(),
            parent_document_path = part.GetParentDocumentPath(),
            component_count = part.GetComponents().GetCount(),
            bounds,
            transform = Matrix(transform)
        };
    }
    private static object PartIdentity(MBA2.IMBA2_SDK_Part part) => new { part_id = part.GetPartId(), name = part.GetName(), design_file = part.GetDesignFileName() };
    private static object Mate(object value)
    {
        var mate = (MBA2.IMBA2_SDK_MatingPair)value;
        var settings = mate.GetSettings();
        return new
        {
            mate_id = mate.GetMateId(),
            mate_type = mate.GetMateType().ToString(),
            orientation = mate.GetMateOrientation().ToString(),
            settings = new
            {
                offset = Vector(settings.Offset),
                rotation = settings.Rotation
            },
            item_a = MateItem(mate.GetItemA()),
            item_b = MateItem(mate.GetItemB())
        };
    }
    private static object MateItem(MBA2.IMBA2_SDK_MatingItem value)
    {
        var face = value.GetFace();
        var component = face.GetComponent();
        return new
        {
            face_glyph_index = value.GetFaceGlyphIndex(),
            face_id = face.GetFaceId(),
            component_id = component.GetComponentId(),
            component = component.GetName(),
            part = PartIdentity(component.GetPart())
        };
    }
    private static void ValidateMateItem(JsonElement value)
    {
        JsonFields.Only(value, "mate item", "part_id", "component_id", "face_id", "face_glyph_index", "ray_origin", "ray_direction", "ray_radius");
        _ = value.GetProperty("part_id").GetInt32();
        if (value.TryGetProperty("component_id", out var component) && component.ValueKind != JsonValueKind.Null)
            _ = component.GetInt32();
        _ = value.GetProperty("face_id").GetInt32();
        if (value.TryGetProperty("face_glyph_index", out var glyph))
            _ = glyph.GetInt32();
        OriginValue(value.GetProperty("ray_origin"));
        VectorValue(value.GetProperty("ray_direction"));
        if (MateRadiusMm(value) <= 0)
            throw new ApiException(400, "MBA_RAY_RADIUS_INVALID", "");
    }
    private static MBA2.IMBA2_SDK_MatingItem ResolveMateItem(MBA2.IMBA2_SDK_Document sdk, JsonElement value)
    {
        ValidateMateItem(value);
        var partId = value.GetProperty("part_id").GetInt32();
        var part = Enumerable.Range(0, sdk.GetPartCount()).Select(sdk.GetPart).SingleOrDefault(p => p.GetPartId() == partId) ?? throw new ApiException(404, "MBA_PART_NOT_FOUND", partId.ToString());
        var origin = OriginValue(value.GetProperty("ray_origin"));
        var direction = VectorValue(value.GetProperty("ray_direction"));
        MBA2.IMBA2_SDK_Face? face;
        int? componentId = null;
        if (value.TryGetProperty("component_id", out var componentValue) && componentValue.ValueKind != JsonValueKind.Null)
        {
            componentId = componentValue.GetInt32();
            var components = part.GetComponents();
            var component = Enumerable.Range(0, components.GetCount()).Select(i => components.GetItems(i)).OfType<MBA2.IMBA2_SDK_Component>().SingleOrDefault(c => c.GetComponentId() == componentId) ?? throw new ApiException(404, "MBA_COMPONENT_NOT_FOUND", componentId.Value.ToString());
            face = sdk.FindFaceOfComponentByRay(component, origin, direction, MateRadiusMm(value));
        }
        else
            face = sdk.FindFaceOfPartByRay(part, origin, direction, MateRadiusMm(value));
        if (face is null || face.GetFaceId() != value.GetProperty("face_id").GetInt32())
            throw new ApiException(409, "MBA_FACE_IDENTITY_STALE", "Ray no longer resolves the reviewed native face.", new
            {
                part_id = partId,
                component_id = componentId,
                expected_face_id = value.GetProperty("face_id").GetInt32(),
                actual_face_id = face?.GetFaceId()
            });
        var item = sdk.FindNearestMatingItemOfFaceByRay(face, origin, direction) ?? throw new ApiException(422, "MBA_MATING_ITEM_UNAVAILABLE", "");
        if (value.TryGetProperty("face_glyph_index", out var glyph) && item.GetFaceGlyphIndex() != glyph.GetInt32())
            throw new ApiException(409, "MBA_FACE_GLYPH_STALE", "", new
            {
                expected = glyph.GetInt32(),
                actual = item.GetFaceGlyphIndex()
            });
        return item;
    }
    private static void ApplyMateSettings(MBA2.IMBA2_SDK_Document sdk, MBA2.IMBA2_SDK_MatingPair mate, JsonElement value)
    {
        var hasOffset = value.TryGetProperty("offset", out var offset);
        var hasRotation = value.TryGetProperty("rotation", out var rotation);
        if (!hasOffset && !hasRotation)
            return;
        var settings = mate.GetSettings();
        if (hasOffset)
            settings.Offset = VectorValue(offset);
        if (hasRotation && rotation.ValueKind == JsonValueKind.Number)
            settings.Rotation = rotation.GetDouble();
        sdk.SetMateSettings(mate, settings);
    }
    /// <summary>Each mate's content without its native ID (type, orientation, settings and both
    /// items), as sorted canonical JSON: the comparable form across save and reopen.</summary>
    private static string[] MateContents(MBA2.IMBA2_SDK_ArrayList mates) => Enumerable.Range(0, mates.GetCount()).Select(mates.GetItems).OfType<MBA2.IMBA2_SDK_MatingPair>()
        .Select(mate =>
        {
            var content = JsonSerializer.SerializeToNode(Mate(mate), JsonOptions.Default)!.AsObject();
            content.Remove("mate_id");
            return content.ToJsonString();
        }).Order(StringComparer.Ordinal).ToArray();

    private static MBA2.IMBA2_SDK_MatingPair FindMate(MBA2.IMBA2_SDK_ArrayList mates, int id) => TryFindMate(mates, id) ?? throw new ApiException(404, "MBA_MATE_NOT_FOUND", id.ToString());
    private static MBA2.IMBA2_SDK_MatingPair? TryFindMate(MBA2.IMBA2_SDK_ArrayList mates, int id) => Enumerable.Range(0, mates.GetCount()).Select(i => mates.GetItems(i)).OfType<MBA2.IMBA2_SDK_MatingPair>().SingleOrDefault(item => item.GetMateId() == id);
    private static Dictionary<(int Part, int Component), object> Identities(MBA2.IMBA2_SDK_Document document)
    {
        var result = new Dictionary<(int, int), object>();
        for (var partIndex = 0; partIndex < document.GetPartCount(); partIndex++)
        {
            var part = document.GetPart(partIndex);
            var components = part.GetComponents();
            for (var componentIndex = 0; componentIndex < components.GetCount(); componentIndex++)
            {
                if (components.GetItems(componentIndex) is not MBA2.IMBA2_SDK_Component component)
                    continue;
                result[(part.GetPartId(), component.GetComponentId())] = new
                {
                    part = PartIdentity(part),
                    component_id = component.GetComponentId(),
                    component = component.GetName()
                };
            }
        }
        return result;
    }
    /// <summary>The collision-item shape both native and etch findings hash into their stable ID, so
    /// the same physical part/component pair carries the same ID (and waiver) from either check.</summary>
    internal static object CollisionItemFor(int part, int component, Dictionary<(int Part, int Component), object> identities) => new
    {
        part_id = part,
        component_id = component,
        identity = part < 0 ? null : identities.GetValueOrDefault((part, component))
    };
    internal static string CollisionId(object left, object right)
    {
        var values = new[] { JsonSerializer.Serialize(left, JsonOptions.Default), JsonSerializer.Serialize(right, JsonOptions.Default) };
        System.Array.Sort(values, StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", values)))).ToLowerInvariant();
    }
    private static Dictionary<string, Waiver> Waivers(string mbaPath, JsonElement parameters, string hash)
    {
        var path = WaiverPath(mbaPath, parameters);
        if (!File.Exists(path))
            return new(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = doc.RootElement;
        if (JsonFields.String(root, "schema") != "org.etch.multiboard-collision-waivers" || JsonFields.String(root, "version") != "1.0.0")
            throw new ApiException(400, "MBA_WAIVER_SCHEMA_INVALID", path);
        if (JsonFields.String(root, "mbadoc_sha256") != hash)
            throw new ApiException(409, "MBA_WAIVERS_STALE", "Waivers are bound to a different MbaDoc hash.", new
            {
                expected = hash,
                actual = JsonFields.String(root, "mbadoc_sha256")
            });
        var result = new Dictionary<string, Waiver>(StringComparer.Ordinal);
        foreach (var value in root.GetProperty("waivers").EnumerateArray())
        {
            DateTimeOffset? expires = null;
            if (value.TryGetProperty("expires_utc", out var expiry) && expiry.ValueKind == JsonValueKind.String && expiry.GetString() is string text)
                expires = DateTimeOffset.Parse(text);
            var waiver = new Waiver(Required(value, "collision_id"), Required(value, "reviewer"), Required(value, "reason"), expires, value.TryGetProperty("threshold", out var threshold) ? threshold.Clone() : JsonDocument.Parse("null").RootElement.Clone());
            result.Add(waiver.CollisionId, waiver);
        }
        return result;
    }
    private static string WaiverPath(string mbaPath, JsonElement parameters)
    {
        var requested = JsonFields.String(parameters, "waiver_path");
        return requested is null ? mbaPath + ".collision-waivers.json" : ServerConfig.Load().RequireAllowedPath(requested);
    }
    private sealed record StepPart(string Path, string Sha256, MBA2.TMBAMat4 Matrix);
    /// <summary>Validated <c>step_parts</c>: allowed path, .step/.stp, exact hash, explicit homogeneous 4x4
    /// (AddSTEPPart alone places the geometry away from the existing parts).</summary>
    private static StepPart[] StepParts(JsonElement parameters)
    {
        var result = new List<StepPart>();
        foreach (var value in Array(parameters, "step_parts"))
        {
            JsonFields.Only(value, "step part", "step_path", "step_sha256", "matrix");
            var path = ServerConfig.Load().RequireAllowedPath(Required(value, "step_path"));
            if (!path.EndsWith(".step", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".stp", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "ENCLOSURE_STEP_EXTENSION_REQUIRED", path);
            if (!File.Exists(path))
                throw new ApiException(404, "ENCLOSURE_STEP_NOT_FOUND", path);
            var expected = Required(value, "step_sha256");
            var actual = Hash(path);
            if (!FileSha256.Matches(expected, actual))
                throw new ApiException(409, "ENCLOSURE_STEP_HASH_MISMATCH", path, new { expected, actual });
            if (!value.TryGetProperty("matrix", out var matrix))
                throw new ApiException(400, "MBA_STEP_MATRIX_REQUIRED", path);
            var m = MatrixValue(matrix);
            if (new[] { m.M00, m.M01, m.M02, m.M10, m.M11, m.M12, m.M20, m.M21, m.M22, m.M30, m.M31, m.M32 }.Any(v => !double.IsFinite(v)) || m.M03 != 0 || m.M13 != 0 || m.M23 != 0 || m.M33 != 1)
                throw new ApiException(400, "MBA_MATRIX_INVALID", "STEP part matrix must be a finite homogeneous row-vector transform (m03=m13=m23=0, m33=1).");
            result.Add(new StepPart(path, actual, m));
        }
        if (result.Select(step => step.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Count)
            throw new ApiException(400, "MBA_DUPLICATE_STEP_PART", "");
        return [.. result];
    }
    /// <summary>Cold readback of added STEP parts: one new ptSTEP part per request in order, same file
    /// name, transform as applied (setter quantisation: 1e-4 mm translation, 1e-6 otherwise),
    /// axis-aligned bounds equal to the preflight BREP bounds transformed (1e-3 mm), and every prior
    /// part's transform as intended.</summary>
    private static object[] StepReadback(MBA2.IMBA2_SDK_Document sdk, MBA.IMBA_ServerDocument document, Dictionary<int, MBA2.TMBAMat4> before, JsonElement parameters, StepPart[] steps, List<MultiBoardBrepCheck.StepInfo> info)
    {
        var parts = Enumerable.Range(0, sdk.GetPartCount()).Select(sdk.GetPart).ToArray();
        var added = parts.Where(part => !before.ContainsKey(part.GetPartId())).OrderBy(part => part.GetPartId()).ToArray();
        var expected = before.ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (var value in Array(parameters, "part_transforms"))
            expected[value.GetProperty("part_id").GetInt32()] = MatrixValue(value.GetProperty("matrix"));
        var problems = new List<object>();
        if (parts.Length != before.Count + steps.Length || added.Length != steps.Length)
            problems.Add(new { check = "part_count", expected = before.Count + steps.Length, actual = parts.Length });
        foreach (var part in parts.Where(part => expected.ContainsKey(part.GetPartId())))
            if (!Near(part.GetTransform(), expected[part.GetPartId()]))
                problems.Add(new { check = "prior_part_transform", part_id = part.GetPartId(), expected = Matrix(expected[part.GetPartId()]), actual = Matrix(part.GetTransform()) });
        var rows = new List<object>();
        for (var index = 0; index < Math.Min(added.Length, steps.Length); index++)
        {
            var part = added[index];
            var step = steps[index];
            var type = part.GetPartType().ToString();
            if (type != "ptSTEP" || !string.Equals(Path.GetFileName(part.GetDocumentPath() ?? ""), Path.GetFileName(step.Path), StringComparison.OrdinalIgnoreCase))
                problems.Add(new { check = "step_part_identity", part_id = part.GetPartId(), part_type = type, document_path = part.GetDocumentPath(), step_path = step.Path });
            if (!Near(part.GetTransform(), step.Matrix))
                problems.Add(new { check = "step_part_transform", part_id = part.GetPartId(), expected = Matrix(step.Matrix), actual = Matrix(part.GetTransform()) });
            var m = step.Matrix;
            var axisAligned = new[] { m.M00, m.M01, m.M02, m.M10, m.M11, m.M12, m.M20, m.M21, m.M22 }.All(v => v is 0 or 1 or -1);
            if (axisAligned)
            {
                var corners = (from x in new[] { info[index].min_mm[0], info[index].max_mm[0] }
                               from y in new[] { info[index].min_mm[1], info[index].max_mm[1] }
                               from z in new[] { info[index].min_mm[2], info[index].max_mm[2] }
                               select TransformPosition(m, new MBA2.TMBAVec3 { X = x, Y = y, Z = z })).ToArray();
                var want = new[] { corners.Min(c => c.X), corners.Min(c => c.Y), corners.Min(c => c.Z), corners.Max(c => c.X), corners.Max(c => c.Y), corners.Max(c => c.Z) };
                var actual = BoundsValues(document, part);
                var got = new[] { actual.MinX, actual.MinY, actual.MinZ, actual.MaxX, actual.MaxY, actual.MaxZ };
                if (want.Zip(got).Any(pair => Math.Abs(pair.First - pair.Second) > 1e-3))
                    problems.Add(new { check = "step_part_bounds", part_id = part.GetPartId(), expected_mm = want, actual_mm = got });
            }
            rows.Add(new { part_id = part.GetPartId(), part_type = type, document_path = part.GetDocumentPath(), step_path = step.Path, step_sha256 = step.Sha256, solids = info[index].solids, transform = Matrix(part.GetTransform()), bounds = Bounds(document, part), bounds_checked = axisAligned });
        }
        if (problems.Count > 0)
            throw new ApiException(422, "MBA_STEP_READBACK_MISMATCH", "The reopened STEP parts or prior part transforms differ from the intended result; nothing was kept.", new { problems });
        return [.. rows];
    }
    private static bool Near(MBA2.TMBAMat4 actual, MBA2.TMBAMat4 expected)
    {
        double[] A(MBA2.TMBAMat4 m) => [m.M00, m.M01, m.M02, m.M03, m.M10, m.M11, m.M12, m.M13, m.M20, m.M21, m.M22, m.M23, m.M30, m.M31, m.M32, m.M33];
        var a = A(actual);
        var e = A(expected);
        return Enumerable.Range(0, 16).All(i => Math.Abs(a[i] - e[i]) <= (i is 12 or 13 or 14 ? 1e-4 : 1e-6));
    }
    private static JsonElement[] Array(JsonElement parameters, string name) => parameters.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array ? values.EnumerateArray().Select(v => v.Clone()).ToArray() : [];
    private static int[] IntArray(JsonElement parameters, string name) => parameters.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array ? values.EnumerateArray().Select(v => v.GetInt32()).ToArray() : [];
    private static MBA2.TMBAMat4 MatrixValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "MBA_MATRIX_INVALID", "");
        double V(string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number ? field.GetDouble() : throw new ApiException(400, "MBA_MATRIX_FIELD_REQUIRED", name);
        // Row-vector convention: translation lives in m30/m31/m32. Altium silently drops a projective column
        // (live 2026-12-06: m03 = 40 was accepted and read back as 0), so refuse it instead.
        if (Math.Abs(V("m03")) > 1e-9 || Math.Abs(V("m13")) > 1e-9 || Math.Abs(V("m23")) > 1e-9 || Math.Abs(V("m33") - 1) > 1e-9)
            throw new ApiException(400, "MBA_MATRIX_INVALID", "Part transforms are affine with translation in m30/m31/m32; m03/m13/m23 must be 0 and m33 must be 1.");
        return new MBA2.TMBAMat4 { M00 = V("m00"), M01 = V("m01"), M02 = V("m02"), M03 = V("m03"), M10 = V("m10"), M11 = V("m11"), M12 = V("m12"), M13 = V("m13"), M20 = V("m20"), M21 = V("m21"), M22 = V("m22"), M23 = V("m23"), M30 = V("m30"), M31 = V("m31"), M32 = V("m32"), M33 = V("m33") };
    }
    /// <summary>A mate item's ray_radius (H170 unit string, as the mating_candidates reply gives it) in MBA SDK mm; 0 when absent.</summary>
    private static double MateRadiusMm(JsonElement value) => (JsonFields.LengthString(value, "ray_radius")?.Nm ?? 0) / 1e6;
    /// <summary>A mate item's ray_origin: {x, y, z} H170 unit strings (as mating_candidates gives them), parsed by the shared
    /// parser (a bare number is 400 BARE_LENGTH), in MBA SDK mm.</summary>
    private static MBA2.TMBAVec3 OriginValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "MBA_VECTOR_INVALID", "");
        double V(string name) => (JsonFields.LengthString(value, name) ?? throw new ApiException(400, "MBA_VECTOR_FIELD_REQUIRED", name)).Nm / 1e6;
        return new MBA2.TMBAVec3 { X = V("x"), Y = V("y"), Z = V("z") };
    }
    private static MBA2.TMBAVec3 VectorValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "MBA_VECTOR_INVALID", "");
        double V(string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number ? field.GetDouble() : throw new ApiException(400, "MBA_VECTOR_FIELD_REQUIRED", name);
        return new MBA2.TMBAVec3 { X = V("x"), Y = V("y"), Z = V("z") };
    }
    private static object[] Rows(MBA2.IMBA2_SDK_ArrayList values, Func<object, object> convert)
    {
        var result = new List<object>();
        for (var index = 0; index < values.GetCount(); index++)
            result.Add(convert(values.GetItems(index)));
        return [.. result];
    }
    internal static (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ) BoundsValues(MBA.IMBA_ServerDocument document, MBA2.IMBA2_SDK_Part part)
    {
        document.GetPartBoundingBox(part.GetPartId(), out var minX, out var minY, out var minZ, out var maxX, out var maxY, out var maxZ);
        return (minX, minY, minZ, maxX, maxY, maxZ);
    }
    private static object Bounds(MBA.IMBA_ServerDocument document, MBA2.IMBA2_SDK_Part part)
    {
        var value = BoundsValues(document, part);
        return new
        {
            min_x = value.MinX,
            min_y = value.MinY,
            min_z = value.MinZ,
            max_x = value.MaxX,
            max_y = value.MaxY,
            max_z = value.MaxZ,
            size_x = value.MaxX - value.MinX,
            size_y = value.MaxY - value.MinY,
            size_z = value.MaxZ - value.MinZ
        };
    }
    private static object Matrix(MBA2.TMBAMat4 value) => new { m00 = value.M00, m01 = value.M01, m02 = value.M02, m03 = value.M03, m10 = value.M10, m11 = value.M11, m12 = value.M12, m13 = value.M13, m20 = value.M20, m21 = value.M21, m22 = value.M22, m23 = value.M23, m30 = value.M30, m31 = value.M31, m32 = value.M32, m33 = value.M33 };
    private static object Vector(MBA2.TMBAVec3 value) => new { x = value.X, y = value.Y, z = value.Z };
    /// <summary>An MBA SDK point (mm) as H170 unit strings {x, y, z} ("12.5mm"), rounded to integer nm (U7A2).</summary>
    private static object LengthVector(MBA2.TMBAVec3 value) => new
    {
        x = LengthCore.FormatLength(ReplyUnits.MmToNm(value.X), "mm"),
        y = LengthCore.FormatLength(ReplyUnits.MmToNm(value.Y), "mm"),
        z = LengthCore.FormatLength(ReplyUnits.MmToNm(value.Z), "mm")
    };
    // AD26 stores MBA transforms in row-vector form (translation in M30..M32).
    private static MBA2.TMBAVec3 TransformPosition(MBA2.TMBAMat4 m, MBA2.TMBAVec3 v) => new()
    {
        X = v.X * m.M00 + v.Y * m.M10 + v.Z * m.M20 + m.M30,
        Y = v.X * m.M01 + v.Y * m.M11 + v.Z * m.M21 + m.M31,
        Z = v.X * m.M02 + v.Y * m.M12 + v.Z * m.M22 + m.M32
    };
    private static MBA2.TMBAVec3 TransformDirection(MBA2.TMBAMat4 m, MBA2.TMBAVec3 v) => new()
    {
        X = v.X * m.M00 + v.Y * m.M10 + v.Z * m.M20,
        Y = v.X * m.M01 + v.Y * m.M11 + v.Z * m.M21,
        Z = v.X * m.M02 + v.Y * m.M12 + v.Z * m.M22
    };
    private static void WaitLoaded(MBA2.IMBA2_SDK_Document document)
    {
        for (var attempt = 0; attempt < 200 && document.GetPartCount() == 0; attempt++)
        {
            Thread.Sleep(50);
            System.Windows.Forms.Application.DoEvents();
        }
    }
    private static void LeaseReferencedParts(string mbaPath, MBA2.IMBA2_SDK_Document document)
    {
        var root = Path.GetDirectoryName(mbaPath)!;
        var paths = Enumerable.Range(0, document.GetPartCount())
            .Select(document.GetPart)
            .Select(part => part.GetDocumentPath())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => Path.IsPathRooted(value) ? value : Path.GetFullPath(Path.Combine(root, value)))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (paths.Length > 0)
            AutomationModule.LeaseDocumentPaths(paths);
    }
    private static IEnumerable<(object? Key, object? Value)> EnumerateValues(object collection)
    {
        if (collection is not System.Collections.IEnumerable enumerable)
            yield break;
        foreach (var item in enumerable.Cast<object>())
        {
            var type = item.GetType();
            var key = type.GetProperty("Key")?.GetValue(item); // public-member-reflection
            var value = type.GetProperty("Value")?.GetValue(item) ?? item; // public-member-reflection
            yield return (key, value);
        }
    }
    private static string PathValue(JsonElement parameters, string name)
    {
        var value = JsonFields.String(parameters, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name);
        var path = ServerConfig.Load().RequireAllowedPath(value);
        if (!File.Exists(path) || !path.EndsWith(".MbaDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "MBADOC_NOT_FOUND", path);
        return path;
    }
    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, Path.GetFileName(path) + $".{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, target, false); Etch.ProviderData.RestartRollbackCore.Track(path, target); }
        return target;
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private sealed record Waiver(string CollisionId, string Reviewer, string Reason, DateTimeOffset? ExpiresUtc, JsonElement Threshold);
}

internal interface IMultiBoardAssemblyRe
{
    List<MultiBoardAssemblyActions.NativeCollision> NativeCollisions(MBA.IMBA_ServerDocument document, string path, Dictionary<(int Part, int Component), object> identities);
    object RemoveMate(MBA.IMBA_ServerDocument document, string path, object mate, int mateId);
}
