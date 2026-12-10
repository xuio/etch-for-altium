using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using System.Text.RegularExpressions;
using DXP;
using EDP;

namespace Etch.Plugin;

internal static class LibraryActions
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> VerifiedLoadedLibraries = new(StringComparer.OrdinalIgnoreCase);

    // Libraries this worker loaded with LoadPCBLibraryFromFile, reused by read-only inspection
    // while the file is byte-identical. AD26's GetPCBLibraryByPath never finds such libraries,
    // so without this every inspect helper reloaded the whole PcbLib (~2.3 s for 10 MB).
    // Writers never take objects from here; ReleasePcbLibrary and ForgetLoaded drop entries.
    private sealed record LoadedLibrary(PCB.IPCB_Library Library, string Sha256);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, LoadedLibrary> LoadedForRead = new(StringComparer.OrdinalIgnoreCase);

    internal static void MarkVerifiedLoaded(string path, string sha256) => VerifiedLoadedLibraries[Path.GetFullPath(path)] = sha256;

    /// <summary>Record a library object freshly reloaded from the saved file, for read reuse.</summary>
    internal static void RememberLoaded(string path, string sha256, PCB.IPCB_Library library) => LoadedForRead[Path.GetFullPath(path)] = new(library, sha256);

    internal static void ForgetLoaded(string path) => LoadedForRead.TryRemove(Path.GetFullPath(path), out _);
    internal static bool CanReuseVerifiedLoaded(string path, string sha256) => VerifiedLoadedLibraries.TryGetValue(Path.GetFullPath(path), out var known) && known.Equals(sha256, StringComparison.OrdinalIgnoreCase) &&
        PCB.GlobalVars.PCBServer is { } server && PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path) is not null;
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        using var profSpan = Prof.Span("library.inspect");
        JsonFields.Only(parameters, "library.inspect params", "path", "component", "footprint", "include_primitives", "page_offset", "page_limit", "artifact_path");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("path", out var value) || value.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", "library.inspect requires params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(value.GetString() ?? "");
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", $"Library not found: {path}");
        if (parameters.TryGetProperty("component", out _) && parameters.TryGetProperty("footprint", out _))
            throw new ApiException(400, "AMBIGUOUS_COMPONENT_SELECTOR", "Use component or footprint, not both.");
        var selected = parameters.TryGetProperty("component", out _) ? JsonFields.String(parameters, "component") :
            parameters.TryGetProperty("footprint", out _) ? JsonFields.String(parameters, "footprint") : null;
        var includePrimitives = JsonFields.Bool(parameters, "include_primitives", false);
        if (includePrimitives && string.IsNullOrWhiteSpace(selected))
            throw new ApiException(400, "COMPONENT_REQUIRED_FOR_PRIMITIVES", "Detailed primitive inspection requires params.component or params.footprint to bound response size.");
        var page = InspectionArtifacts.Page(parameters);
        if (path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase))
        {
            return InspectionArtifacts.Complete(parameters, ReplyUnits.WithNm(InspectPcbLib(client, path, selected, includePrimitives, page.Offset, page.Limit), null, internalCoords: true));
        }
        if (path.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase))
        {
            var preexisting = IClientHelper.GetDocumentByPath(client, path);
            var document = preexisting ?? IClientHelper.OpenDocument(client, "SCHLIB", path)
                ?? throw new ApiException(422, "SCHLIB_OPEN_FAILED", $"Altium could not open {path}.");
            // Read-only guard (ReadOnlyDocumentGuard): changed bytes or a flag set during the read fail; the flag is never reset.
            var guard = ReadOnlyDocumentGuard.Begin(document, path, "library.inspect", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
            try
            {
                return InspectionArtifacts.Complete(parameters, guard.Seal(InspectSchLib(path, selected, includePrimitives, page.Offset, page.Limit)));
            }
            finally
            {
                if (preexisting is null)
                    CloseDocument(client, path);
            }
        }
        throw new ApiException(409, "UNSUPPORTED_LIBRARY_KIND", "library.inspect supports PcbLib and SchLib.");
    }

    internal static object InspectSchDocSymbols(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.schdoc_symbols.inspect params", "paths", "output_path", "normalize_instances", "desired_bundle_path", "library_name", "ownership", "exclude_candidate_names");
        if (!parameters.TryGetProperty("paths", out var pathsValue) || pathsValue.ValueKind != JsonValueKind.Array || pathsValue.GetArrayLength() == 0)
            throw new ApiException(400, "PATHS_REQUIRED", "paths must contain at least one SchDoc byte-copy path.");
        var outputPath = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "output_path") ?? throw new ApiException(400, "OUTPUT_PATH_REQUIRED", "output_path is required."));
        var normalize = JsonFields.Bool(parameters, "normalize_instances", true);
        var symbols = new JsonArray();
        var sources = new JsonArray();
        var totalOccurrences = 0;
        var documentIndex = 0;
        var documentCount = pathsValue.GetArrayLength();
        foreach (var pathNode in pathsValue.EnumerateArray())
        {
            JobProgress.Report(documentIndex++, documentCount, "Reading SchDoc symbols");
            if (pathNode.ValueKind != JsonValueKind.String)
                throw new ApiException(400, "INVALID_PATH", "Every paths entry must be a string.");
            var path = ServerConfig.Load().RequireAllowedPath(pathNode.GetString()!);
            if (!path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
            var sha256 = HashFile(path);
            var preexisting = IClientHelper.GetDocumentByPath(client, path);
            _ = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var document = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) as SCH.ISch_Document
                ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var byIdentity = new Dictionary<string, (SCH.ISch_Component Component, int Count)>(StringComparer.Ordinal);
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(document) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
            try
            {
                for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                        continue;
                    var component = (SCH.ISch_Component)value;
                    var designItem = component.GetState_DesignItemId();
                    var identity = !string.IsNullOrWhiteSpace(designItem) ? designItem : component.GetState_LibReference();
                    if (string.IsNullOrWhiteSpace(identity))
                        identity = "instance:" + component.GetState_UniqueId();
                    totalOccurrences++;
                    if (byIdentity.TryGetValue(identity, out var existing))
                        byIdentity[identity] = (existing.Component, existing.Count + 1);
                    else
                        byIdentity[identity] = (component, 1);
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(document, ref owned); }
            foreach (var pair in byIdentity.OrderBy(value => value.Key, StringComparer.Ordinal))
            {
                var original = pair.Value.Component;
                var location = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)original);
                var originalTyped = (SCHInterfaces.ISchComponent)original;
                var originalOrientation = (int)originalTyped.GetState_Orientation();
                var originalMirrored = originalTyped.GetState_IsMirrored();
                var component = original;
                string normalizationMethod = "none";
                if (normalize)
                {
                    component = SCH.ISch_BasicContainerHelper.Replicate((SCH.ISch_BasicContainer)original) as SCH.ISch_Component
                        ?? throw new ApiException(422, "SCHDOC_SYMBOL_REPLICA_FAILED", pair.Key);
                    var typed = (SCHInterfaces.ISchComponent)component;
                    typed.MoveToXY(0, 0);
                    if (originalOrientation != 0)
                        typed.RotateBy90DontMoveParams(new rt_basic.TLocation { X = 0, Y = 0 }, (Rt_Schematic.TRotationBy90)((4 - originalOrientation) & 3));
                    if (originalMirrored)
                        typed.SetState_IsMirrored(false);
                    normalizationMethod = "native-replica-move-rotate-unmirror";
                }
                var warnings = new List<object>();
                var page = InspectSchPrimitivesCodec(component, 0, int.MaxValue, warnings, pair.Key);
                symbols.Add(new JsonObject
                {
                    ["source_path"] = path,
                    ["source_sha256"] = sha256,
                    ["source_design_item_id"] = pair.Key,
                    ["source_lib_reference"] = original.GetState_LibReference(),
                    ["occurrence_count"] = pair.Value.Count,
                    ["instance_transform"] = new JsonObject { { "x_internal", location.X }, { "y_internal", location.Y }, { "orientation", originalOrientation }, { "mirrored", originalMirrored } },
                    ["normalized"] = normalize,
                    ["normalization_method"] = normalizationMethod,
                    ["header"] = CodecSchHeader(component, original.GetState_LibReference()),
                    ["primitives"] = page.Primitives,
                    ["primitive_count"] = page.Total,
                    ["complete"] = warnings.Count == 0,
                    ["warnings"] = JsonSerializer.SerializeToNode(warnings, JsonOptions.Default)
                });
            }
            sources.Add(new JsonObject { { "path", path }, { "sha256", sha256 }, { "symbol_count", byIdentity.Count }, { "occurrence_count", byIdentity.Values.Sum(value => value.Count) } });
            if (preexisting is null)
                CloseDocument(client, path);
            if (HashFile(path) != sha256)
                throw new ApiException(422, "REFERENCE_COPY_CHANGED", "Native inspection changed a SchDoc byte copy.", new
                {
                    path,
                    sha256
                });
        }
        var complete = symbols.All(node => node!["complete"]!.GetValue<bool>());
        string? desiredBundlePath = null;
        JsonObject? desiredBundle = null;
        var projectedCount = 0;
        var blockedSymbols = new JsonArray();
        if (JsonFields.String(parameters, "desired_bundle_path") is string desiredPath)
        {
            desiredBundlePath = ServerConfig.Load().RequireAllowedPath(desiredPath);
            var ownership = JsonFields.String(parameters, "ownership", "managed") ?? "managed";
            if (ownership is not ("managed" or "imported" or "observe"))
                throw new ApiException(400, "LIBRARY_OWNERSHIP_INVALID", ownership);
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (parameters.TryGetProperty("exclude_candidate_names", out var excludedValue))
            {
                if (excludedValue.ValueKind != JsonValueKind.Array)
                    throw new ApiException(400, "EXCLUDE_CANDIDATE_NAMES_INVALID", "exclude_candidate_names must be an array.");
                foreach (var value in excludedValue.EnumerateArray())
                    if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()) || !excluded.Add(value.GetString()!))
                        throw new ApiException(400, "EXCLUDE_CANDIDATE_NAMES_INVALID", "Every excluded candidate name must be a unique nonblank string.");
            }
            var resources = new JsonArray();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // A SchDoc may carry several distinct design items with the same
            // library reference.  Giving the first one the unsuffixed name
            // lets AD's SchLib registration cache alias it with later members
            // of the group and can recreate a built-in designator after save.
            // Make every member explicit whenever the reference is ambiguous.
            var storageNameCounts = symbols.GroupBy(value =>
            {
                var sourceName = value!["source_lib_reference"]?.GetValue<string>()?.Trim();
                if (string.IsNullOrWhiteSpace(sourceName))
                    sourceName = value!["source_design_item_id"]!.GetValue<string>();
                return SchDocStorageName(sourceName!);
            }, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
            foreach (var symbolNode in symbols.OrderBy(value => value!["source_path"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(value => value!["source_design_item_id"]!.GetValue<string>(), StringComparer.Ordinal))
            {
                var symbol = symbolNode!.AsObject();
                var baseName = symbol["source_lib_reference"]?.GetValue<string>()?.Trim();
                if (string.IsNullOrWhiteSpace(baseName))
                    baseName = symbol["source_design_item_id"]!.GetValue<string>();
                var storageBaseName = SchDocStorageName(baseName!);
                var candidateName = storageNameCounts[storageBaseName] > 1
                    ? storageBaseName + "--" + SchDocSymbolSlug(symbol["source_design_item_id"]!.GetValue<string>())
                    : storageBaseName;
                if (!usedNames.Add(candidateName))
                {
                    var discriminator = HashFile(symbol["source_path"]!.GetValue<string>())[..12];
                    candidateName += "-" + discriminator;
                    if (!usedNames.Add(candidateName))
                    {
                        for (var suffix = 2; !usedNames.Add(candidateName); suffix++)
                            candidateName = storageBaseName + "--" + SchDocSymbolSlug(symbol["source_design_item_id"]!.GetValue<string>()) + "-" + discriminator + "-" + suffix;
                    }
                }
                symbol["candidate_name"] = candidateName;
                symbol["candidate_address"] = LibraryStateActions.NativeSchSymbolAddress(candidateName);
                if (excluded.Contains(candidateName))
                {
                    blockedSymbols.Add(new JsonObject { { "candidate_name", candidateName }, { "source_path", symbol["source_path"]!.DeepClone() }, { "source_design_item_id", symbol["source_design_item_id"]!.DeepClone() }, { "code", "native-roundtrip-excluded" } });
                    continue;
                }
                var component = symbol["header"]!.DeepClone().AsObject();
                component["primitives"] = symbol["primitives"]!.DeepClone();
                var blockers = new List<JsonObject>();
                var spec = LibraryStateActions.ProjectNativeSchSymbol(candidateName, component, blockers);
                if (blockers.Count > 0)
                {
                    blockedSymbols.Add(new JsonObject { { "candidate_name", candidateName }, { "source_path", symbol["source_path"]!.DeepClone() }, { "source_design_item_id", symbol["source_design_item_id"]!.DeepClone() }, { "code", "domain1-projection-blocked" }, { "blockers", JsonSerializer.SerializeToNode(blockers, JsonOptions.Default) } });
                    continue;
                }
                resources.Add(new JsonObject { { "address", symbol["candidate_address"]!.DeepClone() }, { "kind", "symbol" }, { "name", candidateName }, { "ownership", ownership }, { "spec", spec } });
                projectedCount++;
            }
            var sourceSnapshot = new JsonObject { { "kind", "native-schdoc-byte-copies" }, { "observation_hash", null }, { "files", sources.DeepClone() } };
            desiredBundle = new JsonObject
            {
                ["schema"] = "org.etch.library-bundle",
                ["version"] = "1.0.0",
                ["library_kind"] = "SchLib",
                ["library_name"] = JsonFields.String(parameters, "library_name", "reference-schdoc-symbols") ?? "reference-schdoc-symbols",
                ["coordinate_system"] = new JsonObject { { "linear_unit", "pm" }, { "angle_encoding", "round-trip-decimal-string" }, { "native_tcoord_pm", 2540 }, { "native_envelope_unit", "tcoord" } },
                ["layer_profile"] = new JsonObject { { "schema", "org.etch.library-layer-profile" }, { "version", "1.0.0" }, { "id", "native-layer-identities" }, { "roles", new JsonObject() }, { "ambiguities", new JsonArray() } },
                ["assets"] = new JsonArray(),
                ["generator_sources"] = new JsonArray(),
                ["loss_report"] = new JsonObject { { "schema", "org.etch.library-loss-report" }, { "version", "1.0.0" }, { "complete", true }, { "blockers", new JsonArray() } },
                ["resources"] = resources,
                ["source_snapshot"] = sourceSnapshot
            };
        }
        var documentNode = new JsonObject
        {
            ["schema"] = "org.etch.schdoc-symbol-observation",
            ["version"] = "1.0.0",
            ["complete"] = complete,
            ["normalized_instances"] = normalize,
            ["source_count"] = sources.Count,
            ["symbol_count"] = symbols.Count,
            ["occurrence_count"] = totalOccurrences,
            ["sources"] = sources,
            ["symbols"] = symbols,
            ["projected_symbol_count"] = projectedCount,
            ["blocked_symbols"] = blockedSymbols,
            ["desired_bundle_path"] = desiredBundlePath,
            ["authority"] = "Altium native SchDoc component replicas read through the library symbol codec; source byte copies hash-preserved"
        };
        documentNode["content_hash"] = "sha256:" + Etch.ProviderData.ProviderDocuments.Hash(documentNode);
        if (desiredBundle is not null)
        {
            desiredBundle["source_snapshot"]!["observation_hash"] = documentNode["content_hash"]!.DeepClone();
            desiredBundle["content_hash"] = Etch.ProviderData.ProviderDocuments.QualifiedHash(desiredBundle);
            Directory.CreateDirectory(Path.GetDirectoryName(desiredBundlePath!)!);
            Etch.ProviderData.ProviderDocuments.Write(desiredBundlePath!, desiredBundle);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        Etch.ProviderData.ProviderDocuments.Write(outputPath, documentNode);
        return new
        {
            status = complete ? "complete" : "blocked",
            output_path = outputPath,
            content_hash = documentNode["content_hash"]!.GetValue<string>(),
            source_count = sources.Count,
            symbol_count = symbols.Count,
            occurrence_count = totalOccurrences,
            projected_symbol_count = projectedCount,
            blocked_symbol_count = blockedSymbols.Count,
            desired_bundle_path = desiredBundlePath,
            desired_bundle_hash = desiredBundle?["content_hash"]?.GetValue<string>(),
            complete,
            authority = "native copy-only SchDoc symbol observation; no OLE gate and no source mutation"
        };
    }

    private static string SchDocSymbolSlug(string value)
    {
        var slug = Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "symbol" : slug;
    }

    private static string SchDocStorageName(string value)
    {
        var name = Regex.Replace(value.Trim(), "[\\\\/:*?\"<>|]", "_").TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(name))
            return "Symbol";
        return char.IsLetter(name[0]) ? name : "Symbol-" + name;
    }


    private static void CloseDocument(IClient client, string path)
    {
        using var profSpan = Prof.Span("document.close");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "LIBRARY_INSPECT_CLOSE_FAILED", path);
    }

    private static object InspectPcbLib(IClient client, string path, string? selected, bool includePrimitives, int pageOffset, int pageLimit)
    {
        if (PCB.GlobalVars.PCBServer is null)
            client.StartServer("PCB");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable after native StartServer.");
        JobProgress.Phase("Loading " + Path.GetFileName(path));
        var library = FindOrLoadPcbLibraryForRead(server, path)
            ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", $"Altium did not expose the requested library by path: {path}.");
        var components = new List<object>();
        var footprintCount = library.ComponentCount();
        for (var index = 0; index < library.ComponentCount(); index++)
        {
            JobProgress.Report(index, footprintCount, "Reading footprints");
            var component = PCB.IPCB_LibraryHelper.GetComponent(library, index);
            if (component is null)
                continue;
            var name = component.GetState_Pattern();
            if (string.Equals(name, "FileVersionInfo", StringComparison.Ordinal))
                continue;
            if (!string.IsNullOrWhiteSpace(selected) && !name.Equals(selected, StringComparison.OrdinalIgnoreCase))
                continue;
            var page = includePrimitives ? InspectPcbPrimitives(component, pageOffset, pageLimit) : new PrimitivePage([], 0);
            var primitives = page.Items;
            components.Add(new
            {
                index,
                pattern = name,
                description = component.GetState_Description(),
                component_kind = ComponentKinds.Token(component),
                height_internal = component.GetState_Height(),
                height_mm = NativeUnits.CoordToMillimeters(component.GetState_Height()),
                item_guid = component.GetState_ItemGUID(),
                item_revision_guid = component.GetState_ItemRevisionGUID(),
                x_internal = ((PCB.IPCB_Group)component).GetState_XLocation(),
                y_internal = ((PCB.IPCB_Group)component).GetState_YLocation(),
                x_mm = NativeUnits.CoordToMillimeters(((PCB.IPCB_Group)component).GetState_XLocation()),
                y_mm = NativeUnits.CoordToMillimeters(((PCB.IPCB_Group)component).GetState_YLocation()),
                primitive_details_included = includePrimitives,
                primitive_count = includePrimitives ? (int?)page.Total : null,
                primitive_counts_on_page = includePrimitives ? primitives.GroupBy(ItemKind).ToDictionary(group => group.Key, group => group.Count()) : null,
                primitive_page = includePrimitives ? new
                {
                    offset = pageOffset,
                    limit = pageLimit,
                    returned = primitives.Length,
                    total = page.Total,
                    next_offset = pageOffset + primitives.Length < page.Total ? pageOffset + primitives.Length : (int?)null
                } : null,
                primitives
            });
        }
        if (!string.IsNullOrWhiteSpace(selected) && components.Count == 0)
            throw new ApiException(404, "FOOTPRINT_NOT_FOUND", selected);
        return new
        {
            path,
            kind = "PcbLib",
            sha256 = HashFile(path),
            component_count = components.Count,
            components,
            inspection_complete = true,
            authority = "IPCB_Library plus typed IPCB_Group primitive iteration"
        };
    }

    /// <summary>The loaded library for <paramref name="path"/>, loading it from file when Altium
    /// has none registered under that path (counted per job as pcblib.lookup_hit/miss).</summary>
    internal static PCB.IPCB_Library? FindOrLoadPcbLibrary(PCB.IPCB_ServerInterface server, string path)
    {
        var loaded = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path);
        JobPhases.Count(loaded is null ? "pcblib.load" : "pcblib.registered");
        return loaded ?? PCB.IPCB_ServerInterfaceHelper.LoadPCBLibraryFromFile(server, path);
    }

    /// <summary>Like <see cref="FindOrLoadPcbLibrary"/> for callers that only read: reuses the
    /// object this worker already loaded for the unchanged file.</summary>
    internal static PCB.IPCB_Library? FindOrLoadPcbLibraryForRead(PCB.IPCB_ServerInterface server, string path)
    {
        var registered = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path);
        if (registered is not null)
        {
            JobPhases.Count("pcblib.registered");
            return registered;
        }
        var full = Path.GetFullPath(path);
        var sha256 = HashFile(path);
        if (LoadedForRead.TryGetValue(full, out var known) && known.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            JobPhases.Count("pcblib.reused");
            return known.Library;
        }
        JobPhases.Count("pcblib.load");
        var library = PCB.IPCB_ServerInterfaceHelper.LoadPCBLibraryFromFile(server, path);
        if (library is not null)
            LoadedForRead[full] = new(library, sha256);
        return library;
    }

    /// <summary>True when Altium's private memory is above three quarters of the lifecycle memory ceiling: from there on
    /// etch hands memory back eagerly (the extra forced collections after a native release, closing sheets early).</summary>
    internal static bool UnderMemoryPressure() =>
        System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 > ServerConfig.Load().LifecycleMemoryCeilingBytes / 4 * 3;

    internal static void ReleaseComAndCollect()
    {
        for (var pass = 0; pass < 2; pass++)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
            try
            {
                Marshal.CleanupUnusedObjectsInCurrentContext();
            }
            catch {/* STA RCW sweep is best-effort */}
        }
    }

    internal static void ReleasePcbLibrary(string path)
    {
        VerifiedLoadedLibraries.TryRemove(Path.GetFullPath(path), out _);
        ForgetLoaded(path);
        var server = PCB.GlobalVars.PCBServer;
        if (server is null)
            return;
        var library = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path);
        if (library is null)
            return;
        var rawServer = (RT_PCB.IPCB_ServerInterface)server;
        var rawLibrary = (RT_PCB.IPCB_Library)library;
        rawServer.DestroyPCBLibrary(ref rawLibrary);
    }

    // Observe must drop STA RCWs before DestroyPCBLibrary. AD26 does not
    // return the LoadPCBLibraryFromFile + InspectComponent heap; full-library
    // PcbLib observe is recycle-after-job. Keep-warm is for plan/apply only.
    internal static void ReleasePcbLibraryAfterObserve(IClient client, string path)
    {
        ReleaseComAndCollect();
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is not null)
        {
            if (document.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
            IClientHelper.CloseDocument(client, document);
        }
        ReleasePcbLibrary(path);
        // DestroyPCBLibrary frees the native library; the second pair of forced collections only hands the managed
        // heap back sooner (2-5 s each on a large heap after a whole-library apply). Run it under memory pressure only.
        if (UnderMemoryPressure())
            ReleaseComAndCollect();
        else
            Prof.Count("library.observe.collect_skipped");
    }

    internal static PrimitivePage InspectPcbPrimitives(PCB.IPCB_LibComponent component, int offset, int limit)
        => InspectPcbPrimitives((PCB.IPCB_Group)component, component.GetState_Pattern() ?? "<unnamed-footprint>", offset, limit);

    internal static PrimitivePage InspectPcbPrimitives(PCB.IPCB_Group group, string context, int offset, int limit)
    {
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
        if (iterator is null)
            throw new ApiException(422, "PCB_PRIMITIVE_ITERATOR_UNAVAILABLE", context);
        var result = new List<object>();
        var total = 0;
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null;
                value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var itemIndex = total++;
                if (itemIndex < offset || result.Count >= limit)
                    continue;
                var objectId = value.Internal_GetState_ObjectID();
                var primitive2 = (PCB.IPCB_Primitive2)value;
                var paint = PCB.IPCB_PrimitiveHelper.BoundingRectangleForPainting(value);
                var common = new
                {
                    object_id = (int)objectId,
                    object_kind = AltiumKinds.PcbObject((int)objectId),
                    object_id_string = value.GetState_ObjectIDString(),
                    layer_id = (int)value.Internal_GetState_Layer(),
                    layer_kind = AltiumKinds.Layer((int)value.Internal_GetState_Layer()),
                    layer_name = ((PCB.TV6_Layer)value.Internal_GetState_Layer()).ToString(),
                    identifier = value.GetState_Identifier(),
                    descriptor = value.GetState_DescriptorString(),
                    detail = value.GetState_DetailString(),
                    unique_id = value.GetState_UniqueId(),
                    is_keepout = value.GetState_IsKeepout(),
                    locked = !value.GetState_Moveable(),
                    enabled = value.GetState_Enabled(),
                    union_index = value.GetState_UnionIndex(),
                    paste_mask_expansion_internal = value.GetState_PasteMaskExpansion(),
                    paste_mask_expansion_mm = NativeUnits.CoordToMillimeters(value.GetState_PasteMaskExpansion()),
                    paste_mask_expansion_mode = (int)PCB.IPCB_Primitive2Helper.GetState_PasteMaskExpansionMode(primitive2),
                    paste_mask_expansion_mode_name = ((PCB.TMaskExpansionMode)PCB.IPCB_Primitive2Helper.GetState_PasteMaskExpansionMode(primitive2)).ToString(),
                    paste_mask_enabled = primitive2.GetState_PasteMaskEnabled(),
                    paste_mask_use_percent = primitive2.GetState_PasteMaskUsePercent(),
                    paste_mask_percent = primitive2.GetState_PasteMaskPercent(),
                    solder_mask_expansion_internal = value.GetState_SolderMaskExpansion(),
                    solder_mask_expansion_mm = NativeUnits.CoordToMillimeters(value.GetState_SolderMaskExpansion()),
                    solder_mask_expansion_mode = (int)PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2),
                    solder_mask_expansion_mode_name = ((PCB.TMaskExpansionMode)PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2)).ToString(),
                    tenting_top = value.GetState_IsTenting_Top(),
                    tenting_bottom = value.GetState_IsTenting_Bottom(),
                    testpoint_top = value.GetState_IsTestPoint_Top(),
                    testpoint_bottom = value.GetState_IsTestPoint_Bottom(),
                    assembly_testpoint_top = value.GetState_IsAssyTestPoint_Top(),
                    assembly_testpoint_bottom = value.GetState_IsAssyTestPoint_Bottom(),
                    paint_bounds_internal = new
                    {
                        x1 = paint.X1,
                        y1 = paint.Y1,
                        x2 = paint.X2,
                        y2 = paint.Y2
                    },
                    paint_bounds_mm = new
                    {
                        x1 = NativeUnits.CoordToMillimeters(paint.X1),
                        y1 = NativeUnits.CoordToMillimeters(paint.Y1),
                        x2 = NativeUnits.CoordToMillimeters(paint.X2),
                        y2 = NativeUnits.CoordToMillimeters(paint.Y2)
                    }
                };
                object specific = AltiumEnum.NameOf((PCB.TObjectId)objectId) switch
                {
                    "ePadObject" => Pad((PCB.IPCB_Pad)value),
                    "eViaObject" => Via((PCB.IPCB_Via)value),
                    "eTrackObject" => Track((PCB.IPCB_Track)value),
                    "eArcObject" => Arc((PCB.IPCB_Arc)value),
                    "eFillObject" => Fill((PCB.IPCB_Fill)value),
                    "eTextObject" => Text((PCB.IPCB_Text)value),
                    "eComponentBodyObject" => Body((PCB.IPCB_ComponentBody)value),
                    "eRegionObject" => Region((PCB.IPCB_Region)value),
                    _ => new { kind = "other" }
                };
                result.Add(new
                {
                    common,
                    specific
                });
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return new([.. result], total);
    }

    private static object Pad(PCB.IPCB_Pad pad) => new
    {
        kind = "pad",
        name = pad.GetState_Name(),
        x_internal = pad.GetState_XLocation(),
        y_internal = pad.GetState_YLocation(),
        x_mm = NativeUnits.CoordToMillimeters(pad.GetState_XLocation()),
        y_mm = NativeUnits.CoordToMillimeters(pad.GetState_YLocation()),
        rotation_deg = pad.GetState_Rotation(),
        mode = (int)pad.Internal_GetState_Mode(),
        plated = pad.GetState_Plated(),
        hole_size_internal = pad.GetState_HoleSize(),
        hole_size_mm = NativeUnits.CoordToMillimeters(pad.GetState_HoleSize()),
        hole_width_internal = pad.GetState_HoleWidth(),
        hole_rotation_deg = pad.GetState_HoleRotation(),
        drill_type = (int)pad.Internal_GetState_DrillType(),
        hole_type = (int)pad.Internal_GetState_HoleType(),
        top_x_internal = pad.GetState_TopXSize(),
        top_y_internal = pad.GetState_TopYSize(),
        top_x_mm = NativeUnits.CoordToMillimeters(pad.GetState_TopXSize()),
        top_y_mm = NativeUnits.CoordToMillimeters(pad.GetState_TopYSize()),
        mid_x_internal = pad.GetState_MidXSize(),
        mid_y_internal = pad.GetState_MidYSize(),
        bottom_x_internal = pad.GetState_BotXSize(),
        bottom_y_internal = pad.GetState_BotYSize(),
        top_shape = (int)pad.Internal_GetState_TopShape(),
        top_shape_name = ((PCB.TShape)pad.Internal_GetState_TopShape()).ToString(),
        mid_shape = (int)pad.Internal_GetState_MidShape(),
        mid_shape_name = ((PCB.TShape)pad.Internal_GetState_MidShape()).ToString(),
        bottom_shape = (int)pad.Internal_GetState_BotShape(),
        bottom_shape_name = ((PCB.TShape)pad.Internal_GetState_BotShape()).ToString(),
        corner_radius_internal = ((PCB.IPCB_Pad2)pad).GetState_CornerRadiusOnLayer(pad.Internal_GetState_V7Layer()),
        hole_positive_tolerance_internal = pad.GetState_HolePositiveTolerance(),
        hole_negative_tolerance_internal = pad.GetState_HoleNegativeTolerance(),
        jumper_id = pad.GetState_JumperID(),
        solder_mask_expansion_from_hole_edge = pad.GetState_SolderMaskExpansionFromHoleEdge(),
        solder_mask_separate_expansions = PCB.IPCB_PadHelper.GetState_Cache(pad).UseSeparateExpansions,
        solder_mask_bottom_expansion_internal = PCB.IPCB_PadHelper.GetState_Cache(pad).SolderMaskBottomExpansion,
        custom_shapes = PadCustomShapes(pad)
    };
    private static object Via(PCB.IPCB_Via via) => new
    {
        kind = "via",
        x_internal = via.GetState_XLocation(),
        y_internal = via.GetState_YLocation(),
        x_mm = NativeUnits.CoordToMillimeters(via.GetState_XLocation()),
        y_mm = NativeUnits.CoordToMillimeters(via.GetState_YLocation()),
        size_internal = via.GetState_Size(),
        size_mm = NativeUnits.CoordToMillimeters(via.GetState_Size()),
        hole_size_internal = via.GetState_HoleSize(),
        hole_size_mm = NativeUnits.CoordToMillimeters(via.GetState_HoleSize()),
        mode = (int)via.Internal_GetState_Mode(),
        low_layer_id = unchecked((int)(PCB.IPCB_ViaHelper.GetState_LowLayer(via)?.GetID() ?? 0)),
        high_layer_id = unchecked((int)(PCB.IPCB_ViaHelper.GetState_HighLayer(via)?.GetID() ?? 0)),
        hole_positive_tolerance_internal = via.GetState_HolePositiveTolerance(),
        hole_negative_tolerance_internal = via.GetState_HoleNegativeTolerance(),
        solder_mask_expansion_from_hole_edge = via.GetState_SolderMaskExpansionFromHoleEdge()
    };
    private static object Track(PCB.IPCB_Track track) => new { kind = "track", x1_internal = track.GetState_X1(), y1_internal = track.GetState_Y1(), x2_internal = track.GetState_X2(), y2_internal = track.GetState_Y2(), width_internal = track.GetState_Width(), x1_mm = NativeUnits.CoordToMillimeters(track.GetState_X1()), y1_mm = NativeUnits.CoordToMillimeters(track.GetState_Y1()), x2_mm = NativeUnits.CoordToMillimeters(track.GetState_X2()), y2_mm = NativeUnits.CoordToMillimeters(track.GetState_Y2()), width_mm = NativeUnits.CoordToMillimeters(track.GetState_Width()) };
    private static object Arc(PCB.IPCB_Arc arc) => new { kind = "arc", center_x_internal = arc.GetState_CenterX(), center_y_internal = arc.GetState_CenterY(), radius_internal = arc.GetState_Radius(), width_internal = arc.GetState_LineWidth(), center_x_mm = NativeUnits.CoordToMillimeters(arc.GetState_CenterX()), center_y_mm = NativeUnits.CoordToMillimeters(arc.GetState_CenterY()), radius_mm = NativeUnits.CoordToMillimeters(arc.GetState_Radius()), width_mm = NativeUnits.CoordToMillimeters(arc.GetState_LineWidth()), start_angle_deg = arc.GetState_StartAngle(), end_angle_deg = arc.GetState_EndAngle() };
    private static object Text(PCB.IPCB_Text text)
    {
        var rectangle = (PCB.IPCB_RectangularPrimitive)text;
        return new
        {
            kind = "text",
            text = text.GetState_Text(),
            underlying = text.GetState_UnderlyingString(),
            x_internal = rectangle.GetState_XLocation(),
            y_internal = rectangle.GetState_YLocation(),
            x_mm = NativeUnits.CoordToMillimeters(rectangle.GetState_XLocation()),
            y_mm = NativeUnits.CoordToMillimeters(rectangle.GetState_YLocation()),
            rotation_deg = rectangle.GetState_Rotation(),
            size_internal = text.GetState_Size(),
            width_internal = text.GetState_Width(),
            size_mm = NativeUnits.CoordToMillimeters(text.GetState_Size()),
            width_mm = NativeUnits.CoordToMillimeters(text.GetState_Width()),
            font_name = text.GetState_FontName(),
            font_id = text.GetState_FontID(),
            bold = text.GetState_Bold(),
            italic = text.GetState_Italic(),
            mirror = text.GetState_Mirror(),
            multiline = text.GetState_Multiline(),
            use_ttf = text.GetState_UseTTFonts(),
            inverted = text.GetState_Inverted(),
            inverted_border_internal = text.GetState_InvertedTTTextBorder(),
            charset = text.GetState_CharSet(),
            ttf_text_width_internal = text.GetState_TTFTextWidth(),
            ttf_text_height_internal = text.GetState_TTFTextHeight(),
            inverted_rect_width_internal = text.GetState_InvRectWidth(),
            inverted_rect_height_internal = text.GetState_InvRectHeight(),
            use_inverted_rectangle = text.GetState_UseInvertedRectangle(),
            ttf_offset_internal = text.GetState_TTFOffsetFromInvertedRect(),
            word_wrap = text.GetState_WordWrap(),
            multiline_width_internal = text.GetState_MultilineTextWidth(),
            multiline_height_internal = text.GetState_MultilineTextHeight()
        };
    }
    private static object Fill(PCB.IPCB_Fill fill)
    {
        var rectangle = (PCB.IPCB_RectangularPrimitive)fill;
        var x1 = rectangle.GetState_X1Location();
        var y1 = rectangle.GetState_Y1Location();
        var x2 = rectangle.GetState_X2Location();
        var y2 = rectangle.GetState_Y2Location();
        var centerX = (int)(((long)x1 + x2) / 2);
        var centerY = (int)(((long)y1 + y2) / 2);
        return new
        {
            kind = "fill",
            location_x_internal = centerX,
            location_y_internal = centerY,
            anchor_x_internal = rectangle.GetState_XLocation(),
            anchor_y_internal = rectangle.GetState_YLocation(),
            x1_internal = x1,
            y1_internal = y1,
            x2_internal = x2,
            y2_internal = y2,
            width_internal = fill.GetState_Width(),
            length_internal = fill.GetState_Length(),
            location_x_mm = NativeUnits.CoordToMillimeters(centerX),
            location_y_mm = NativeUnits.CoordToMillimeters(centerY),
            width_mm = NativeUnits.CoordToMillimeters(fill.GetState_Width()),
            length_mm = NativeUnits.CoordToMillimeters(fill.GetState_Length()),
            rotation_deg = rectangle.GetState_Rotation()
        };
    }
    private static object Region(PCB.IPCB_Region region)
    {
        object Contour(PCB.IPCB_Contour contour) => new
        {
            points = Enumerable.Range(0, contour.GetState_Count()).Select(index => new { x_internal = contour.GetState_PointX(index), y_internal = contour.GetState_PointY(index), x_mm = NativeUnits.CoordToMillimeters(contour.GetState_PointX(index)), y_mm = NativeUnits.CoordToMillimeters(contour.GetState_PointY(index)) }).ToArray()
        };
        var main = PCB.IPCB_RegionHelper.GetMainContour(region) ?? throw new ApiException(422, "PCBLIB_REGION_CONTOUR_UNAVAILABLE", region.GetState_Name());
        return new
        {
            kind = "region",
            name = region.GetState_Name(),
            region_kind = (int)region.Internal_GetState_Kind(),
            area_internal = region.GetState_Area(),
            area_mm2 = NativeUnits.CoordAreaToSquareMillimeters(region.GetState_Area()),
            cavity_height_internal = region.GetState_CavityHeight(),
            cavity_height_mm = NativeUnits.CoordToMillimeters(region.GetState_CavityHeight()),
            main_contour = Contour(main),
            holes = Enumerable.Range(0, region.GetHoleCount()).Select(index => Contour(PCB.IPCB_RegionHelper.GetHole(region, index))).ToArray()
        };
    }
    private static object Body(PCB.IPCB_ComponentBody body)
    {
        var model = PCB.IPCB_ComponentBodyHelper.GetModel(body);
        double? rx = null, ry = null, rz = null, planar = null;
        int? dz = null;
        int[]? origin = null;
        if (model is not null)
        {
            model.GetState(out var nativeRx, out var nativeRy, out var nativeRz, out var nativeDz);
            var nativeOrigin = PCB.IPCB_ModelHelper.GetOrigin(model);
            rx = nativeRx;
            ry = nativeRy;
            rz = nativeRz;
            dz = nativeDz;
            planar = model.GetRotation();
            origin = [nativeOrigin.X, nativeOrigin.Y];
        }
        return new
        {
            kind = "component-body",
            standoff_height_internal = body.GetStandoffHeight(),
            overall_height_internal = body.GetOverallHeight(),
            standoff_height_mm = NativeUnits.CoordToMillimeters(body.GetStandoffHeight()),
            overall_height_mm = NativeUnits.CoordToMillimeters(body.GetOverallHeight()),
            projection = (int)body.Internal_GetBodyProjection(),
            color_3d = body.GetBodyColor3D(),
            opacity_3d = body.GetBodyOpacity3D(),
            texture = body.GetTexture(),
            texture_rotation_deg = body.GetTextureRotation(),
            model_has_changed = body.GetState_ModelHasChanged(),
            override_color = body.GetOverrideColor(),
            unique_name = body.UniqueName(),
            model_origin_internal = origin,
            model_planar_rotation_deg = planar,
            model_rotation_deg = new double?[] { rx, ry, rz },
            model_dz_internal = dz,
            model_dz_mm = dz is null ? (double?)null : NativeUnits.CoordToMillimeters(dz.Value)
        };
    }

    private static string ItemKind(object value)
    {
        var json = JsonSerializer.Serialize(value);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("specific").GetProperty("kind").GetString() ?? "other";
    }

    internal static object InspectSchLib(string path, string? selected, bool includePrimitives, int pageOffset, int pageLimit)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var library = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) as SCH.ISch_Lib
            ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", "The opened SchLib is unavailable through the schematic server by exact path.", new
            {
                path
            });
        var iterator = SCH.ISch_LibHelper.SchLibIterator_Create(library) ?? throw new ApiException(422, "SCHLIB_ITERATOR_UNAVAILABLE", "Could not create SchLib iterator.");
        var components = new List<object>();
        var warnings = new List<object>();
        var symbolsRead = 0;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    continue;
                JobProgress.Report(symbolsRead++, null, "Reading symbols");
                var component = (SCH.ISch_Component)value;
                var name = component.GetState_LibReference();
                if (!string.IsNullOrWhiteSpace(selected) && !name.Equals(selected, StringComparison.OrdinalIgnoreCase))
                    continue;
                var page = includePrimitives ? InspectSchPrimitives(component, pageOffset, pageLimit, warnings, name) : new PrimitivePage([], 0);
                var primitives = page.Items;
                var nativePartCount = component.GetState_PartCountNoPart0();
                var implementations = Implementations(component);
                components.Add(new
                {
                    name,
                    description = component.GetState_ComponentDescription(),
                    component_kind = ComponentKinds.Token(component),
                    part_count = Math.Max(1, nativePartCount),
                    part_count_native = nativePartCount,
                    part_count_normalized = nativePartCount < 1,
                    display_mode_count = component.GetState_DisplayModeCount(),
                    show_hidden_pins = component.GetState_ShowHiddenPins(),
                    aliases = Enumerable.Range(0, component.GetState_AliasCount()).Select(component.GetState_AliasAt).ToArray(),
                    implementation_count = ((SCHInterfaces.ISchComponent)component).ImplementationCount(),
                    implementations,
                    primitive_details_included = includePrimitives,
                    primitive_count = includePrimitives ? (int?)page.Total : null,
                    pin_count_on_page = includePrimitives ? (int?)primitives.Count(value => ItemKind(value) == "pin") : null,
                    primitive_page = includePrimitives ? new
                    {
                        offset = pageOffset,
                        limit = pageLimit,
                        returned = primitives.Length,
                        total = page.Total,
                        next_offset = pageOffset + primitives.Length < page.Total ? pageOffset + primitives.Length : (int?)null
                    } : null,
                    primitives
                });
                if (!string.IsNullOrWhiteSpace(selected))
                    break;
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(library, ref owned); }
        if (!string.IsNullOrWhiteSpace(selected) && components.Count == 0)
            throw new ApiException(404, "SYMBOL_NOT_FOUND", selected);
        return new
        {
            path,
            kind = "SchLib",
            sha256 = HashFile(path),
            component_count = components.Count,
            components,
            inspection_complete = warnings.Count == 0,
            inspection_warnings = warnings,
            authority = "ISch_Lib/ISch_Component plus typed schematic primitive iteration"
        };
    }

    private static PrimitivePage InspectSchPrimitives(SCH.ISch_Component component, int offset, int limit, List<object> warnings, string componentName)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
        if (iterator is null)
            throw new ApiException(422, "SCHLIB_PRIMITIVE_ITERATOR_UNAVAILABLE", componentName);
        var result = new List<object>();
        var total = 0;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var objectId = value.Internal_GetState_ObjectId();
                if (AltiumEnum.NameOf((SCH.TObjectId)objectId) is "eImplementation" or "eImplementationMap" or "eImplementationsList" or "eMapDefiner")
                    continue;
                var itemIndex = total++;
                if (itemIndex < offset || result.Count >= limit)
                    continue;
                var graphical = (SCH.ISch_GraphicalObject)value;
                var location = Read(() => SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical), warnings, componentName, itemIndex, objectId, "location");
                var common = new
                {
                    object_id = (int)objectId,
                    object_kind = AltiumKinds.SchObject((int)objectId),
                    identifier = Read(value.GetState_IdentifierString, warnings, componentName, itemIndex, objectId, "identifier"),
                    description = Read(value.GetState_DescriptionString, warnings, componentName, itemIndex, objectId, "description"),
                    unique_id = Read(value.GetState_UniqueId, warnings, componentName, itemIndex, objectId, "unique_id"),
                    owner_part_id = Read<int?>(() => graphical.GetState_OwnerPartId(), warnings, componentName, itemIndex, objectId, "owner_part_id"),
                    owner_display_mode = Read<int?>(() => graphical.GetState_OwnerPartDisplayMode(), warnings, componentName, itemIndex, objectId, "owner_display_mode"),
                    x_internal = location?.X,
                    y_internal = location?.Y,
                    x_mil = location is null ? (double?)null : NativeUnits.CoordToMils(location.X),
                    y_mil = location is null ? (double?)null : NativeUnits.CoordToMils(location.Y),
                    color = Read<int?>(() => (int)SCH.ISch_GraphicalObjectHelper.GetState_Color(graphical), warnings, componentName, itemIndex, objectId, "color"),
                    area_color = Read<int?>(() => (int)SCH.ISch_GraphicalObjectHelper.GetState_AreaColor(graphical), warnings, componentName, itemIndex, objectId, "area_color")
                };
                object specific = AltiumEnum.NameOf((SCH.TObjectId)objectId) switch
                {
                    "ePin" => Pin((SCH.ISch_Pin)value),
                    "eRectangle" => new { kind = "rectangle", corner = SCH.ISch_RectangleHelper.GetState_Corner((SCH.ISch_Rectangle)value), line_width = (int)SCH.ISch_RectangleHelper.GetState_LineWidth((SCH.ISch_Rectangle)value), solid = ((SCH.ISch_Rectangle)value).GetState_IsSolid(), transparent = ((SCH.ISch_Rectangle)value).GetState_Transparent() },
                    "eLine" => new { kind = "line", corner = SCH.ISch_LineHelper.GetState_Corner((SCH.ISch_Line)value), line_width = (int)SCH.ISch_LineHelper.GetState_LineWidth((SCH.ISch_Line)value), line_style = (int)SCH.ISch_LineHelper.GetState_LineStyle((SCH.ISch_Line)value) },
                    "eArc" => new { kind = "arc", radius_internal = ((SCH.ISch_Arc)value).GetState_Radius(), start_angle_deg = ((SCH.ISch_Arc)value).GetState_StartAngle(), end_angle_deg = ((SCH.ISch_Arc)value).GetState_EndAngle(), line_width = (int)SCH.ISch_ArcHelper.GetState_LineWidth((SCH.ISch_Arc)value) },
                    "eEllipticalArc" => new { kind = "elliptical-arc", radius_internal = ((SCH.ISch_Arc)value).GetState_Radius(), secondary_radius_internal = ((SCH.ISch_EllipticalArc)value).GetState_SecondaryRadius(), start_angle_deg = ((SCH.ISch_Arc)value).GetState_StartAngle(), end_angle_deg = ((SCH.ISch_Arc)value).GetState_EndAngle(), line_width = (int)SCH.ISch_ArcHelper.GetState_LineWidth((SCH.ISch_Arc)value) },
                    "eEllipse" => new { kind = "ellipse", radius_internal = ((SCH.ISch_Ellipse)value).GetState_Radius(), secondary_radius_internal = ((SCH.ISch_Ellipse)value).GetState_SecondaryRadius(), line_width = (int)SCH.ISch_CircleHelper.GetState_LineWidth((SCH.ISch_Circle)value), solid = ((SCH.ISch_Ellipse)value).GetState_IsSolid(), transparent = ((SCH.ISch_Ellipse)value).GetState_Transparent() },
                    "ePolygon" or "ePolyline" => SchPolygon((SCH.ISch_Polygon)value, objectId),
                    "eTextFrame" => new { kind = "text", text = Read(value.GetState_Text, warnings, componentName, itemIndex, objectId, "text"), corner = SCH.ISch_RectangleHelper.GetState_Corner((SCH.ISch_Rectangle)value), line_width = (int)SCH.ISch_RectangleHelper.GetState_LineWidth((SCH.ISch_Rectangle)value), solid = ((SCH.ISch_Rectangle)value).GetState_IsSolid(), transparent = ((SCH.ISch_Rectangle)value).GetState_Transparent(), word_wrap = ((SCH.ISch_TextFrame)value).GetState_WordWrap(), show_border = ((SCH.ISch_TextFrame)value).GetState_ShowBorder() },
                    "eLabel" => Label((SCH.ISch_Label)value),
                    "eDesignator" => Parameter((SCH.ISch_Parameter)value, "designator"),
                    "eParameter" => Parameter((SCH.ISch_Parameter)value, "parameter"),
                    "eSymbol" => CodecSchIeeeSymbol((SCH.ISch_Symbol)value),
                    _ => new { kind = "other" }
                };
                result.Add(new
                {
                    common,
                    specific
                });
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        return new([.. result], total);
    }

    private static object Pin(SCH.ISch_Pin pin) => new { kind = "pin", name = pin.GetState_Name(), designator = pin.GetState_Designator(), orientation = (int)pin.Internal_GetState_Orientation(), electrical = (int)pin.Internal_GetState_Electrical(), length_internal = pin.GetState_PinLength(), length_mil = NativeUnits.CoordToMils(pin.GetState_PinLength()), show_name = pin.GetState_ShowName(), show_designator = pin.GetState_ShowDesignator(), hidden = pin.GetState_IsHidden(), hidden_net_name = pin.GetState_HiddenNetName(), description = pin.GetState_Description(), swap_id_part = pin.GetState_SwapIdPart(), swap_id_pin = pin.GetState_SwapIdPin(), swap_id_part_pin = pin.GetState_SwapIdPartPin(), swap_id_pair = pin.GetState_SwapIdPair(), symbol_line_width = (int)SCH.ISch_PinHelper.GetState_Symbol_LineWidth(pin) };
    private static object Label(SCH.ISch_Label value) => new { kind = "label", text = value.GetState_Text(), font_id = value.GetState_FontId(), font_spec = CodecSchFont(value.GetState_FontId()), orientation = (int)SCH.ISch_LabelHelper.GetState_Orientation(value), justification = (int)SCH.ISch_LabelHelper.GetState_Justification(value), override_display_string = value.GetState_OverrideDisplayString(), mirrored = value.GetState_IsMirrored() };
    private static object Parameter(SCH.ISch_Parameter value, string kind)
    {
        var complex = (SCH.ISch_ComplexText)value;
        return new
        {
            kind,
            name = value.GetState_Name(),
            value = value.GetState_Text(),
            show_name = value.GetState_ShowName(),
            font_id = value.GetState_FontId(),
            font_spec = CodecSchFont(value.GetState_FontId()),
            orientation = (int)SCH.ISch_LabelHelper.GetState_Orientation(value),
            justification = (int)SCH.ISch_LabelHelper.GetState_Justification(value),
            override_display_string = value.GetState_OverrideDisplayString(),
            mirrored = value.GetState_IsMirrored(),
            autoposition = value.GetState_Autoposition(),
            hidden = value.GetState_IsHidden(),
            text_horz_anchor = (int)SCH.ISch_ComplexTextHelper.GetState_TextHorzAnchor(complex),
            text_vert_anchor = (int)SCH.ISch_ComplexTextHelper.GetState_TextVertAnchor(complex),
            read_only_state = (int)SCH.ISch_ParameterHelper.GetState_ReadOnlyState(value),
            description = value.GetState_Description(),
            allow_library_synchronize = value.GetState_AllowLibrarySynchronize(),
            allow_database_synchronize = value.GetState_AllowDatabaseSynchronize(),
            parameter_type = (int)SCH.ISch_ParameterHelper.GetState_ParamType(value)
        };
    }
    private static object[] Implementations(SCH.ISch_Component component)
    {
        var typed = (SCHInterfaces.ISchComponent)component;
        var result = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var modelType in new[] { "PCBLIB", "Footprint" })
        {
            var implementation = typed.GetState_ImplementationCurrentByModelType(modelType);
            if (implementation is null)
                continue;
            var key = implementation.GetState_ModelType() + "\n" + implementation.GetState_ModelName();
            if (!seen.Add(key))
                continue;
            var links = new List<object>();
            for (var index = 0; index < implementation.GetState_DatafileLinkCount(); index++)
            {
                var link = implementation.GetState_SchDatafileLink(index);
                links.Add(new
                {
                    entity_name = link.GetState_EntityName(),
                    location = link.GetState_Location(),
                    file_kind = link.GetState_FileKind()
                });
            }
            result.Add(new
            {
                description = implementation.GetState_Description(),
                use_component_library = implementation.GetState_UseComponentLibrary(),
                model_name = implementation.GetState_ModelName(),
                model_type = implementation.GetState_ModelType(),
                integrated_model = implementation.GetState_IntegratedModel(),
                database_model = implementation.GetState_DatabaseModel(),
                datalinks_locked = implementation.GetState_DatalinksLocked(),
                database_datalinks_locked = implementation.GetState_DatabaseDatalinksLocked(),
                is_current = implementation.GetState_IsCurrent(),
                map_as_string = implementation.GetState_MapAsString(),
                model_vault_guid = implementation.GetState_ModelVaultGUID(),
                model_item_guid = implementation.GetState_ModelItemGUID(),
                model_revision_guid = implementation.GetState_ModelRevisionGUID(),
                datafile_links = links
            });
        }
        return [.. result];
    }
    private static object SchPolygon(SCH.ISch_Polygon polygon, int objectId) => new
    {
        kind = objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePolygon") ? "polygon" : "polyline",
        vertices = Enumerable.Range(1, polygon.GetState_VerticesCount()).Select(index => SCH.ISch_PolygonHelper.GetState_Vertex(polygon, index)).ToArray(),
        line_width = (int)SCH.ISch_PolygonHelper.GetState_LineWidth(polygon),
        solid = polygon.GetState_IsSolid(),
        transparent = polygon.GetState_Transparent()
    };

    /// <summary>
    /// Observe-only SchLib census: one iterator walk, fields the SchLib codec
    /// reads, written as JsonObject. Public library.inspect keeps the full ABI.
    /// </summary>
    internal static List<CodecComponentPage> InspectSchLibraryCodec(IClient client, string path)
    {
        var profOpen = Prof.Span("library.codec.open");
        _ = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCHLIB", path)
            ?? throw new ApiException(422, "SCHLIB_OPEN_FAILED", path);
        profOpen.Dispose();
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var library = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) as SCH.ISch_Lib
            ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", path);
        var iterator = SCH.ISch_LibHelper.SchLibIterator_Create(library) ?? throw new ApiException(422, "SCHLIB_ITERATOR_UNAVAILABLE", path);
        var pages = new List<CodecComponentPage>();
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    continue;
                var component = (SCH.ISch_Component)value;
                var name = component.GetState_LibReference();
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var warnings = new List<object>();
                using var profComponent = Prof.Span("library.codec.sch_component");
                var page = InspectSchPrimitivesCodec(component, 0, int.MaxValue, warnings, name);
                pages.Add(new CodecComponentPage(CodecSchHeader(component, name), page.Primitives, warnings.Count == 0, null, page.Total));
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(library, ref owned); }
        return pages;
    }

    internal static CodecComponentPage InspectSchComponentCodec(IClient client, string path, string name, int offset, int limit)
    {
        _ = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCHLIB", path)
            ?? throw new ApiException(422, "SCHLIB_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var library = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) as SCH.ISch_Lib
            ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", path);
        var iterator = SCH.ISch_LibHelper.SchLibIterator_Create(library) ?? throw new ApiException(422, "SCHLIB_ITERATOR_UNAVAILABLE", path);
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    continue;
                var component = (SCH.ISch_Component)value;
                if (!component.GetState_LibReference().Equals(name, StringComparison.OrdinalIgnoreCase))
                    continue;
                var warnings = new List<object>();
                var page = InspectSchPrimitivesCodec(component, offset, limit, warnings, name);
                var next = offset + page.Primitives.Count < page.Total ? offset + page.Primitives.Count : (int?)null;
                return new CodecComponentPage(CodecSchHeader(component, name), page.Primitives, warnings.Count == 0, next, page.Total);
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(library, ref owned); }
        throw new ApiException(404, "SYMBOL_NOT_FOUND", name);
    }

    private static JsonObject CodecSchHeader(SCH.ISch_Component component, string name)
    {
        var nativePartCount = component.GetState_PartCountNoPart0();
        var aliases = new JsonArray();
        var aliasCount = component.GetState_AliasCount();
        for (var index = 0; index < aliasCount; index++)
            aliases.Add(component.GetState_AliasAt(index));
        var header = new JsonObject
        {
            ["name"] = name,
            ["description"] = component.GetState_ComponentDescription() ?? "",
            ["part_count"] = Math.Max(1, nativePartCount),
            ["display_mode_count"] = component.GetState_DisplayModeCount(),
            ["show_hidden_pins"] = component.GetState_ShowHiddenPins(),
            ["aliases"] = aliases,
            ["implementation_count"] = ((SCHInterfaces.ISchComponent)component).ImplementationCount(),
            ["implementations"] = ImplementationsCodec(component)
        };
        ComponentKinds.Observe(component, header);
        return header;
    }

    internal static (JsonArray Primitives, int Total) InspectSchPrimitivesCodec(SCH.ISch_Component component, int offset, int limit, List<object> warnings, string componentName)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
        if (iterator is null)
            throw new ApiException(422, "SCHLIB_PRIMITIVE_ITERATOR_UNAVAILABLE", componentName);
        var primitives = new JsonArray();
        var total = 0;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var objectId = value.Internal_GetState_ObjectId();
                if (AltiumEnum.NameOf((SCH.TObjectId)objectId) is "eImplementation" or "eImplementationMap" or "eImplementationsList" or "eMapDefiner")
                    continue;
                var itemIndex = total++;
                if (itemIndex < offset || primitives.Count >= limit)
                    continue;
                primitives.Add(new JsonObject { ["common"] = CodecSchCommon(value, (SCH.ISch_GraphicalObject)value, objectId, warnings, componentName, itemIndex), ["specific"] = CodecSchSpecific(value, objectId, warnings, componentName, itemIndex) });
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        return (primitives, total);
    }

    internal static JsonObject CodecSchCommon(SCH.ISch_BasicContainer value, SCH.ISch_GraphicalObject graphical, int objectId, List<object> warnings, string componentName, int itemIndex)
    {
        var location = Read(() => SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical), warnings, componentName, itemIndex, objectId, "location");
        // Preserve the native discriminator and Altium's own textual identity in
        // every library record.  Besides making the long-tail envelope
        // inspectable, this makes an unsupported primitive a precise, actionable
        // loss finding instead of an opaque `kind: other` blocker.
        var common = new JsonObject
        {
            ["object_id"] = objectId,
            ["object_kind"] = AltiumKinds.SchObject(objectId),
            ["identifier"] = Read(value.GetState_IdentifierString, warnings, componentName, itemIndex, objectId, "identifier"),
            ["description"] = Read(value.GetState_DescriptionString, warnings, componentName, itemIndex, objectId, "description"),
            ["unique_id"] = Read(value.GetState_UniqueId, warnings, componentName, itemIndex, objectId, "unique_id")
        };
        var ownerPart = Read<int?>(() => graphical.GetState_OwnerPartId(), warnings, componentName, itemIndex, objectId, "owner_part_id");
        var ownerMode = Read<int?>(() => graphical.GetState_OwnerPartDisplayMode(), warnings, componentName, itemIndex, objectId, "owner_display_mode");
        if (ownerPart is int part)
            common["owner_part_id"] = part;
        if (ownerMode is int mode)
            common["owner_display_mode"] = mode;
        if (location is not null)
        {
            common["x_internal"] = location.X;
            common["y_internal"] = location.Y;
        }
        var color = Read<int?>(() => (int)SCH.ISch_GraphicalObjectHelper.GetState_Color(graphical), warnings, componentName, itemIndex, objectId, "color");
        var area = Read<int?>(() => (int)SCH.ISch_GraphicalObjectHelper.GetState_AreaColor(graphical), warnings, componentName, itemIndex, objectId, "area_color");
        if (color is int colorValue)
            common["color"] = colorValue;
        if (area is int areaValue)
            common["area_color"] = areaValue;
        return common;
    }

    internal static JsonObject CodecSchSpecific(SCH.ISch_BasicContainer value, int objectId, List<object> warnings, string componentName, int itemIndex)
    {
        // AD26's native TObjectId ABI assigns elliptical arcs discriminator 9.
        // Keep this explicit guard ahead of the generated enum switch: fresh
        // host loads have been observed to miss the enum-pattern arm even
        // though reflection and Internal_GetState_ObjectId both report 9.
        if (objectId == 9)
            return CodecSchEllipticalArc((SCH.ISch_EllipticalArc)value);
        return AltiumEnum.NameOf((SCH.TObjectId)objectId) switch
        {
            "ePin" => CodecSchPin((SCH.ISch_Pin)value),
            "eRectangle" => CodecSchRectangle((SCH.ISch_Rectangle)value, "rectangle"),
            "eLine" => CodecSchLine((SCH.ISch_Line)value),
            "eArc" => CodecSchArc((SCH.ISch_Arc)value),
            "eEllipse" => CodecSchEllipse((SCH.ISch_Ellipse)value),
            "ePolygon" or "ePolyline" => CodecSchPolygon((SCH.ISch_Polygon)value, objectId),
            "eTextFrame" => CodecSchText((SCH.ISch_TextFrame)value, warnings, componentName, itemIndex, objectId),
            "eLabel" => CodecSchLabel((SCH.ISch_Label)value),
            "eDesignator" => CodecSchParameter((SCH.ISch_Parameter)value, "designator"),
            "eParameter" => CodecSchParameter((SCH.ISch_Parameter)value, "parameter"),
            "eSymbol" => CodecSchIeeeSymbol((SCH.ISch_Symbol)value),
            _ => new JsonObject { ["kind"] = "other" }
        };
    }

    /// <summary>An IEEE symbol primitive (ISch_Symbol: the glyph as Altium's TIeeeSymbol number, orientation, mirror,
    /// line width and scale factor).</summary>
    internal static JsonObject CodecSchIeeeSymbol(SCH.ISch_Symbol symbol) => new()
    {
        ["kind"] = "ieee-symbol",
        ["symbol"] = symbol.Internal_GetState_Symbol(),
        ["orientation"] = symbol.Internal_GetState_Orientation(),
        ["mirrored"] = symbol.GetState_IsMirrored(),
        ["line_width"] = symbol.Internal_GetState_LineWidth(),
        ["size_internal"] = symbol.GetState_ScaleFactor()
    };

    private static JsonObject CodecSchPin(SCH.ISch_Pin pin)
    {
        var item = CodecSchPinCommon(pin);
        // Only a custom pin-number position is written, so pins at Altium's default position read back unchanged.
        if (AltiumEnum.Is(SCH.ISch_PinHelper.GetState_Designator_PositionMode(pin), "ePinItemMode_Custom"))
            item["designator_margin_internal"] = pin.GetState_Designator_CustomPosition_Margin();
        return item;
    }

    private static JsonObject CodecSchPinCommon(SCH.ISch_Pin pin) => new()
    {
        ["kind"] = "pin",
        ["name"] = pin.GetState_Name(),
        ["designator"] = pin.GetState_Designator(),
        ["orientation"] = (int)pin.Internal_GetState_Orientation(),
        ["electrical"] = (int)pin.Internal_GetState_Electrical(),
        ["length_internal"] = pin.GetState_PinLength(),
        ["show_name"] = pin.GetState_ShowName(),
        ["show_designator"] = pin.GetState_ShowDesignator(),
        ["hidden"] = pin.GetState_IsHidden(),
        ["hidden_net_name"] = pin.GetState_HiddenNetName(),
        ["description"] = pin.GetState_Description(),
        ["swap_id_part"] = pin.GetState_SwapIdPart(),
        ["swap_id_pin"] = pin.GetState_SwapIdPin(),
        ["swap_id_part_pin"] = pin.GetState_SwapIdPartPin(),
        ["swap_id_pair"] = pin.GetState_SwapIdPair(),
        ["symbol_line_width"] = (int)SCH.ISch_PinHelper.GetState_Symbol_LineWidth(pin),
        // Pin IEEE symbols (Altium's TIeeeSymbol number per pin edge: inside the body, on the body edge, outside the
        // body, on the outer pin end), e.g. 1 = Dot, 3 = Clock.
        ["symbol_inner"] = (int)SCH.ISch_PinHelper.GetState_Symbol_Inner(pin),
        ["symbol_inner_edge"] = (int)SCH.ISch_PinHelper.GetState_Symbol_InnerEdge(pin),
        ["symbol_outer"] = (int)SCH.ISch_PinHelper.GetState_Symbol_Outer(pin),
        ["symbol_outer_edge"] = (int)SCH.ISch_PinHelper.GetState_Symbol_OuterEdge(pin)
    };

    private static JsonObject CodecSchRectangle(SCH.ISch_Rectangle rectangle, string kind) => new()
    {
        ["kind"] = kind,
        ["corner"] = CodecPoint(SCH.ISch_RectangleHelper.GetState_Corner(rectangle)),
        ["line_width"] = (int)SCH.ISch_RectangleHelper.GetState_LineWidth(rectangle),
        ["solid"] = rectangle.GetState_IsSolid(),
        ["transparent"] = rectangle.GetState_Transparent()
    };

    private static JsonObject CodecSchLine(SCH.ISch_Line line) => new()
    {
        ["kind"] = "line",
        ["corner"] = CodecPoint(SCH.ISch_LineHelper.GetState_Corner(line)),
        ["line_width"] = (int)SCH.ISch_LineHelper.GetState_LineWidth(line),
        ["line_style"] = (int)SCH.ISch_LineHelper.GetState_LineStyle(line)
    };

    private static JsonObject CodecSchArc(SCH.ISch_Arc arc) => new()
    {
        ["kind"] = "arc",
        ["radius_internal"] = arc.GetState_Radius(),
        ["start_angle_deg"] = AsDouble(arc.GetState_StartAngle()),
        ["end_angle_deg"] = AsDouble(arc.GetState_EndAngle()),
        ["line_width"] = (int)SCH.ISch_ArcHelper.GetState_LineWidth(arc)
    };

    private static JsonObject CodecSchEllipticalArc(SCH.ISch_EllipticalArc arc) => new()
    {
        ["kind"] = "elliptical-arc",
        ["radius_internal"] = ((SCH.ISch_Arc)arc).GetState_Radius(),
        ["secondary_radius_internal"] = arc.GetState_SecondaryRadius(),
        ["start_angle_deg"] = AsDouble(((SCH.ISch_Arc)arc).GetState_StartAngle()),
        ["end_angle_deg"] = AsDouble(((SCH.ISch_Arc)arc).GetState_EndAngle()),
        ["line_width"] = (int)SCH.ISch_ArcHelper.GetState_LineWidth((SCH.ISch_Arc)arc)
    };

    private static JsonObject CodecSchEllipse(SCH.ISch_Ellipse ellipse) => new()
    {
        ["kind"] = "ellipse",
        ["radius_internal"] = ellipse.GetState_Radius(),
        ["secondary_radius_internal"] = ellipse.GetState_SecondaryRadius(),
        ["line_width"] = (int)SCH.ISch_CircleHelper.GetState_LineWidth(ellipse),
        ["solid"] = ellipse.GetState_IsSolid(),
        ["transparent"] = ellipse.GetState_Transparent()
    };

    private static JsonObject CodecSchPolygon(SCH.ISch_Polygon polygon, int objectId)
    {
        var vertices = new JsonArray();
        var count = polygon.GetState_VerticesCount();
        for (var index = 1; index <= count; index++)
            vertices.Add(CodecPoint(SCH.ISch_PolygonHelper.GetState_Vertex(polygon, index)));
        return new JsonObject
        {
            ["kind"] = objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePolygon") ? "polygon" : "polyline",
            ["vertices"] = vertices,
            ["line_width"] = (int)SCH.ISch_PolygonHelper.GetState_LineWidth(polygon),
            ["solid"] = polygon.GetState_IsSolid(),
            ["transparent"] = polygon.GetState_Transparent()
        };
    }

    private static JsonObject CodecSchText(SCH.ISch_TextFrame frame, List<object> warnings, string componentName, int itemIndex, int objectId)
    {
        var rectangle = (SCH.ISch_Rectangle)frame;
        return new JsonObject
        {
            ["kind"] = "text",
            ["text"] = Read(frame.GetState_Text, warnings, componentName, itemIndex, objectId, "text"),
            ["corner"] = CodecPoint(SCH.ISch_RectangleHelper.GetState_Corner(rectangle)),
            ["line_width"] = (int)SCH.ISch_RectangleHelper.GetState_LineWidth(rectangle),
            ["solid"] = rectangle.GetState_IsSolid(),
            ["transparent"] = rectangle.GetState_Transparent(),
            ["word_wrap"] = frame.GetState_WordWrap(),
            ["show_border"] = frame.GetState_ShowBorder()
        };
    }

    private static JsonObject CodecSchFont(int fontId)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var manager = SCH.ISch_ServerInterfaceHelper.GetState_FontManager(server) ?? throw new ApiException(422, "SCH_FONT_MANAGER_UNAVAILABLE", "The native schematic font manager is unavailable.");
        var size = 0;
        var rotation = 0;
        var underline = false;
        var italic = false;
        var bold = false;
        var strikeout = false;
        var name = "";
        manager.GetFontSpec(fontId, ref size, ref rotation, ref underline, ref italic, ref bold, ref strikeout, ref name);
        return new JsonObject
        {
            ["name"] = name,
            ["size_internal"] = size,
            ["rotation"] = rotation,
            ["underline"] = underline,
            ["italic"] = italic,
            ["bold"] = bold,
            ["strikeout"] = strikeout
        };
    }

    private static JsonObject CodecSchLabel(SCH.ISch_Label value) => new()
    {
        ["kind"] = "label",
        ["text"] = value.GetState_Text(),
        ["font_id"] = value.GetState_FontId(),
        ["font_spec"] = CodecSchFont(value.GetState_FontId()),
        ["orientation"] = (int)SCH.ISch_LabelHelper.GetState_Orientation(value),
        ["justification"] = (int)SCH.ISch_LabelHelper.GetState_Justification(value),
        ["override_display_string"] = value.GetState_OverrideDisplayString(),
        ["mirrored"] = value.GetState_IsMirrored()
    };

    private static JsonObject CodecSchParameter(SCH.ISch_Parameter value, string kind)
    {
        var complex = (SCH.ISch_ComplexText)value;
        return new JsonObject
        {
            ["kind"] = kind,
            ["name"] = value.GetState_Name(),
            ["value"] = value.GetState_Text(),
            ["show_name"] = value.GetState_ShowName(),
            ["font_id"] = value.GetState_FontId(),
            ["font_spec"] = CodecSchFont(value.GetState_FontId()),
            ["orientation"] = (int)SCH.ISch_LabelHelper.GetState_Orientation(value),
            ["justification"] = (int)SCH.ISch_LabelHelper.GetState_Justification(value),
            ["override_display_string"] = value.GetState_OverrideDisplayString(),
            ["mirrored"] = value.GetState_IsMirrored(),
            ["autoposition"] = value.GetState_Autoposition(),
            ["hidden"] = value.GetState_IsHidden(),
            ["text_horz_anchor"] = (int)SCH.ISch_ComplexTextHelper.GetState_TextHorzAnchor(complex),
            ["text_vert_anchor"] = (int)SCH.ISch_ComplexTextHelper.GetState_TextVertAnchor(complex),
            ["read_only_state"] = (int)SCH.ISch_ParameterHelper.GetState_ReadOnlyState(value),
            ["description"] = value.GetState_Description(),
            ["allow_library_synchronize"] = value.GetState_AllowLibrarySynchronize(),
            ["allow_database_synchronize"] = value.GetState_AllowDatabaseSynchronize(),
            ["parameter_type"] = (int)SCH.ISch_ParameterHelper.GetState_ParamType(value)
        };
    }

    internal static JsonArray ImplementationsCodec(SCH.ISch_Component component)
    {
        var result = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // The component iterator exposes every IImplementation child, whereas
        // GetState_ImplementationCurrentByModelType returns only one current
        // entry and silently hid ordinary multi-model library symbols.
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component)
            ?? throw new ApiException(422, "SCHLIB_IMPLEMENTATION_ITERATOR_UNAVAILABLE", component.GetState_LibReference());
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eImplementation"))
                    continue;
                var implementation = (SCHInterfaces.IImplementation)(object)value;
                var key = implementation.GetState_ModelType() + "\n" + implementation.GetState_ModelName();
                if (!seen.Add(key))
                    continue;
                result.Add(CodecImplementation(implementation));
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        return result;
    }

    private static JsonObject CodecImplementation(SCHInterfaces.IImplementation implementation)
    {
        var links = new JsonArray();
        for (var index = 0; index < implementation.GetState_DatafileLinkCount(); index++)
        {
            var link = implementation.GetState_SchDatafileLink(index);
            links.Add(new JsonObject { ["entity_name"] = link.GetState_EntityName(), ["location"] = link.GetState_Location(), ["file_kind"] = link.GetState_FileKind() });
        }
        return new JsonObject
        {
            ["description"] = implementation.GetState_Description(),
            ["use_component_library"] = implementation.GetState_UseComponentLibrary(),
            ["model_name"] = implementation.GetState_ModelName(),
            ["model_type"] = implementation.GetState_ModelType(),
            ["integrated_model"] = implementation.GetState_IntegratedModel(),
            ["database_model"] = implementation.GetState_DatabaseModel(),
            ["datalinks_locked"] = implementation.GetState_DatalinksLocked(),
            ["database_datalinks_locked"] = implementation.GetState_DatabaseDatalinksLocked(),
            ["is_current"] = implementation.GetState_IsCurrent(),
            ["map_as_string"] = implementation.GetState_MapAsString(),
            ["model_vault_guid"] = implementation.GetState_ModelVaultGUID(),
            ["model_item_guid"] = implementation.GetState_ModelItemGUID(),
            ["model_revision_guid"] = implementation.GetState_ModelRevisionGUID(),
            ["datafile_links"] = links
        };
    }

    internal static JsonObject CodecPoint(DXP.Point point) => new() { ["X"] = point.X, ["Y"] = point.Y };

    private static T? Read<T>(Func<T> read, List<object> warnings, string component, int primitiveIndex, int objectId, string field)
    {
        try
        {
            return read();
        }
        catch (Exception error)
        {
            warnings.Add(new
            {
                component,
                primitive_index = primitiveIndex,
                object_id = objectId,
                field,
                error_type = error.GetType().Name,
                error = error.Message
            });
            return default;
        }
    }

    internal sealed record PrimitivePage(object[] Items, int Total);

    internal sealed record CodecComponentPage(JsonObject Component, JsonArray Primitives, bool Complete, int? NextOffset, int Total);

    /// <summary>
    /// Observe-only primitive census: the fields the PcbLib codec reads, written
    /// as JsonObject. Public library.inspect keeps the full ABI surface.
    /// </summary>
    internal static List<CodecComponentPage> InspectPcbLibraryCodec(IClient client, string path)
    {
        if (PCB.GlobalVars.PCBServer is null)
            client.StartServer("PCB");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable after native StartServer.");
        var profOpen = Prof.Span("library.codec.open");
        var library = FindOrLoadPcbLibraryForRead(server, path)
            ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
        profOpen.Dispose();
        var pages = new List<CodecComponentPage>();
        for (var index = 0; index < library.ComponentCount(); index++)
        {
            using var profComponent = Prof.Span("library.codec.pcb_component");
            var component = PCB.IPCB_LibraryHelper.GetComponent(library, index);
            if (component is null)
                continue;
            var name = component.GetState_Pattern();
            if (string.IsNullOrWhiteSpace(name) || string.Equals(name, "FileVersionInfo", StringComparison.Ordinal))
                continue;
            var group = (PCB.IPCB_Group)component;
            var page = InspectPcbPrimitivesCodec(component, 0, 5000);
            if (page.Total > 5000)
                throw new ApiException(422, "PCBLIB_PRIMITIVE_PAGE_OVERFLOW", name, new
                {
                    total = page.Total
                });
            var header = new JsonObject
            {
                ["pattern"] = name,
                ["description"] = component.GetState_Description() ?? "",
                ["x_internal"] = group.GetState_XLocation(),
                ["y_internal"] = group.GetState_YLocation()
            };
            ComponentKinds.Observe(component, header);
            pages.Add(new CodecComponentPage(header, page.Primitives, true, null, page.Total));
        }
        return pages;
    }

    internal static CodecComponentPage InspectPcbComponentCodec(IClient client, string path, string name, int offset, int limit)
    {
        if (PCB.GlobalVars.PCBServer is null)
            client.StartServer("PCB");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable after native StartServer.");
        var library = FindOrLoadPcbLibraryForRead(server, path)
            ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
        var component = PCB.IPCB_LibraryHelper.GetComponentByName(library, name) ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", name);
        var group = (PCB.IPCB_Group)component;
        var page = InspectPcbPrimitivesCodec(component, offset, limit);
        var header = new JsonObject
        {
            ["pattern"] = component.GetState_Pattern(),
            ["description"] = component.GetState_Description() ?? "",
            ["x_internal"] = group.GetState_XLocation(),
            ["y_internal"] = group.GetState_YLocation()
        };
        ComponentKinds.Observe(component, header);
        var next = offset + page.Primitives.Count < page.Total ? offset + page.Primitives.Count : (int?)null;
        return new CodecComponentPage(header, page.Primitives, true, next, page.Total);
    }

    private static (JsonArray Primitives, int Total) InspectPcbPrimitivesCodec(PCB.IPCB_LibComponent component, int offset, int limit)
    {
        var group = (PCB.IPCB_Group)component;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
        if (iterator is null)
            throw new ApiException(422, "PCBLIB_PRIMITIVE_ITERATOR_UNAVAILABLE", component.GetState_Pattern());
        var primitives = new JsonArray();
        var total = 0;
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null;
                value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var itemIndex = total++;
                if (itemIndex < offset || primitives.Count >= limit)
                    continue;
                primitives.Add(new JsonObject { ["common"] = CodecCommon(value), ["specific"] = CodecSpecific(value) });
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return (primitives, total);
    }

    private static JsonObject CodecCommon(PCB.IPCB_Primitive value)
    {
        var primitive2 = (PCB.IPCB_Primitive2)value;
        var layer = value.Internal_GetState_Layer();
        var paste = value.GetState_PasteMaskExpansion();
        var solder = value.GetState_SolderMaskExpansion();
        var pasteMode = PCB.IPCB_Primitive2Helper.GetState_PasteMaskExpansionMode(primitive2);
        var solderMode = PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2);
        var row = new JsonObject
        {
            ["unique_id"] = value.GetState_UniqueId(),
            ["layer_name"] = ((PCB.TV6_Layer)layer).ToString(),
            ["is_keepout"] = value.GetState_IsKeepout(),
            ["locked"] = !value.GetState_Moveable(),
            ["enabled"] = value.GetState_Enabled(),
            ["union_index"] = value.GetState_UnionIndex(),
            ["paste_mask_expansion_internal"] = paste,
            ["paste_mask_expansion_mode_name"] = ((PCB.TMaskExpansionMode)pasteMode).ToString(),
            ["paste_mask_enabled"] = primitive2.GetState_PasteMaskEnabled(),
            ["solder_mask_expansion_internal"] = solder,
            ["solder_mask_expansion_mode_name"] = ((PCB.TMaskExpansionMode)solderMode).ToString(),
            ["tenting_top"] = value.GetState_IsTenting_Top(),
            ["tenting_bottom"] = value.GetState_IsTenting_Bottom(),
            ["testpoint_top"] = value.GetState_IsTestPoint_Top(),
            ["testpoint_bottom"] = value.GetState_IsTestPoint_Bottom(),
            ["assembly_testpoint_top"] = value.GetState_IsAssyTestPoint_Top(),
            ["assembly_testpoint_bottom"] = value.GetState_IsAssyTestPoint_Bottom()
        };
        // Paste sized by percent instead of by expansion: emitted only when on (existing hashes unchanged).
        if (primitive2.GetState_PasteMaskUsePercent())
            row["paste_mask_percent"] = AsDouble(primitive2.GetState_PasteMaskPercent());
        return row;
    }

    private static JsonObject CodecSpecific(PCB.IPCB_Primitive value)
    {
        var objectId = value.Internal_GetState_ObjectID();
        return AltiumEnum.NameOf((PCB.TObjectId)objectId) switch
        {
            "ePadObject" => CodecPad((PCB.IPCB_Pad)value),
            "eViaObject" => CodecVia((PCB.IPCB_Via)value),
            "eTrackObject" => CodecTrack((PCB.IPCB_Track)value),
            "eArcObject" => CodecArc((PCB.IPCB_Arc)value),
            "eFillObject" => CodecFill((PCB.IPCB_Fill)value),
            "eTextObject" => CodecText((PCB.IPCB_Text)value),
            "eComponentBodyObject" => CodecBody((PCB.IPCB_ComponentBody)value),
            "eRegionObject" => CodecRegion((PCB.IPCB_Region)value),
            _ => new JsonObject { ["kind"] = "other" }
        };
    }

    /// <summary>F05: pad layers whose shape is custom (IPCB_CustomPadShape), as compact outlines in the pad-local frame that
    /// RegionShapeOnLayer reports: [{layer top|mid|bottom, shape_kind (TShapeSubKind, 0 = free polygon), main_contour_internal [[x,y]..],
    /// holes_internal [[[x,y]..]..]}]. Null when the pad has no custom shape, so ordinary pads keep their codec bytes.</summary>
    internal static readonly (string Name, uint Id)[] PadShapeLayers = [("top", 0x01000001u), ("mid", 0x01000002u), ("bottom", 0x0100FFFFu)];
    internal static JsonArray? PadCustomShapes(PCB.IPCB_Pad pad)
    {
        if (pad is not PCB.IPCB_CustomPadShape custom || ((PCB.IPCB_Pad4)(object)pad).HasCustomShapes() is false)
            return null;
        var custom10 = (int)AltiumEnum.Value<PCB.TShape>("eCustomShape");
        var shapes = new[] { (int)pad.Internal_GetState_TopShape(), (int)pad.Internal_GetState_MidShape(), (int)pad.Internal_GetState_BotShape() };
        var simple = (int)pad.Internal_GetState_Mode() == 0;
        var result = new JsonArray();
        for (var index = 0; index < PadShapeLayers.Length; index++)
        {
            if (shapes[index] != custom10 && !(index == 0 && shapes.All(shape => shape != custom10)))
                continue;
            if (simple && index > 0)
                break;
            var layer = new PCB.V7_LayerBase { ID = PadShapeLayers[index].Id };
            PCB.IV7_Layer kindLayer = layer;
            var region = custom.Internal_GetState_RegionShapeOnLayer(layer) as PCB.IPCB_Region;
            if (region is null && index == 0 && pad.Internal_GetState_V7Layer() is { } own)
            {
                region = custom.Internal_GetState_RegionShapeOnLayer(own) as PCB.IPCB_Region;
                kindLayer = own;
            }
            if (region is null)
                continue;
            var holes = new JsonArray();
            for (var hole = 0; hole < region.GetHoleCount(); hole++)
                holes.Add(PointPairs(PCB.IPCB_RegionHelper.GetHole(region, hole)));
            result.Add(new JsonObject
            {
                ["layer"] = PadShapeLayers[index].Name,
                ["shape_kind"] = custom.Internal_GetProperty_CustomShapeKind(kindLayer),
                ["main_contour_internal"] = PointPairs(PCB.IPCB_RegionHelper.GetMainContour(region) ?? throw new ApiException(422, "PAD_CUSTOM_SHAPE_CONTOUR_UNAVAILABLE", pad.GetState_Name())),
                ["holes_internal"] = holes
            });
        }
        return result.Count == 0 ? null : result;
    }

    private static JsonArray PointPairs(PCB.IPCB_Contour contour)
    {
        var points = new JsonArray();
        for (var index = 0; index < contour.GetState_Count(); index++)
            points.Add(new JsonArray(contour.GetState_PointX(index), contour.GetState_PointY(index)));
        return points;
    }

    private static JsonObject CodecPad(PCB.IPCB_Pad pad)
    {
        var x = pad.GetState_XLocation();
        var y = pad.GetState_YLocation();
        var hole = pad.GetState_HoleSize();
        var topX = pad.GetState_TopXSize();
        var topY = pad.GetState_TopYSize();
        var v7 = pad.Internal_GetState_V7Layer();
        var row = new JsonObject
        {
            ["kind"] = "pad",
            ["name"] = pad.GetState_Name(),
            ["x_internal"] = x,
            ["y_internal"] = y,
            ["rotation_deg"] = AsDouble(pad.GetState_Rotation()),
            ["mode"] = (int)pad.Internal_GetState_Mode(),
            ["plated"] = pad.GetState_Plated(),
            ["hole_size_internal"] = hole,
            ["hole_width_internal"] = pad.GetState_HoleWidth(),
            ["hole_rotation_deg"] = AsDouble(pad.GetState_HoleRotation()),
            ["drill_type"] = (int)pad.Internal_GetState_DrillType(),
            ["hole_type"] = (int)pad.Internal_GetState_HoleType(),
            ["top_x_internal"] = topX,
            ["top_y_internal"] = topY,
            ["mid_x_internal"] = pad.GetState_MidXSize(),
            ["mid_y_internal"] = pad.GetState_MidYSize(),
            ["bottom_x_internal"] = pad.GetState_BotXSize(),
            ["bottom_y_internal"] = pad.GetState_BotYSize(),
            ["top_shape_name"] = ((PCB.TShape)pad.Internal_GetState_TopShape()).ToString(),
            ["mid_shape_name"] = ((PCB.TShape)pad.Internal_GetState_MidShape()).ToString(),
            ["bottom_shape_name"] = ((PCB.TShape)pad.Internal_GetState_BotShape()).ToString(),
            ["corner_radius_internal"] = ((PCB.IPCB_Pad2)pad).GetState_CornerRadiusOnLayer(v7),
            ["hole_positive_tolerance_internal"] = pad.GetState_HolePositiveTolerance(),
            ["hole_negative_tolerance_internal"] = pad.GetState_HoleNegativeTolerance(),
            ["jumper_id"] = pad.GetState_JumperID(),
            ["solder_mask_expansion_from_hole_edge"] = pad.GetState_SolderMaskExpansionFromHoleEdge()
        };
        if (PadCustomShapes(pad) is { } customShapes)
            row["custom_shapes"] = customShapes;
        CodecPadStack(pad, row);
        CodecPadMasks(pad, row);
        return row;
    }

    /// <summary>Pad mask detail beyond the shared expansion, emitted only when not default so existing
    /// observations keep their hashes: the bottom solder mask expansion when top and bottom are separate.
    /// Altium keeps it in the pad cache (V7_PadCache), not on the pad primitive.</summary>
    private static void CodecPadMasks(PCB.IPCB_Pad pad, JsonObject row)
    {
        var cache = PCB.IPCB_PadHelper.GetState_Cache(pad);
        if (cache.UseSeparateExpansions)
            row["solder_mask_bottom_expansion_internal"] = cache.SolderMaskBottomExpansion;
    }

    /// <summary>Pad-stack detail beyond the top/mid/bottom summary, emitted only when not default so
    /// existing observations keep their hashes: offsets from the hole (mid/bottom only where they differ
    /// from top) and, for full-stack pads (mode 2), every inner layer's size, shape and offset.</summary>
    private static void CodecPadStack(PCB.IPCB_Pad pad, JsonObject row)
    {
        var top = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer");
        var mid1 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer1");
        var mid30 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer30");
        var bottom = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");
        (int X, int Y) Offset(int id) => (pad.GetState_XPadOffsetOnLayer(id), pad.GetState_YPadOffsetOnLayer(id));
        var t = Offset(top);
        var m = Offset(mid1);
        var b = Offset(bottom);
        if (t != (0, 0) || m != (0, 0) || b != (0, 0))
        {
            row["offset_x_internal"] = t.X;
            row["offset_y_internal"] = t.Y;
            if (m != t) { row["mid_offset_x_internal"] = m.X; row["mid_offset_y_internal"] = m.Y; }
            if (b != t) { row["bottom_offset_x_internal"] = b.X; row["bottom_offset_y_internal"] = b.Y; }
        }
        if ((int)pad.Internal_GetState_Mode() != 2)
            return;
        var raw = (RT_PCB.IPCB_Pad2)pad;
        var layers = new JsonArray();
        for (var id = mid1; id <= mid30; id++)
        {
            var layer = new Basic.TV7_Layer { ID = unchecked((uint)id) };
            var o = Offset(id);
            layers.Add(new JsonObject
            {
                ["layer_name"] = ((PCB.TV6_Layer)id).ToString(),
                ["x_internal"] = raw.GetState_XStackSizeOnLayer(layer),
                ["y_internal"] = raw.GetState_YStackSizeOnLayer(layer),
                ["shape_name"] = ((PCB.TShape)(int)raw.GetState_StackShapeOnLayer(layer)).ToString(),
                ["offset_x_internal"] = o.X,
                ["offset_y_internal"] = o.Y
            });
        }
        row["stack_layers"] = layers;
    }

    private static JsonObject CodecVia(PCB.IPCB_Via via) => new()
    {
        ["kind"] = "via",
        ["x_internal"] = via.GetState_XLocation(),
        ["y_internal"] = via.GetState_YLocation(),
        ["size_internal"] = via.GetState_Size(),
        ["hole_size_internal"] = via.GetState_HoleSize(),
        ["mode"] = (int)via.Internal_GetState_Mode(),
        ["low_layer_id"] = unchecked((int)(PCB.IPCB_ViaHelper.GetState_LowLayer(via)?.GetID() ?? 0)),
        ["high_layer_id"] = unchecked((int)(PCB.IPCB_ViaHelper.GetState_HighLayer(via)?.GetID() ?? 0)),
        ["hole_positive_tolerance_internal"] = via.GetState_HolePositiveTolerance(),
        ["hole_negative_tolerance_internal"] = via.GetState_HoleNegativeTolerance(),
        ["solder_mask_expansion_from_hole_edge"] = via.GetState_SolderMaskExpansionFromHoleEdge()
    };

    private static JsonObject CodecTrack(PCB.IPCB_Track track) => new()
    {
        ["kind"] = "track",
        ["x1_internal"] = track.GetState_X1(),
        ["y1_internal"] = track.GetState_Y1(),
        ["x2_internal"] = track.GetState_X2(),
        ["y2_internal"] = track.GetState_Y2(),
        ["width_internal"] = track.GetState_Width()
    };

    private static JsonObject CodecArc(PCB.IPCB_Arc arc) => new()
    {
        ["kind"] = "arc",
        ["center_x_internal"] = arc.GetState_CenterX(),
        ["center_y_internal"] = arc.GetState_CenterY(),
        ["radius_internal"] = arc.GetState_Radius(),
        ["width_internal"] = arc.GetState_LineWidth(),
        ["start_angle_deg"] = AsDouble(arc.GetState_StartAngle()),
        ["end_angle_deg"] = AsDouble(arc.GetState_EndAngle())
    };

    private static JsonObject CodecText(PCB.IPCB_Text text)
    {
        var rectangle = (PCB.IPCB_RectangularPrimitive)text;
        return new JsonObject
        {
            ["kind"] = "text",
            ["text"] = text.GetState_Text(),
            ["underlying"] = text.GetState_UnderlyingString(),
            ["x_internal"] = rectangle.GetState_XLocation(),
            ["y_internal"] = rectangle.GetState_YLocation(),
            ["rotation_deg"] = AsDouble(rectangle.GetState_Rotation()),
            ["size_internal"] = text.GetState_Size(),
            ["width_internal"] = text.GetState_Width(),
            ["font_name"] = text.GetState_FontName(),
            ["font_id"] = text.GetState_FontID(),
            ["bold"] = text.GetState_Bold(),
            ["italic"] = text.GetState_Italic(),
            ["mirror"] = text.GetState_Mirror(),
            ["multiline"] = text.GetState_Multiline(),
            ["use_ttf"] = text.GetState_UseTTFonts(),
            ["inverted"] = text.GetState_Inverted(),
            ["inverted_border_internal"] = text.GetState_InvertedTTTextBorder(),
            ["charset"] = text.GetState_CharSet(),
            ["ttf_text_width_internal"] = text.GetState_TTFTextWidth(),
            ["ttf_text_height_internal"] = text.GetState_TTFTextHeight(),
            ["inverted_rect_width_internal"] = text.GetState_InvRectWidth(),
            ["inverted_rect_height_internal"] = text.GetState_InvRectHeight(),
            ["use_inverted_rectangle"] = text.GetState_UseInvertedRectangle(),
            ["ttf_offset_internal"] = text.GetState_TTFOffsetFromInvertedRect(),
            ["word_wrap"] = text.GetState_WordWrap(),
            ["multiline_width_internal"] = text.GetState_MultilineTextWidth(),
            ["multiline_height_internal"] = text.GetState_MultilineTextHeight()
        };
    }

    private static JsonObject CodecFill(PCB.IPCB_Fill fill)
    {
        var rectangle = (PCB.IPCB_RectangularPrimitive)fill;
        var x1 = rectangle.GetState_X1Location();
        var y1 = rectangle.GetState_Y1Location();
        var x2 = rectangle.GetState_X2Location();
        var y2 = rectangle.GetState_Y2Location();
        return new JsonObject
        {
            ["kind"] = "fill",
            ["location_x_internal"] = (int)(((long)x1 + x2) / 2),
            ["location_y_internal"] = (int)(((long)y1 + y2) / 2),
            ["width_internal"] = fill.GetState_Width(),
            ["length_internal"] = fill.GetState_Length(),
            ["rotation_deg"] = AsDouble(rectangle.GetState_Rotation())
        };
    }

    private static JsonObject CodecRegion(PCB.IPCB_Region region)
    {
        JsonArray Contour(PCB.IPCB_Contour contour)
        {
            var points = new JsonArray();
            var count = contour.GetState_Count();
            for (var index = 0; index < count; index++)
                points.Add(new JsonObject { ["x_internal"] = contour.GetState_PointX(index), ["y_internal"] = contour.GetState_PointY(index) });
            return points;
        }
        var main = PCB.IPCB_RegionHelper.GetMainContour(region) ?? throw new ApiException(422, "PCBLIB_REGION_CONTOUR_UNAVAILABLE", region.GetState_Name());
        var holes = new JsonArray();
        var holeCount = region.GetHoleCount();
        for (var index = 0; index < holeCount; index++)
            holes.Add(new JsonObject { ["points"] = Contour(PCB.IPCB_RegionHelper.GetHole(region, index)) });
        return new JsonObject
        {
            ["kind"] = "region",
            ["name"] = region.GetState_Name() ?? "",
            ["region_kind"] = (int)region.Internal_GetState_Kind(),
            ["main_contour"] = new JsonObject { ["points"] = Contour(main) },
            ["holes"] = holes
        };
    }

    private static JsonObject CodecBody(PCB.IPCB_ComponentBody body) => new()
    {
        ["kind"] = "component-body",
        ["standoff_height_internal"] = body.GetStandoffHeight(),
        ["overall_height_internal"] = body.GetOverallHeight(),
        ["projection"] = (int)body.Internal_GetBodyProjection(),
        ["color_3d"] = body.GetBodyColor3D(),
        ["opacity_3d"] = AsDouble(body.GetBodyOpacity3D()),
        ["override_color"] = body.GetOverrideColor(),
        ["unique_name"] = body.UniqueName()
    };

    private static double AsDouble(object value) => Convert.ToDouble(value, CultureInfo.InvariantCulture);
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
}
