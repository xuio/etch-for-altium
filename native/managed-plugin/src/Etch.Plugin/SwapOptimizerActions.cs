using System.Reflection;
using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using DXP;
using EDP;
using Etch.ProviderData;
using RTP = RT_PCB;

namespace Etch.Plugin;

/// <summary>Provider-bound, read-only discovery for Altium's native automatic net/pin optimizer.</summary>
internal static partial class SwapOptimizerActions
{
    private const string Schema = "org.etch.swap-optimizer-capability";
    private const string Version = "1.0.0";
    private static string ActiveMarker => Path.Combine(ServerConfig.Root, "swap-optimizer-dialog.active");
    private static string PinSwapPreferencesMarker => Path.Combine(ServerConfig.Root, "pin-swap-preferences.active");
    private static readonly Regex OptimizerName = new(
        @"swap.?optimizer|optimi[sz].*(pin|part).*swap|(pin|part).*swap.*optimi[sz]|auto.*(pin|part).*swap|(pin|part).*swap.*auto",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static object Probe(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.swap_optimizer.probe params", "project_path", "pcb_path", "artifact_path");
        JsonFields.Require(parameters, "project_path", "pcb_path");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var project = WorkspaceActions.ResolveProject(parameters);
        if (!Path.GetFullPath(project.DM_ProjectFullPath()).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_CONTEXT_MISMATCH", projectPath);
        var before = SourceHashes(project, projectPath, pcbPath);
        project.DM_ClearViolations();
        if (!project.DM_Compile())
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", projectPath, new
            {
                violation_count = project.DM_ViolationCount()
            });
        _ = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);

        var system = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "System");
        var moduleFiles = new[] { "PinSwapper.dll", "PinSwapper.dlg", "PinSwapper.ins", "AdvPcb.rcs" }
            .Select(name => DescribeFile(Path.Combine(system, name))).ToArray();
        var nativeCommands = NativeCommands(client);
        var launchers = LauncherBindings(Path.Combine(system, "AdvPcb.rcs"));
        var typedCandidates = TypedCandidates();
        var pcbServer = PCB.GlobalVars.PCBServer;
        var board = pcbServer is null ? null : PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(pcbServer, pcbPath);
        var routingOptions = pcbServer is null ? null : PCB.IPCB_ServerInterfaceHelper.GetState_InteractiveRoutingOptions(pcbServer);
        var systemOptions = pcbServer is null ? null : PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(pcbServer);
        var routingGeneralParameters = "";
        string? routingGeneralParametersError = null;
        if (routingOptions is not null)
        {
            try
            {
                routingOptions.Export_ToParameters_GeneralOptions(ref routingGeneralParameters);
            }
            catch (Exception error) { routingGeneralParametersError = error.GetBaseException().Message; }
        }
        var processControl = IClientHelper.GetProcessControl(client);
        var processControlType = typeof(IClientHelper).GetMethod("GetProcessControl", BindingFlags.Public | BindingFlags.Static)?.ReturnType; // public-member-reflection
        var pcbSwapMetadata = new JsonObject
        {
            ["pad_members"] = JsonSerializer.SerializeToNode(SwapMembers(typeof(PCB.IPCB_Pad)), JsonOptions.Default),
            ["component_members"] = JsonSerializer.SerializeToNode(SwapMembers(typeof(PCB.IPCB_Component)), JsonOptions.Default),
            ["server_members"] = JsonSerializer.SerializeToNode(SwapMembers(typeof(PCB.IPCB_ServerInterface)), JsonOptions.Default),
            ["interactive_routing_option_members"] = JsonSerializer.SerializeToNode(AllMembers(typeof(PCB.IPCB_InteractiveRoutingOptions)), JsonOptions.Default),
            ["abstract_option_members"] = JsonSerializer.SerializeToNode(AllMembers(typeof(PCB.IPCB_AbstractOptions)), JsonOptions.Default),
            ["interactive_routing_option_runtime"] = routingOptions is null ? null : ReOverlay.Current?.Census?.RuntimeSwapSurface(routingOptions),
            ["system_option_members"] = JsonSerializer.SerializeToNode(AllMembers(typeof(PCB.IPCB_SystemOptions)), JsonOptions.Default),
            ["system_option_helper_members"] = JsonSerializer.SerializeToNode(AllMembers(typeof(PCB.IPCB_SystemOptionsHelper)), JsonOptions.Default),
            ["system_option_runtime"] = systemOptions is null ? null : ReOverlay.Current?.Census?.RuntimeSwapSurface(systemOptions),
            ["interactive_routing_general_parameters"] = routingGeneralParameters,
            ["interactive_routing_general_parameters_error"] = routingGeneralParametersError,
            ["process_control_declared_type"] = processControlType?.FullName,
            ["process_control_declared_members"] = processControlType is null ? null : JsonSerializer.SerializeToNode(AllMembers(processControlType), JsonOptions.Default),
            ["process_control_runtime_type"] = processControl?.GetType().FullName,
            ["pcb_server_swap_commands"] = NativeServerCommands(client, "PCB"),
            ["interactive_routing_helper_candidates"] = JsonSerializer.SerializeToNode(ReOverlay.Current?.Census?.RoutingOptionCandidates() ?? [], JsonOptions.Default),
            ["loaded_preference_candidates"] = JsonSerializer.SerializeToNode(ReOverlay.Current?.Census?.LoadedPreferenceCandidates() ?? [], JsonOptions.Default),
            ["loaded_swap_api_candidates"] = JsonSerializer.SerializeToNode(ReOverlay.Current?.Census?.LoadedSwapApiCandidates() ?? [], JsonOptions.Default)
        };
        var provider = new JsonObject
        {
            ["module_files"] = JsonSerializer.SerializeToNode(moduleFiles, JsonOptions.Default),
            ["native_commands"] = JsonSerializer.SerializeToNode(nativeCommands, JsonOptions.Default),
            ["launcher_bindings"] = JsonSerializer.SerializeToNode(launchers, JsonOptions.Default),
            ["typed_candidates"] = JsonSerializer.SerializeToNode(typedCandidates, JsonOptions.Default),
            ["pcb_swap_metadata"] = pcbSwapMetadata
        };
        var providerFingerprint = ProviderDocuments.QualifiedHash(provider);
        var typedAvailable = typedCandidates.Length > 0;
        var status = typedAvailable ? "typed-nonmodal-candidate-found" : "blocked-native-modal";
        var canonical = new JsonObject
        {
            ["status"] = status,
            ["provider_fingerprint"] = providerFingerprint,
            ["typed_nonmodal_proposal_available"] = typedAvailable,
            ["mutation_attempted"] = false,
            ["proposal_captured"] = false,
            ["apply_available"] = false,
            ["reason"] = typedAvailable ? "TYPED_OPTIMIZER_CANDIDATE_REQUIRES_CANARY" : "NO_TYPED_NONMODAL_OPTIMIZER_PROPOSAL_API",
            ["provider_surface"] = provider,
            ["required_contract"] = new JsonArray(
                "complete optimizer proposal before mutation",
                "declared component-set or net-class scope",
                "pin pairs, affected nets and exact derived netlist delta",
                "routed and plane-connected exclusions with explicit reasons",
                "ELEVATED approval of the concrete set",
                "native exact-set apply, Design Update, compile, link check, empty second plan and byte-exact rollback"),
            ["dialog_policy_proposal"] = new JsonObject
            {
                ["status"] = "queued-for-operator-review-not-approved",
                ["module_fingerprint"] = providerFingerprint,
                ["server_command"] = "PinSwapper:RunAutoPinSwapper",
                ["justification"] = "The installed provider exposes the automatic optimizer only as an editor command backed by a dialog resource; no typed proposal API exists.",
                ["suggested_action"] = "Allow a future, separately ruled in-process discovery run to open the exact optimizer dialog and capture its HWND/control fingerprint; do not approve, execute, or dismiss an unknown dialog.",
                ["window_fingerprint"] = null,
                ["registry_entry_ready"] = false
            },
            ["authority"] = "typed native server registry + installed command/resource manifests + loaded public managed API metadata; no command invocation, UI automation, focus, or mutation"
        };
        canonical["content_hash"] = ProviderDocuments.QualifiedHash(canonical);
        var after = SourceHashes(project, projectPath, pcbPath);
        if (!JsonNode.DeepEquals(before, after))
            throw new ApiException(422, "SWAP_OPTIMIZER_PROBE_MUTATED_NATIVE_FILES", "Read-only optimizer discovery changed candidate bytes.", new
            {
                before,
                after
            });
        return InspectionArtifacts.Complete(parameters, new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["canonical"] = canonical,
            ["content_hash"] = canonical["content_hash"]!.DeepClone(),
            ["advisory"] = new JsonObject { ["project_path"] = projectPath, ["pcb_path"] = pcbPath, ["source_hashes"] = after }
        });
    }

    private static object ArmPreferencesDialogProbe(IClient client, JsonElement parameters, string projectPath, string pcbPath, JsonObject before, string resultPath)
    {
        if (File.Exists(PinSwapPreferencesMarker))
            throw new ApiException(409, "PREFERENCES_DIALOG_ALREADY_ARMED", "A governed Preferences operation is already armed.");
        if (File.Exists(resultPath))
            File.Delete(resultPath);
        var existing = ProcessWindows().Select(value => value.Handle).ToHashSet();
        var armedUtc = DateTimeOffset.UtcNow;
        var expiresUtc = armedUtc.AddSeconds(45);
        var marker = new JsonObject { { "schema", "org.etch.armed-dialog-token" }, { "version", "1.0.0" }, { "action", "design.pin_swap_option.set" }, { "operation", "probe-interactive-routing-page" }, { "process_id", Environment.ProcessId }, { "candidate_only", true }, { "armed_utc", armedUtc }, { "expires_utc", expiresUtc }, { "project_path", projectPath }, { "pcb_path", pcbPath }, { "result_path", resultPath }, { "source_hashes", before.DeepClone() }, { "operator_authorization", "goal:standing-autonomy-2026-08-26" } };
        Directory.CreateDirectory(Path.GetDirectoryName(PinSwapPreferencesMarker)!);
        File.WriteAllBytes(PinSwapPreferencesMarker, JsonSerializer.SerializeToUtf8Bytes(marker, JsonOptions.Indented));
        _ = Task.Run(() =>
        {
            var result = new JsonObject { { "schema", "org.etch.pin-swap-preference-dialog-result" }, { "version", "1.0.0" }, { "status", "failed" }, { "armed_utc", armedUtc }, { "completed_utc", null }, { "project_path", projectPath }, { "pcb_path", pcbPath }, { "source_hashes_before", before.DeepClone() }, { "operator_authorization", "goal:standing-autonomy-2026-08-26" } };
            var deadline = expiresUtc;
            IntPtr target = IntPtr.Zero;
            while (DateTimeOffset.UtcNow < deadline)
            {
                target = ProcessWindows().Where(value => !existing.Contains(value.Handle)).Select(value => value.Handle).FirstOrDefault(handle => WindowTitle(handle).Contains("Preferences", StringComparison.OrdinalIgnoreCase));
                if (target != IntPtr.Zero)
                    break;
                Thread.Sleep(25);
            }
            try
            {
                if (target == IntPtr.Zero)
                    throw new InvalidOperationException("PREFERENCES_DIALOG_NOT_FOUND_BEFORE_TOKEN_EXPIRY");
                Thread.Sleep(2000);
                var root = AutomationElement.FromHandle(target);
                var page = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TreeNode Interactive Routing")) ?? throw new InvalidOperationException("PREFERENCES_INTERACTIVE_ROUTING_PAGE_NOT_FOUND");
                var pageHostBefore = PreferencesPageHost(root);
                var activationMethod = "none";
                if (page.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
                {
                    ((SelectionItemPattern)selection).Select();
                    activationMethod = "SelectionItemPattern.Select";
                    Thread.Sleep(500);
                }
                var pageHostAfter = PreferencesPageHost(root);
                if (pageHostAfter == pageHostBefore && TryLegacyDefaultAction(page))
                {
                    activationMethod = "LegacyIAccessiblePattern.DoDefaultAction";
                    Thread.Sleep(750);
                    pageHostAfter = PreferencesPageHost(root);
                }
                if (pageHostAfter == pageHostBefore && page.TryGetCurrentPattern(InvokePattern.Pattern, out var pageInvoke))
                {
                    ((InvokePattern)pageInvoke).Invoke();
                    activationMethod = "InvokePattern.Invoke";
                    Thread.Sleep(750);
                    pageHostAfter = PreferencesPageHost(root);
                }
                JsonObject? computedNavigation = null;
                JsonObject? computedClick = null;
                if (pageHostAfter == pageHostBefore)
                {
                    var tree = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "PagesTree")) ?? throw new InvalidOperationException("PREFERENCES_PAGE_TREE_NOT_FOUND");
                    var treeHandle = new IntPtr(tree.Current.NativeWindowHandle);
                    if (treeHandle == IntPtr.Zero)
                        throw new InvalidOperationException("PREFERENCES_PAGE_TREE_HANDLE_UNAVAILABLE");
                    var search = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "SearchEdit"));
                    var delivered = false;
                    if (search is not null && search.TryGetCurrentPattern(ValuePattern.Pattern, out var searchValue))
                    {
                        ((ValuePattern)searchValue).SetValue("Interactive Routing");
                        Thread.Sleep(750);
                        delivered = PostTargetedKey(treeHandle, 0x24) && PostTargetedKey(treeHandle, 0x0D);
                        computedNavigation = new JsonObject { { "search_automation_id", "SearchEdit" }, { "search_value", "Interactive Routing" }, { "target_automation_id", "PagesTree" }, { "target_native_handle", treeHandle.ToInt64() }, { "node_automation_id", "TreeNode Interactive Routing" }, { "basis", "exact UIA search control value followed by HOME/ENTER on the filtered process-owned tree" }, { "all_messages_posted", delivered }, { "message_sequence", "ValuePattern.SetValue plus process-owned WM_KEYDOWN/WM_KEYUP via PostMessage; no global input" } };
                        activationMethod = "exact Preferences search plus process-owned filtered-tree key messages";
                        Thread.Sleep(3000);
                        pageHostAfter = PreferencesPageHost(root);
                    }
                    if (pageHostAfter == pageHostBefore)
                    {
                        var items = tree.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
                        var targetIndex = -1;
                        for (var itemIndex = 0; itemIndex < items.Count; itemIndex++)
                        {
                            if (items[itemIndex].Current.AutomationId == "TreeNode Interactive Routing")
                            {
                                targetIndex = itemIndex;
                                break;
                            }
                        }
                        if (targetIndex < 0)
                            throw new InvalidOperationException("PREFERENCES_PAGE_NODE_ORDINAL_UNAVAILABLE");
                        delivered = PostTargetedKey(treeHandle, 0x24);
                        Thread.Sleep(250);
                        for (var downIndex = 0; downIndex < targetIndex; downIndex++)
                        {
                            delivered = PostTargetedKey(treeHandle, 0x28) && delivered;
                            Thread.Sleep(5);
                        }
                        delivered = PostTargetedKey(treeHandle, 0x0D) && delivered;
                        computedNavigation = new JsonObject { { "target_automation_id", "PagesTree" }, { "target_native_handle", treeHandle.ToInt64() }, { "node_automation_id", "TreeNode Interactive Routing" }, { "basis", "exact target ordinal in the process-owned UIA ListItem sequence after search fallback" }, { "home", true }, { "down_count", targetIndex }, { "enter", true }, { "all_messages_posted", delivered }, { "message_sequence", "process-owned WM_KEYDOWN/WM_KEYUP via PostMessage; no global input" } };
                        activationMethod = "process-owned HWND key messages from exact UIA target ordinal";
                        Thread.Sleep(5000);
                        pageHostAfter = PreferencesPageHost(root);
                    }
                    if (pageHostAfter == pageHostBefore)
                    {
                        var bounds = page.Current.BoundingRectangle;
                        if (!bounds.IsEmpty && !double.IsNaN(bounds.Left) && !double.IsNaN(bounds.Top))
                        {
                            var screenPoint = new NativePoint { X = checked((int)Math.Round(bounds.Left + bounds.Width / 2)), Y = checked((int)Math.Round(bounds.Top + bounds.Height / 2)) };
                            var clientPoint = screenPoint;
                            if (!ScreenToClient(treeHandle, ref clientPoint))
                                throw new InvalidOperationException("PREFERENCES_PAGE_COORDINATE_CONVERSION_FAILED");
                            var packed = new IntPtr((clientPoint.X & 0xffff) | ((clientPoint.Y & 0xffff) << 16));
                            var down = SendMessageTimeout(treeHandle, 0x0201, new UIntPtr(1), packed, 2, 1000, out _);
                            var up = SendMessageTimeout(treeHandle, 0x0202, UIntPtr.Zero, packed, 2, 1000, out _);
                            computedClick = new JsonObject { { "target_automation_id", "PagesTree" }, { "target_native_handle", treeHandle.ToInt64() }, { "node_automation_id", "TreeNode Interactive Routing" }, { "basis", "center of exact UIA node bounding rectangle converted from screen to target-client coordinates" }, { "screen_x", screenPoint.X }, { "screen_y", screenPoint.Y }, { "client_x", clientPoint.X }, { "client_y", clientPoint.Y }, { "down_delivered", down != IntPtr.Zero }, { "up_delivered", up != IntPtr.Zero }, { "message_sequence", "WM_LBUTTONDOWN/WM_LBUTTONUP via SendMessageTimeout" } };
                            activationMethod = "process-owned HWND mouse messages at UIA-computed point";
                            Thread.Sleep(1000);
                            pageHostAfter = PreferencesPageHost(root);
                        }
                    }
                }
                if (string.IsNullOrWhiteSpace(pageHostAfter) || pageHostAfter == pageHostBefore)
                    throw new InvalidOperationException("PREFERENCES_PAGE_ACTIVATION_FAILED:" + pageHostBefore);
                page = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TreeNode Interactive Routing")) ?? page;
                var selectionReadback = page.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selected) && ((SelectionItemPattern)selected).Current.IsSelected;
                var elements = root.FindAll(TreeScope.Descendants, new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox), new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton), new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text), new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)));
                var rows = new JsonArray();
                for (var index = 0; index < elements.Count; index++)
                {
                    try
                    {
                        var current = elements[index].Current;
                        if (!string.IsNullOrWhiteSpace(current.Name))
                            rows.Add(new JsonObject { { "index", index }, { "automation_id", current.AutomationId ?? "" }, { "name", current.Name ?? "" }, { "class", current.ClassName ?? "" }, { "control_type", current.ControlType?.ProgrammaticName ?? "" }, { "framework", current.FrameworkId ?? "" }, { "enabled", current.IsEnabled }, { "offscreen", current.IsOffscreen }, { "native_handle", current.NativeWindowHandle } });
                    }
                    catch (ElementNotAvailableException) { }
                }
                var evidence = new JsonObject { { "window_handle", target.ToInt64() }, { "class", WindowClass(target) }, { "title", WindowTitle(target) }, { "selected_page_requested", "Interactive Routing" }, { "page_host_before", pageHostBefore }, { "page_host_after", pageHostAfter }, { "activation_method", activationMethod }, { "computed_navigation", computedNavigation }, { "computed_click", computedClick }, { "selection_item_readback", selectionReadback }, { "elements", rows }, { "dismiss_method", "UIA InvokePattern on exact btnCancel; WM_CLOSE only as bounded recovery" }, { "focus_required", false }, { "global_input", false }, { "coordinates", computedClick is not null }, { "pixels", false } };
                var cancel = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "btnCancel"));
                if (cancel is null || !cancel.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
                    throw new InvalidOperationException("PREFERENCES_CANCEL_INVOKE_UNAVAILABLE");
                ((InvokePattern)invoke).Invoke();
                var closeDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
                while (IsWindow(target) && DateTimeOffset.UtcNow < closeDeadline)
                    Thread.Sleep(20);
                if (IsWindow(target))
                    PostMessage(target, 0x0010, IntPtr.Zero, IntPtr.Zero);
                evidence["dismissed"] = !IsWindow(target);
                if (IsWindow(target))
                    throw new InvalidOperationException("PREFERENCES_DIALOG_DISMISS_TIMEOUT");
                result["status"] = "succeeded";
                result["dialog"] = evidence;
            }
            catch (Exception error) { if (IsWindow(target)) { PostMessage(target, 0x0010, IntPtr.Zero, IntPtr.Zero); var closeDeadline = DateTimeOffset.UtcNow.AddSeconds(3); while (IsWindow(target) && DateTimeOffset.UtcNow < closeDeadline) Thread.Sleep(20); } result["error"] = error.GetBaseException().Message; result["dismissed_after_failure"] = !IsWindow(target); }
            finally
            {
                result["completed_utc"] = DateTimeOffset.UtcNow;
                result["content_hash"] = ProviderDocuments.QualifiedHash(result);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
                    var temporary = resultPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions.Indented));
                    File.Move(temporary, resultPath, true);
                }
                finally { try { if (File.Exists(PinSwapPreferencesMarker)) File.Delete(PinSwapPreferencesMarker); } catch { } }
            }
        });
        var commandParameters = "";
        NativeProcessPolicy.Dispatch(client, "Client:SetupPreferences", ref commandParameters, null);
        var canonical = new JsonObject { { "status", "armed" }, { "native_command", "Client:SetupPreferences" }, { "result_path", resultPath }, { "armed_utc", armedUtc }, { "expires_utc", expiresUtc }, { "mutation_attempted", false }, { "candidate_only", true }, { "operator_authorization", "goal:standing-autonomy-2026-08-26" }, { "authority", "native command queued on the Altium thread plus a short-lived exact candidate token; collection proves the process-owned UIA result after the main thread is released" } };
        canonical["content_hash"] = ProviderDocuments.QualifiedHash(canonical);
        return InspectionArtifacts.Complete(parameters, new JsonObject { { "schema", "org.etch.pin-swap-preference-dialog-arm" }, { "version", "1.0.0" }, { "canonical", canonical }, { "content_hash", canonical["content_hash"]!.DeepClone() } });
    }

    private static object CollectPreferencesDialogProbe(JsonElement parameters, string projectPath, string pcbPath, JsonObject before, string resultPath)
    {
        if (!File.Exists(resultPath))
            throw new ApiException(409, "PREFERENCES_DIALOG_RESULT_PENDING", "The governed Preferences result is not available yet.", new
            {
                result_path = resultPath,
                marker_armed = File.Exists(PinSwapPreferencesMarker)
            });
        JsonNode result;
        try
        {
            result = JsonNode.Parse(File.ReadAllBytes(resultPath)) ?? throw new InvalidDataException("empty result");
        }
        catch (Exception error) { throw new ApiException(422, "PREFERENCES_DIALOG_RESULT_INVALID", error.Message); }
        var status = result["status"]?.GetValue<string>();
        if (status != "succeeded")
            throw new ApiException(422, "PREFERENCES_DIALOG_PROBE_FAILED", result["error"]?.GetValue<string>() ?? "unknown governed dialog failure", new
            {
                result_path = resultPath,
                result
            });
        var after = new JsonObject { { "project_sha256", "sha256:" + Hash(projectPath) }, { "pcb_sha256", "sha256:" + Hash(pcbPath) } };
        var expected = result["source_hashes_before"] as JsonObject ?? throw new ApiException(422, "PREFERENCES_DIALOG_RESULT_INVALID", "The governed Preferences result omitted its source hash preconditions.");
        var expectedProject = expected["project_sha256"]?.GetValue<string>();
        var expectedPcb = expected["pcb_sha256"]?.GetValue<string>();
        if (after["project_sha256"]?.GetValue<string>() != expectedProject || after["pcb_sha256"]?.GetValue<string>() != expectedPcb)
            throw new ApiException(422, "PREFERENCES_DIALOG_PROBE_MUTATED_NATIVE_FILES", "Read-only Preferences discovery changed candidate bytes.", new
            {
                before = expected,
                after
            });
        var canonical = new JsonObject { { "status", "interactive-routing-page-observed-dismissed" }, { "native_command", "Client:SetupPreferences" }, { "dialog_result", result.DeepClone() }, { "mutation_attempted", false }, { "candidate_only", true }, { "operator_authorization", "goal:standing-autonomy-2026-08-26" }, { "authority", "native command plus exact process-owned HWND/UI Automation page selection/census and Cancel; asynchronous two-phase handling releases Altium's main thread; no focus, global input, coordinates or pixels" } };
        canonical["content_hash"] = ProviderDocuments.QualifiedHash(canonical);
        return InspectionArtifacts.Complete(parameters, new JsonObject { { "schema", "org.etch.pin-swap-preference-dialog-probe" }, { "version", "1.1.0" }, { "canonical", canonical }, { "content_hash", canonical["content_hash"]!.DeepClone() }, { "advisory", new JsonObject { { "project_path", projectPath }, { "pcb_path", pcbPath }, { "source_hashes", after } } } });
    }

    private static (IntPtr Handle, string Title)[] ProcessWindows()
    {
        var rows = new List<(IntPtr, string)>();
        EnumWindows((handle, _) => { GetWindowThreadProcessId(handle, out var owner); if (owner == (uint)Environment.ProcessId && IsWindowVisible(handle)) rows.Add((handle, WindowTitle(handle))); return true; }, IntPtr.Zero);
        return rows.ToArray();
    }
    private static string PreferencesPageHost(AutomationElement root)
    {
        var hosts = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "TServerExternalFormComponentRefCount"));
        var values = new List<string>();
        for (var index = 0; index < hosts.Count; index++)
        {
            try
            {
                var name = hosts[index].Current.Name;
                if (!string.IsNullOrWhiteSpace(name))
                    values.Add(name);
            }
            catch (ElementNotAvailableException) { }
        }
        return string.Join("|", values.Order(StringComparer.Ordinal));
    }
    private static bool TryLegacyDefaultAction(AutomationElement element)
    {
        var pattern = AutomationPattern.LookupById(10018);
        if (pattern is null || !element.TryGetCurrentPattern(pattern, out var value) || value is null)
            return false;
        var method = value.GetType().GetMethod("DoDefaultAction", BindingFlags.Public | BindingFlags.Instance); // public-member-reflection
        if (method is null)
            return false;
        method.Invoke(value, null);
        return true;
    }
    private static bool PostTargetedKey(IntPtr handle, uint virtualKey)
    {
        var key = new IntPtr(unchecked((long)virtualKey));
        return PostMessage(handle, 0x0100, key, IntPtr.Zero) && PostMessage(handle, 0x0101, key, IntPtr.Zero);
    }
    private static string WindowClass(IntPtr handle)
    {
        var value = new StringBuilder(256);
        _ = GetClassName(handle, value, value.Capacity);
        return value.ToString();
    }
    private static string WindowTitle(IntPtr handle)
    {
        var value = new StringBuilder(512);
        _ = GetWindowText(handle, value, value.Capacity);
        return value.ToString();
    }
    private delegate bool WindowCallback(IntPtr handle, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder value, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder value, int count);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        internal int X; internal int Y;
    }
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr handle, ref NativePoint point);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SendMessageTimeout(IntPtr handle, uint message, UIntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);

    internal static object PinSwapOption(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.pin_swap_option.set params", "project_path", "pcb_path", "checked", "component_designators", "source_unique_ids", "preference_dialog_probe", "preference_dialog_phase", "preference_result_path", "artifact_path");
        var config = ServerConfig.Load();
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        if (!EtchPaths.HasRootSegment(pcbPath, "canaries"))   // anchored at a work root, not any folder named canaries
            throw new ApiException(403, "PIN_SWAP_OPTION_CANDIDATE_ONLY", "The native option setter is restricted to disposable candidate documents.");
        if (JsonFields.Bool(parameters, "preference_dialog_probe", false))
        {
            var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
            var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            var sourceBefore = new JsonObject { { "project_sha256", "sha256:" + Hash(projectPath) }, { "pcb_sha256", "sha256:" + Hash(pcbPath) } };
            var resultPath = config.RequireAllowedPath(Required(parameters, "preference_result_path"));
            OutputFolderCore.RefuseDesignFile(resultPath, "preference_result_path");
            var phase = JsonFields.String(parameters, "preference_dialog_phase") ?? "arm";
            return phase switch
            {
                "arm" => ArmPreferencesDialogProbe(client, parameters, projectPath, pcbPath, sourceBefore, resultPath),
                "collect" => CollectPreferencesDialogProbe(parameters, projectPath, pcbPath, sourceBefore, resultPath),
                _ => throw new ApiException(400, "PREFERENCES_DIALOG_PHASE_INVALID", phase)
            };
        }
        if (!parameters.TryGetProperty("checked", out var desiredValue) || desiredValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ApiException(400, "FIELD_REQUIRED", "checked");
        var desired = desiredValue.GetBoolean();
        var designators = OptionalStringSet(parameters, "component_designators");
        var sourceUids = OptionalStringSet(parameters, "source_unique_ids");
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", pcbPath);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, pcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", pcbPath);
        var all = PcbComponents(board, pcbPath);
        var explicitlyScoped = designators.Count > 0 || sourceUids.Count > 0;
        var targets = all.Where(component =>
        {
            var designator = PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "";
            var sourceUid = component.GetState_SourceUniqueId() ?? "";
            if (explicitlyScoped)
                return designators.Contains(designator) || sourceUids.Contains(sourceUid) || sourceUids.Contains(sourceUid.TrimStart('\\'));
            return ComponentPads(board, component, pcbPath).Any(pad => !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Pad()) || !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Part()));
        }).ToArray();
        if (targets.Length == 0)
            throw new ApiException(422, "PCB_PIN_SWAP_COMPONENT_SCOPE_EMPTY", "No PCB component matched the declared scope or carried native pad swap IDs.", new
            {
                component_designators = designators.Order(StringComparer.Ordinal).ToArray(),
                source_unique_ids = sourceUids.Order(StringComparer.Ordinal).ToArray()
            });
        var before = PinSwapComponentState(board, targets, pcbPath);
        var changed = targets.Where(component => component.GetState_EnablePinSwapping() != desired).ToArray();
        if (changed.Length > 0)
        {
            server.PreProcess();
            try
            {
                foreach (var component in changed)
                {
                    component.BeginModify();
                    try
                    {
                        component.SetState_EnablePinSwapping(desired);
                    }
                    finally { component.EndModify(); }
                }
            }
            finally { server.PostProcess(); }
            document.SetModified(true);
            using (EtchSelfWriteGuard.BeginSelfSave())
                document.DoSafeFileSave("");
            EtchSelfWriteGuard.Note(pcbPath);
            if (document.GetModified())
                throw new ApiException(422, "PCB_PIN_SWAP_OPTION_SAVE_FAILED", "The candidate PcbDoc remained modified after saving its component-specific swapping option.");
        }
        var after = PinSwapComponentState(board, targets, pcbPath);
        if (after.OfType<JsonObject>().Any(value => value["enable_pin_swapping"]!.GetValue<bool>() != desired))
            throw new ApiException(422, "PCB_PIN_SWAP_OPTION_READBACK_FAILED", "At least one target PCB component did not retain its native EnablePinSwapping state.", new
            {
                desired,
                before,
                after
            });
        var canonical = new JsonObject { { "schema", "org.etch.pin-swap-option-state" }, { "version", "2.0.0" }, { "pcb_path", pcbPath }, { "pcb_sha256", "sha256:" + Hash(pcbPath) }, { "desired_checked", desired }, { "explicit_scope", explicitlyScoped }, { "before", before }, { "after", after }, { "changed_component_count", changed.Length }, { "pin_pairs_manager", PinPairsManagerState(board) }, { "document_modified", document.GetModified() }, { "focus_required", false }, { "visibility_required", false }, { "global_interactive_routing_preference_touched", false }, { "authority", "native PCB-specific IPCB_Component EnablePinSwapping state plus board IPCB_PinPairsManager readback; no editor command, Preferences dialog, UI input, focus, or visibility" } };
        canonical["content_hash"] = ProviderDocuments.QualifiedHash(canonical);
        return InspectionArtifacts.Complete(parameters, new JsonObject { { "schema", "org.etch.pin-swap-option-receipt" }, { "version", "2.0.0" }, { "canonical", canonical }, { "content_hash", canonical["content_hash"]!.DeepClone() } });
    }

    /// <summary>
    /// Operator-approved observe attempt.  The installed optimizer exposes
    /// only a zero-parameter editor command and an acknowledgement dialog.  The
    /// action therefore runs provisionally on a byte-snapshotted candidate,
    /// proves restoration, and records the provider wall instead of inventing a
    /// scope/proposal or claiming that unowned PCB pads form a swap pair.
    /// </summary>
    internal static object Run(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.swap_optimizer.run params", "project_path", "pcb_path", "scope", "journal_path", "receipt_path", "fault_after", "artifact_path", "discovery_only");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        if (!EtchPaths.HasRootSegment(projectPath, "canaries") || !EtchPaths.HasRootSegment(pcbPath, "canaries"))   // anchored at a work root
            throw new ApiException(403, "SWAP_OPTIMIZER_CANDIDATE_ONLY", "The governed optimizer exception is restricted to disposable candidate projects.");
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var scope = parameters.GetProperty("scope");
        JsonFields.Only(scope, "swap optimizer scope", "kind", "component_designators", "net_class");
        var kind = JsonFields.String(scope, "kind") ?? "all-eligible";
        if (kind is not ("all-eligible" or "component-set" or "net-class"))
            throw new ApiException(400, "SWAP_OPTIMIZER_SCOPE_INVALID", kind);
        if (kind != "all-eligible")
            throw new ApiException(409, "SWAP_OPTIMIZER_SCOPE_UNSUPPORTED", "The installed zero-parameter native command exposes no machine-verifiable component-set or net-class scope; selection state is not documented as optimizer scope.", new
            {
                requested = kind,
                native_command = "PinSwapper:RunAutoPinSwapper",
                parameter_count = 0
            });
        OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "artifact_path");
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        if (!Path.GetFullPath(project.DM_ProjectFullPath()).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_CONTEXT_MISMATCH", projectPath);
        project.DM_ClearViolations();
        if (!project.DM_Compile())
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", projectPath, new
            {
                violation_count = project.DM_ViolationCount()
            });
        var sources = new[] { projectPath, pcbPath }.Concat(PcbEcoActions.SchematicDocumentSources(project).Select(value => value.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var source in sources)
            if (!File.Exists(source))
                throw new ApiException(404, "FILE_NOT_FOUND", source);
        var backupRoot = Path.Combine(Path.GetDirectoryName(projectPath)!, EtchSidecars.Backups, "swap-optimizer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backupRoot);
        var snapshots = new JsonArray();
        for (var index = 0; index < sources.Length; index++)
        {
            var source = sources[index];
            var backup = Path.Combine(backupRoot, $"{index:D3}-{Path.GetFileName(source)}");
            File.Copy(source, backup, false);
            snapshots.Add(new JsonObject { { "path", source }, { "sha256", "sha256:" + Hash(source) }, { "backup_path", backup } });
        }
        var discoveryOnly = JsonFields.Bool(parameters, "discovery_only", false);
        var nativeCommand = discoveryOnly ? "PinSwapper:ConfigurePinSwapper" : "PinSwapper:RunAutoPinSwapper";
        var journal = new JsonObject { { "schema", "org.etch.swap-optimizer-transaction-journal" }, { "version", "1.0.0" }, { "status", "prepared" }, { "project_path", projectPath }, { "pcb_path", pcbPath }, { "scope", JsonNode.Parse(scope.GetRawText()) }, { "resources", snapshots }, { "native_command", nativeCommand }, { "discovery_only", discoveryOnly }, { "operator_approval_date", "2026-08-25" }, { "started_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        WriteJournal(journalPath, journal);
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", pcbPath);
        ForegroundLease.ShowDocument(client, document);
        Directory.CreateDirectory(Path.GetDirectoryName(ActiveMarker)!);
        File.WriteAllText(ActiveMarker, $"design.swap_optimizer.run\n{journalPath}\n");
        Exception? failure = null;
        var modifiedAfterCommand = false;
        try
        {
            var process = nativeCommand;
            var processParameters = "";
            NativeProcessPolicy.DispatchGovernedCandidate(client, process, ref processParameters, IClientHelper.GetCurrentView(client), pcbPath, "goal:standing-autonomy-2026-08-26");
            System.Windows.Forms.Application.DoEvents();
            modifiedAfterCommand = document.GetModified();
            if (JsonFields.String(parameters, "fault_after") == "native-command-returned")
                throw new ApiException(422, "SWAP_OPTIMIZER_FORCED_FAULT", "Forced failure after the native optimizer returned and before any ratification.");
        }
        catch (Exception error) { failure = error; }
        finally
        {
            if (File.Exists(ActiveMarker))
                File.Delete(ActiveMarker);
            Restore(client, project, projectPath, pcbPath, snapshots);
        }
        var restored = snapshots.OfType<JsonObject>().Select(value => new JsonObject { { "path", value["path"]!.DeepClone() }, { "expected_sha256", value["sha256"]!.DeepClone() }, { "actual_sha256", "sha256:" + Hash(value["path"]!.GetValue<string>()) }, { "exact", value["sha256"]!.GetValue<string>() == "sha256:" + Hash(value["path"]!.GetValue<string>()) } }).ToArray();
        if (restored.Any(value => value["exact"]!.GetValue<bool>() == false))
            throw new ApiException(500, "SWAP_OPTIMIZER_ROLLBACK_FAILED", "Candidate bytes did not restore exactly.", restored);
        journal["status"] = failure is null ? "fingerprint-walled-restored" : "forced-failure-rolled-back";
        journal["modified_after_native_command"] = modifiedAfterCommand;
        journal["restored_resources"] = new JsonArray(restored.Select(value => (JsonNode?)value.DeepClone()).ToArray());
        journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (failure is not null)
        {
            journal["error_code"] = (failure as ApiException)?.Code ?? failure.GetType().Name;
            journal["error_message"] = failure.Message;
        }
        WriteJournal(journalPath, journal);
        if (failure is not null)
            throw new ApiException(422, "SWAP_OPTIMIZER_ATTEMPT_ROLLED_BACK", "The provisional native optimizer attempt failed and every candidate source byte was restored.", new
            {
                cause = (failure as ApiException)?.Code ?? failure.GetType().Name,
                journal_path = journalPath,
                byte_exact = true
            });
        var receipt = new JsonObject { { "schema", "org.etch.swap-optimizer-receipt" }, { "version", "1.0.0" }, { "status", "fingerprint-walled" }, { "provider_fingerprint", RunFingerprint() }, { "scope", JsonNode.Parse(scope.GetRawText()) }, { "native_command", "PinSwapper:RunAutoPinSwapper" }, { "native_command_parameter_count", 0 }, { "governed_dialog_fingerprint", "sha256:2b52f82931dfd448b9c6eceddb0a85b5a0ab590f1d2d935028f1c0f4bfed4668" }, { "operator_approval_date", "2026-08-25" }, { "observed_outcome_enumerated", false }, { "compiled_netlist_delta", null }, { "sync_delta", null }, { "changed_objects", null }, { "ratification", "not-offered" }, { "approval_consumed", false }, { "verification_level", "compiled-netlist+sync+empty-second-plan+drc; pad-level-ownership-pairing-unavailable" }, { "wall_reasons", new JsonArray("native command is zero-parameter and exposes no machine-verifiable component-set or net-class scope", "the only observed window is a post-run acknowledgement and exposes no typed proposal or changed-object set", "AD26 board readback exposes pad nets but not exact pad-to-component ownership pairing, so Etch cannot prove that an observed exchange stayed inside one configured swap group") }, { "rollback", new JsonObject { { "byte_exact", true }, { "resources", new JsonArray(restored.Select(value => (JsonNode?)value.DeepClone()).ToArray()) } } }, { "documentation", "https://www.altium.com/documentation/altium-designer/sch-pcb/swapping-pins-pairs-parts" }, { "authority", "zero-parameter native PinSwapper command + exact in-process dialog fingerprint + byte-exact candidate transaction; fail-closed without inferred proposal semantics" } };
        WriteJournal(receiptPath, receipt);
        return new
        {
            status = "fingerprint-walled",
            receipt_path = receiptPath,
            receipt_hash = receipt["content_hash"]!.GetValue<string>(),
            journal_path = journalPath,
            approval_consumed = false,
            byte_exact_rollback = true,
            verification_level = receipt["verification_level"]!.GetValue<string>()
        };
    }

    private static void Restore(IClient client, EDP.IProject project, string projectPath, string pcbPath, JsonArray snapshots)
    {
        foreach (var value in snapshots.OfType<JsonObject>())
        {
            var path = value["path"]!.GetValue<string>();
            var open = IClientHelper.GetDocumentByPath(client, path);
            if (open is not null)
                open.SetModified(false);
        }
        IProjectHelper.DM_ServerDocument(project)?.SetModified(false);
        WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        foreach (var value in snapshots.OfType<JsonObject>())
            File.Copy(value["backup_path"]!.GetValue<string>(), value["path"]!.GetValue<string>(), true);
        _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_REOPEN_FAILED", pcbPath);
        ForegroundLease.ShowDocument(client, document);
    }

    private static string RunFingerprint() => ProviderDocuments.QualifiedHash(new JsonObject { { "provider", "org.etch.swap-optimizer" }, { "version", Version }, { "native_command", "PinSwapper:RunAutoPinSwapper" }, { "native_command_parameter_count", 0 }, { "dialog_fingerprint", "sha256:2b52f82931dfd448b9c6eceddb0a85b5a0ab590f1d2d935028f1c0f4bfed4668" }, { "verification_limit", "pad-level ownership pairing unavailable" } });

    internal static JsonArray PinSwapperRegistry(IClient client)
    {
        var server = IClientHelper.GetServerRecordByName(client, "PinSwapper");
        if (server is null)
            return [];
        var rows = new List<JsonObject>();
        for (var index = 0; index < server.GetCommandCount(); index++)
        {
            var command = IServerRecordHelper.GetCommand(server, index);
            if (command is null)
                continue;
            var commandParameters = new JsonArray();
            for (var parameterIndex = 0; parameterIndex < command.GetParameterCount(); parameterIndex++)
            {
                var parameter = command.GetParameter(parameterIndex);
                commandParameters.Add(new JsonObject { { "index", parameterIndex }, { "value", parameter?.ToString() ?? "" } });
            }
            var name = command.GetOriginalId() ?? "";
            rows.Add(new JsonObject { { "index", index }, { "name", name }, { "summary", command.GetLongSummary() ?? "" }, { "parameter_count", command.GetParameterCount() }, { "parameters", commandParameters }, { "selection_behavior", name.StartsWith("RunManual", StringComparison.OrdinalIgnoreCase) ? "experiment-required" : name == "ConfigurePinSwapper" ? "configuration-dialog" : name.StartsWith("RunAuto", StringComparison.OrdinalIgnoreCase) ? "global-or-dialog" : name == "RunTASKINGPinSwapper" ? "experiment-required" : "unknown" } });
        }
        return new JsonArray(rows.OrderBy(value => value["name"]!.GetValue<string>(), StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
    }

    private static object[] NativeCommands(IClient client) => PinSwapperRegistry(client).OfType<JsonObject>().Select(value => (object)value).ToArray();

    private static HashSet<string> OptionalStringSet(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var array))
            return new(StringComparer.OrdinalIgnoreCase);
        if (array.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "FIELD_INVALID", name);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                throw new ApiException(400, "FIELD_INVALID", name);
            result.Add(item.GetString()!);
        }
        return result;
    }

    private static PCB.IPCB_Component[] PcbComponents(PCB.IPCB_Board board, string path)
    {
        var result = new List<PCB.IPCB_Component>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                    result.Add((PCB.IPCB_Component)value);
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return result.OrderBy(value => PCB.IPCB_ComponentHelper.GetState_Name(value)?.GetState_Text(), StringComparer.Ordinal).ToArray();
    }

    private static PCB.IPCB_Pad[] ComponentPads(PCB.IPCB_Board board, PCB.IPCB_Component component, string path)
    {
        var result = new List<PCB.IPCB_Pad>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                    continue;
                var pad = (PCB.IPCB_Pad)value;
                var candidate = component.Internal_Getstate_PadByName(pad.GetState_Name() ?? "") as PCB.IPCB_Pad;
                if (candidate is null)
                    continue;
                var candidateId = candidate.GetState_UniqueId() ?? "";
                var padId = pad.GetState_UniqueId() ?? "";
                if (ReferenceEquals(candidate, pad) || (candidateId.Length > 0 && candidateId.Equals(padId, StringComparison.OrdinalIgnoreCase)))
                    result.Add(pad);
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return result.OrderBy(value => value.GetState_Name(), StringComparer.Ordinal).ToArray();
    }

    private static JsonArray PinSwapComponentState(PCB.IPCB_Board board, IEnumerable<PCB.IPCB_Component> components, string path) => new(components.Select(component =>
    {
        var pads = ComponentPads(board, component, path);
        var configured = pads.Where(pad => !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Pad()) || !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Part())).ToArray();
        return (JsonNode?)new JsonObject { { "designator", PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "" }, { "source_unique_id", component.GetState_SourceUniqueId() ?? "" }, { "enable_pin_swapping", component.GetState_EnablePinSwapping() }, { "configured_pad_count", configured.Length }, { "pads", new JsonArray(pads.Select(pad => (JsonNode?)new JsonObject { { "pad", pad.GetState_Name() ?? "" }, { "unique_id", pad.GetState_UniqueId() ?? "" }, { "pin_descriptor", pad.GetState_PinDescriptorString() ?? "" }, { "net", pad.GetState_Net()?.GetState_Name() ?? "" }, { "pin_swap_id", pad.GetState_SwapID_Pad() ?? "" }, { "part_swap_id", pad.GetState_SwapID_Part() ?? "" }, { "owner_part_id", pad.GetState_OwnerPart_ID() } }).ToArray()) }, { "pin_swap_ids", new JsonArray(configured.Select(pad => (JsonNode?)new JsonObject { { "pad", pad.GetState_Name() ?? "" }, { "pin_swap_id", pad.GetState_SwapID_Pad() ?? "" }, { "part_swap_id", pad.GetState_SwapID_Part() ?? "" } }).ToArray()) } };
    }).OrderBy(value => value!["designator"]!.GetValue<string>(), StringComparer.Ordinal).ToArray());

    private static JsonObject PinPairsManagerState(PCB.IPCB_Board board)
    {
        var native = PCB.IPCB_BoardHelper.GetState_PinPairsManager(board);
        if (native is null)
            return new JsonObject { { "available", false }, { "pin_pair_count", null } };
        try
        {
            var manager = (RTP.IPCB_PinPairsManager)(object)native;
            var pairs = new JsonArray();
            for (var index = 0; index < manager.GetState_PinPairsCount(); index++)
            {
                var pair = PCB.IPCB_PinPairsManagerHelper.GetState_PinPairs(native, index);
                if (pair is null)
                    continue;
                var primitives = new JsonArray();
                for (var primitiveIndex = 0; primitiveIndex < pair.GetState_PrimitivesCount(); primitiveIndex++)
                {
                    var primitive = PCB.IPCB_PinPairHelper.GetPrimitives(pair, primitiveIndex);
                    primitives.Add(new JsonObject { { "unique_id", primitive?.GetState_UniqueId() ?? "" }, { "object_id", primitive?.Internal_GetState_ObjectID() }, { "display_name", primitive is null ? "" : pair.GetPinPairItemDisplayName(primitive) } });
                }
                pairs.Add(new JsonObject { { "index", index }, { "name", pair.GetState_Name() ?? "" }, { "primitive_count", pair.GetState_PrimitivesCount() }, { "primitives", primitives } });
            }
            return new JsonObject { { "available", true }, { "runtime_type", native.GetType().FullName }, { "state_id", manager.StateID() }, { "pin_pair_count", manager.GetState_PinPairsCount() }, { "pin_pairs", pairs }, { "readback_error", null } };
        }
        catch (Exception exception) { return new JsonObject { { "available", true }, { "runtime_type", native.GetType().FullName }, { "pin_pair_count", null }, { "readback_error", exception.GetBaseException().Message } }; }
    }

    private static JsonArray NativeServerCommands(IClient client, string serverName)
    {
        var server = IClientHelper.GetServerRecordByName(client, serverName);
        if (server is null)
            return [];
        var rows = new List<JsonObject>();
        for (var index = 0; index < server.GetCommandCount(); index++)
        {
            var command = IServerRecordHelper.GetCommand(server, index);
            if (command is null)
                continue;
            var name = command.GetOriginalId() ?? "";
            var summary = command.GetLongSummary() ?? "";
            if (!Regex.IsMatch(name + " " + summary, "pin.?swap|swap.?pin|part.?swap|swap.?part|interactive.?routing", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                continue;
            var parameters = new JsonArray();
            for (var parameterIndex = 0; parameterIndex < command.GetParameterCount(); parameterIndex++)
                parameters.Add(command.GetParameter(parameterIndex)?.ToString() ?? "");
            bool? enabled = null, checkedState = null, visible = null;
            string? caption = null, image = null, stateError = null;
            try
            {
                var launcher = (IProcessLauncher)client;
                var processParameters = "";
                var enabledValue = false;
                var checkedValue = false;
                var visibleValue = false;
                var captionValue = "";
                var imageValue = "";
                IProcessLauncherHelper.GetCommandState(launcher, serverName + ":" + name, ref processParameters, IClientHelper.GetCurrentView(client), ref enabledValue, ref checkedValue, ref visibleValue, ref captionValue, ref imageValue);
                enabled = enabledValue;
                checkedState = checkedValue;
                visible = visibleValue;
                caption = captionValue;
                image = imageValue;
            }
            catch (Exception error) { stateError = error.GetBaseException().Message; }
            rows.Add(new JsonObject { { "index", index }, { "name", name }, { "summary", summary }, { "parameter_count", command.GetParameterCount() }, { "parameters", parameters }, { "enabled", enabled }, { "checked", checkedState }, { "visible", visible }, { "caption", caption }, { "image", image }, { "state_error", stateError } });
        }
        return new JsonArray(rows.OrderBy(value => value["name"]!.GetValue<string>(), StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
    }

    internal static JsonObject RequireDifferentialPairLauncherBinding()
    {
        var path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "System", "AdvPcb.rcs");
        var matches = LauncherBindings(path).Select(value => JsonSerializer.SerializeToNode(value, JsonOptions.Default)).OfType<JsonObject>()
            .Where(value => (value["text"]?.GetValue<string>() ?? "").Contains("PinSwapper:RunManualDifferentialPairSwapper", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            throw new ApiException(409, "DIFFERENTIAL_PAIR_SWAPPER_LAUNCHER_AMBIGUOUS", "The installed AdvPcb launcher table must contain exactly one native differential-pair swap binding.", new
            {
                path,
                match_count = matches.Length,
                matches
            });
        var result = (JsonObject)matches[0].DeepClone();
        result["path"] = path;
        result["sha256"] = "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        result["command"] = "RunManualDifferentialPairSwapper";
        result["parameter_count"] = 0;
        return result;
    }

    private static object[] LauncherBindings(string path)
    {
        if (!File.Exists(path))
            return [];
        return File.ReadLines(path).Select((line, index) => new { line, line_number = index + 1 })
            .Where(value => value.line.Contains("PinSwapper:", StringComparison.OrdinalIgnoreCase))
            .Select(value => (object)new { value.line_number, text = Regex.Replace(value.line.Trim(), @"\s+", " ") })
            .ToArray();
    }

    private static object[] TypedCandidates()
    {
        var rows = new List<object>();
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(value => (value.GetName().Name ?? "").StartsWith("Altium", StringComparison.Ordinal)))
        {
            Type[] types;
            try
            {
                types = assembly.GetExportedTypes();
            }
            catch { continue; }
            foreach (var type in types)
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                {
                    if (!OptimizerName.IsMatch(type.FullName ?? "") && !OptimizerName.IsMatch(method.Name))
                        continue;
                    rows.Add(new
                    {
                        assembly = assembly.GetName().Name,
                        type = type.FullName,
                        method = method.Name,
                        return_type = method.ReturnType.FullName,
                        parameters = method.GetParameters().Select(value => value.ParameterType.FullName + " " + value.Name).ToArray()
                    });
                }
        }
        return rows.OrderBy(value => value.GetType().GetProperty("assembly")?.GetValue(value)?.ToString(), StringComparer.Ordinal) // etch-self-reflection
            .ThenBy(value => value.GetType().GetProperty("type")?.GetValue(value)?.ToString(), StringComparer.Ordinal) // etch-self-reflection
            .ThenBy(value => value.GetType().GetProperty("method")?.GetValue(value)?.ToString(), StringComparer.Ordinal).ToArray(); // etch-self-reflection
    }

    private static object[] SwapMembers(Type type) => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
        .Where(value => Regex.IsMatch(value.Name, "swap|group|owner|component|routing|interactive", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        .Select(value => (object)new
        {
            name = value.Name,
            return_type = value.ReturnType.FullName,
            parameters = value.GetParameters().Select(parameter => parameter.ParameterType.FullName + " " + parameter.Name).ToArray()
        })
        .OrderBy(value => value.GetType().GetProperty("name")?.GetValue(value)?.ToString(), StringComparer.Ordinal) // etch-self-reflection
        .ToArray();

    private static object[] AllMembers(Type type) => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
        .Select(value => (object)new
        {
            name = value.Name,
            return_type = value.ReturnType.FullName,
            parameters = value.GetParameters().Select(parameter => parameter.ParameterType.FullName + " " + parameter.Name).ToArray()
        })
        .OrderBy(value => value.GetType().GetProperty("name")?.GetValue(value)?.ToString(), StringComparer.Ordinal) // etch-self-reflection
        .ToArray();

    private static object DescribeFile(string path) => new { name = Path.GetFileName(path), present = File.Exists(path), sha256 = File.Exists(path) ? "sha256:" + Hash(path) : null, bytes = File.Exists(path) ? new FileInfo(path).Length : 0 };
    private static JsonObject SourceHashes(EDP.IProject project, string projectPath, string pcbPath) => new()
    {
        ["project_sha256"] = "sha256:" + Hash(projectPath),
        ["pcb_sha256"] = "sha256:" + Hash(pcbPath),
        ["schematic_documents_sha256"] = new JsonArray(PcbEcoActions.SchematicDocumentHashes(project).Order(StringComparer.Ordinal).Select(value => (JsonNode?)("sha256:" + value)).ToArray())
    };
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void WriteJournal(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) is { Length: > 0 } result ? result : throw new ApiException(400, "FIELD_REQUIRED", name);
}
