using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Deterministic review state derived from Altium's compiled project model.</summary>
internal static class ProjectSnapshotActions
{
    internal static object Snapshot(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.snapshot params", "project_path", "compile", "artifact_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        var compile = JsonFields.Bool(parameters, "compile", true);
        if (compile)
        {
            // Same guarded route as schematic.topology.inspect: the project's sheets are leased before compile opens
            // them, and compile-transient edits (clock special strings) are verified against the saved bytes and
            // cleared. A bare DM_Compile left those sheets unleased (UNEXPECTED_DOCUMENT_OPENED) and could leave a
            // freshly opened sheet modified (UNEXPECTED_MODIFIED_DOCUMENT).
            // This loads and declares every sheet of the project (each path must be inside the allowed roots), and
            // violation_count in a PROJECT_COMPILE_FAILED refusal is the guarded compile's own count.
            var compiled = JsonSerializer.SerializeToElement(WorkspaceActions.Compile(client,
                JsonSerializer.SerializeToElement(new
                {
                    project_path = project.DM_ProjectFullPath(),
                    load_mode = "loaded"
                }, JsonOptions.Default),
                includeDiagnostics: false), JsonOptions.Default);
            if (!compiled.GetProperty("success").GetBoolean())
                throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project compilation failed before snapshot.", new
                {
                    violation_count = compiled.GetProperty("violation_count").GetInt32()
                });
        }
        return SnapshotCore(client, parameters, project, compile);
    }

    /// <summary>Project snapshot over a caller-owned, already compiled native project. Never compiles or resolves the project again.</summary>
    internal static object SnapshotCompiled(IClient client, EDP.IProject project)
    {
        var parameters = JsonSerializer.SerializeToElement(new
        {
            project_path = project.DM_ProjectFullPath()
        }, JsonOptions.Default);
        return SnapshotCore(client, parameters, project, true);
    }

    private static object SnapshotCore(IClient client, JsonElement parameters, EDP.IProject project, bool compiled)
    {
        var documents = new List<object>();
        var logicalDocuments = new List<IDocument>();
        var schematicPaths = new List<string>();
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(project, index);
            if (document is null)
                continue;
            var path = document.DM_FullPath();
            logicalDocuments.Add(document);
            if (path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                schematicPaths.Add(path);
            documents.Add(new
            {
                path,
                kind = document.DM_DocumentKind(),
                sha256 = File.Exists(path) ? HashFile(path) : null,
                physical_document = document.DM_IsPhysicalDocument(),
                virtual_document = document.DM_IsVirtualDocument(),
                primary_implementation = document.DM_IsPrimaryImplementationDocument(),
                component_count = document.DM_ComponentCount(),
                net_count = document.DM_NetCount(),
                port_count = document.DM_PortCount(),
                harness_connector_count = document.DM_HarnessConnectorCount(),
                harness_net_count = document.DM_HarnessNetCount()
            });
        }
        var projectRequest = JsonSerializer.SerializeToElement(new
        {
            project_path = project.DM_ProjectFullPath()
        }, JsonOptions.Default);
        var connectivity = ConnectivityActions.BuildCompiledSchematic(project);
        var variants = WorkspaceActions.InspectVariants(projectRequest);
        var harnesses = WorkspaceActions.BuildHarnessInspection(project, logicalDocuments);
        var connectivityElement = JsonSerializer.SerializeToElement(connectivity, JsonOptions.Default);
        var harnessElement = JsonSerializer.SerializeToElement(harnesses, JsonOptions.Default);
        var schematicTopology = SchematicTopologyActions.Build(client, project, schematicPaths, harnessElement, connectivityElement);
        var projectParameters = ProjectParameterActions.Inspect(projectRequest);
        var messagePanel = AltiumMessageCapture.Capture();
        var orderedDocuments = documents.OrderBy(value => JsonSerializer.Serialize(value, JsonOptions.Default), StringComparer.Ordinal).ToArray();
        var semanticState = new
        {
            project_path = project.DM_ProjectFullPath(),
            project_sha256 = HashFile(project.DM_ProjectFullPath()),
            documents = orderedDocuments,
            schematic_connectivity = connectivity,
            schematic_topology = schematicTopology,
            variants,
            harnesses,
            project_parameters = projectParameters
        };
        var state = new
        {
            schema = "org.etch.project-snapshot",
            version = "1.2.0",
            semanticState.project_path,
            semanticState.project_sha256,
            compiled,
            needs_compile = project.DM_NeedsCompile(),
            violation_count = project.DM_ViolationCount(),
            semanticState.documents,
            semanticState.schematic_connectivity,
            semanticState.schematic_topology,
            semanticState.variants,
            semanticState.harnesses,
            semanticState.project_parameters,
            messages = new
            {
                messagePanel.TotalCount,
                messagePanel.MaxErrorLevel,
                messagePanel.Messages
            },
            authority = "AD26 compiled EDP project/connectivity plus typed source bus/harness topology, project, variant and Messages readback"
        };
        var semanticHash = HashJson(JsonSerializer.SerializeToElement(semanticState, JsonOptions.Default));
        return InspectionArtifacts.Complete(parameters, new
        {
            state,
            semantic_hash = semanticHash
        });
    }

    internal static object Diff(JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.semantic_diff params", "before_path", "after_path", "artifact_path");
        var beforePath = SnapshotPath(parameters, "before_path");
        var afterPath = SnapshotPath(parameters, "after_path");
        using var beforeDocument = JsonDocument.Parse(File.ReadAllBytes(beforePath));
        using var afterDocument = JsonDocument.Parse(File.ReadAllBytes(afterPath));
        var before = State(beforeDocument.RootElement);
        var after = State(afterDocument.RootElement);
        RequireSchema(before);
        RequireSchema(after);
        var beforeDocs = Documents(before);
        var afterDocs = Documents(after);
        var documentChanges = Keys(beforeDocs, afterDocs).Select(path => new { path, before_sha256 = beforeDocs.GetValueOrDefault(path), after_sha256 = afterDocs.GetValueOrDefault(path) }).Where(value => value.before_sha256 != value.after_sha256).ToArray();
        var beforeNets = Nets(before);
        var afterNets = Nets(after);
        var netChanges = new List<object>();
        foreach (var name in beforeNets.Keys.Union(afterNets.Keys, StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal))
        {
            beforeNets.TryGetValue(name, out var oldNet);
            afterNets.TryGetValue(name, out var newNet);
            if (oldNet.ValueKind == JsonValueKind.Undefined)
            {
                netChanges.Add(new
                {
                    name,
                    change = "added",
                    before = (object?)null,
                    after = NetSummary(newNet)
                });
                continue;
            }
            if (newNet.ValueKind == JsonValueKind.Undefined)
            {
                netChanges.Add(new
                {
                    name,
                    change = "removed",
                    before = NetSummary(oldNet),
                    after = (object?)null
                });
                continue;
            }
            var oldPins = Pins(oldNet);
            var newPins = Pins(newNet);
            var added = newPins.Except(oldPins, StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            var removed = oldPins.Except(newPins, StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            var oldHarness = Text(oldNet, "harness_type");
            var newHarness = Text(newNet, "harness_type");
            if (added.Length > 0 || removed.Length > 0 || oldHarness != newHarness)
                netChanges.Add(new
                {
                    name,
                    change = "modified",
                    added_pins = added,
                    removed_pins = removed,
                    before_harness_type = oldHarness,
                    after_harness_type = newHarness
                });
        }
        var topologyDiff = SchematicTopologyActions.Diff(before.GetProperty("schematic_topology"), after.GetProperty("schematic_topology"));
        var topology = JsonSerializer.SerializeToElement(topologyDiff, JsonOptions.Default);
        var topologyChanged = topology.GetProperty("changed").GetBoolean();
        var result = new
        {
            schema = "org.etch.project-semantic-diff",
            version = "1.1.0",
            before_path = beforePath,
            after_path = afterPath,
            changed = documentChanges.Length > 0 || netChanges.Count > 0 || topologyChanged,
            document_changes = documentChanges,
            net_changes = netChanges,
            topology_changes = topologyDiff,
            summary = new
            {
                changed_documents = documentChanges.Length,
                added_nets = netChanges.Count(v => JsonSerializer.Serialize(v).Contains("\"change\":\"added\"", StringComparison.Ordinal)),
                removed_nets = netChanges.Count(v => JsonSerializer.Serialize(v).Contains("\"change\":\"removed\"", StringComparison.Ordinal)),
                modified_nets = netChanges.Count(v => JsonSerializer.Serialize(v).Contains("\"change\":\"modified\"", StringComparison.Ordinal)),
                topology_changes = topology.GetProperty("change_count").GetInt32()
            },
            authority = "semantic comparison of AD26 compiled project state and native source bus-entry/harness topology; source changes and compiled-net impact remain independently reviewable"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal static object CompileIncremental(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.compile_incremental params", "project_path", "previous_snapshot_path", "verify_full", "artifact_path");
        var previousPath = SnapshotPath(parameters, "previous_snapshot_path");
        using var previousDocument = JsonDocument.Parse(File.ReadAllBytes(previousPath));
        var previous = State(previousDocument.RootElement);
        RequireSchema(previous);
        var prior = SourceDocuments(previous);
        var project = WorkspaceActions.ResolveProject(parameters);
        var changed = new List<string>();
        var logical = new List<IDocument>();
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(project, index);
            if (document is null || document.DM_IsVirtualDocument())
                continue;
            logical.Add(document);
            var path = document.DM_FullPath();
            var current = File.Exists(path) ? HashFile(path) : null;
            if (!prior.TryGetValue(path, out var old) || old != current)
                changed.Add(path);
        }
        var removed = prior.Keys.Except(logical.Select(value => value.DM_FullPath()), StringComparer.OrdinalIgnoreCase).ToArray();
        // Declare the project and its logical documents: compile and the snapshot below load sheets, and lifecycle
        // reconciliation must close those action-owned opens instead of reporting UNEXPECTED_DOCUMENT_OPENED.
        AutomationModule.LeaseDocumentPaths(logical.Select(value => value.DM_FullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Append(project.DM_ProjectFullPath())
            .ToArray());
        // A freshly resolved (hidden) project has unloaded sheets and no compiled state from this session: neither a
        // skip nor a document-local compile can reuse it (COMPILE-EXPLAIN-DIVERGE gave a vacuous incremental graph).
        var sourcesNotLoaded = logical.Any(value => value.DM_DocumentKind().Equals("SCH", StringComparison.OrdinalIgnoreCase) && !value.DM_DocumentIsLoaded());
        var mode = "skipped";
        var succeeded = true;
        if (changed.Count > 0 || removed.Length > 0 || sourcesNotLoaded || project.DM_NeedsCompile())
        {
            if (removed.Length > 0 || changed.Count == 0 || sourcesNotLoaded)
            {
                succeeded = GuardedFullCompile(client, project);
                mode = removed.Length > 0 ? "full-native-structural-change" : sourcesNotLoaded ? "full-native-sources-not-loaded" : "full-native-project-state-change";
            }
            else
            {
                var nativeProject = (RT_Workspace.IProject)(object)project;
                foreach (var path in changed)
                {
                    var document = logical.Single(value => string.Equals(value.DM_FullPath(), path, StringComparison.OrdinalIgnoreCase));
                    if (!nativeProject.DM_CompileProjectOrDocument((RT_Workspace.IDocument)(object)document))
                    {
                        succeeded = false;
                        break;
                    }
                }
                mode = "native-document-incremental";
            }
        }
        if (!succeeded)
            throw new ApiException(422, "PROJECT_INCREMENTAL_COMPILE_FAILED", "Altium's native document compile failed.", new
            {
                changed,
                removed
            });
        var request = JsonSerializer.SerializeToElement(new
        {
            project_path = project.DM_ProjectFullPath(),
            compile = false
        }, JsonOptions.Default);
        var incremental = JsonSerializer.SerializeToElement(Snapshot(client, request), JsonOptions.Default);
        var incrementalHash = incremental.GetProperty("semantic_hash").GetString();
        string? fullHash = null;
        bool? equivalent = null;
        if (JsonFields.Bool(parameters, "verify_full", true))
        {
            if (!GuardedFullCompile(client, project))
                throw new ApiException(422, "PROJECT_FULL_COMPILE_FAILED", "Full verification compile failed.");
            var full = JsonSerializer.SerializeToElement(Snapshot(client, request), JsonOptions.Default);
            fullHash = full.GetProperty("semantic_hash").GetString();
            equivalent = incrementalHash == fullHash;
            if (equivalent != true)
                throw new ApiException(422, "INCREMENTAL_COMPILE_DIVERGED", "Native incremental and full compile snapshots differ.", new
                {
                    incremental_hash = incrementalHash,
                    full_hash = fullHash,
                    mode,
                    changed,
                    removed
                });
        }
        return InspectionArtifacts.Complete(parameters, new
        {
            status = "succeeded",
            project_path = project.DM_ProjectFullPath(),
            mode,
            changed_documents = changed.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            removed_documents = removed,
            incremental_semantic_hash = incrementalHash,
            full_semantic_hash = fullHash,
            full_equivalent = equivalent,
            authority = "AD26 IProject.DM_CompileProjectOrDocument with optional full DM_Compile semantic-equivalence proof"
        });
    }

    /// <summary>Full compile through the guarded project.compile route (sheets leased and loaded, compile-transient
    /// edits verified and cleared), never a bare DM_Compile on a hidden project.</summary>
    private static bool GuardedFullCompile(IClient client, EDP.IProject project)
    {
        var compiled = JsonSerializer.SerializeToElement(WorkspaceActions.Compile(client,
            JsonSerializer.SerializeToElement(new
            {
                project_path = project.DM_ProjectFullPath(),
                load_mode = "loaded"
            }, JsonOptions.Default),
            includeDiagnostics: false), JsonOptions.Default);
        return compiled.GetProperty("success").GetBoolean();
    }

    private static JsonElement State(JsonElement root) => root.TryGetProperty("state", out var state) ? state : root;
    private static void RequireSchema(JsonElement state)
    {
        // 1.2.0 adds harness_documents to the harness block; 1.1.0 snapshots stay readable.
        if (Text(state, "schema") != "org.etch.project-snapshot" || Text(state, "version") is not ("1.1.0" or "1.2.0"))
            throw new ApiException(400, "PROJECT_SNAPSHOT_SCHEMA_INVALID", "Expected org.etch.project-snapshot 1.1.0 or 1.2.0 with native schematic_topology.");
    }
    private static Dictionary<string, string?> Documents(JsonElement state) => state.GetProperty("documents").EnumerateArray().ToDictionary(value => Text(value, "path")!, value => Text(value, "sha256"), StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string?> SourceDocuments(JsonElement state) => state.GetProperty("documents").EnumerateArray().Where(value => !Bool(value, "virtual_document") && !(Text(value, "path") ?? "").EndsWith(".VirtualBOM", StringComparison.OrdinalIgnoreCase)).ToDictionary(value => Text(value, "path")!, value => Text(value, "sha256"), StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, JsonElement> Nets(JsonElement state) => state.GetProperty("schematic_connectivity").GetProperty("nets").EnumerateArray().ToDictionary(value => Text(value, "full_name") ?? Text(value, "name")!, value => value.Clone(), StringComparer.Ordinal);
    private static HashSet<string> Pins(JsonElement net) => net.GetProperty("pins").EnumerateArray().Select(value => $"{Text(value, "designator")}.{Text(value, "pin")}|{Text(value, "pin_name")}|{Text(value, "sheet")}|harness={Bool(value, "inferred_from_harness")}").ToHashSet(StringComparer.Ordinal);
    private static object NetSummary(JsonElement net) => new { name = Text(net, "name"), full_name = Text(net, "full_name"), harness_type = Text(net, "harness_type"), pins = Pins(net).OrderBy(value => value, StringComparer.Ordinal).ToArray() };
    private static IEnumerable<string> Keys(Dictionary<string, string?> a, Dictionary<string, string?> b) => a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase);
    private static string? Text(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null; private static bool Bool(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind is JsonValueKind.True or JsonValueKind.False && field.GetBoolean();
    private static string SnapshotPath(JsonElement value, string name)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Text(value, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name));
        if (!File.Exists(path) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PROJECT_SNAPSHOT_NOT_FOUND", path);
        return path;
    }
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private static string HashJson(JsonElement value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions.Default)))).ToLowerInvariant();
}
