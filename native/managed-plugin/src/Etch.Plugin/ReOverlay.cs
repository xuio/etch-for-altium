using System.IO;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// The seam to an optional private overlay that is compiled into some builds of the plugin.
/// The public tree contains no overlay: <see cref="ReOverlay.Current"/> is null, overlay-only actions fail
/// with 501 <c>OPTIONAL_RE_NOT_IN_BUILD</c> (field <c>capability</c>) before they change anything,
/// and degraded actions take their public fallback. A build finds an overlay through
/// <c>etch-overlay.props</c> above the etch tree (see EtchReOverlay.targets).
/// </summary>
internal interface IReOverlay
{
    string Version { get; }
    int ContractVersion { get; }
    /// <summary>Handlers of the overlay-only actions (<see cref="ReOverlay.OverlayOnlyActions"/>).</summary>
    IReadOnlyDictionary<string, Func<IClient, JsonElement, object>> Actions { get; }
    /// <summary>Extra native-bindings operations, merged into the embedded table (same JSON shape).</summary>
    string? NativeBindingsJson { get; }
    IOptionalNativeResolver? NativeResolver { get; }
    ISchPainterRe? SchPainter { get; }
    IDraftsmanRe? Draftsman { get; }
    IMultiBoardRe? MultiBoard { get; }
    IMultiBoardAssemblyRe? MultiBoardAssembly { get; }
    IAnnotationRe? Annotation { get; }
    IEcoRe? Eco { get; }
    ICamStructureRe? Cam { get; }
    IRuntimeCensusRe? Census { get; }
    /// <summary>SIGNIN-PRE3 window-free sign-in state read (default: none, so Workspace-linked projects are refused).</summary>
    ISignInStateRe? SignIn => null;
}

/// <summary>Build stamp of the overlay state (embedded by EtchReOverlay.targets in every build):
/// lines <c>present true|false</c>, <c>version</c>, <c>contract</c>.</summary>
internal static class ReOverlayStamp
{
    internal const string Resource = "Etch.ReOverlay.Stamp.txt";

    internal static Dictionary<string, string> Read(byte[]? bytes) =>
        bytes is null ? new(StringComparer.Ordinal) : System.Text.Encoding.UTF8.GetString(bytes)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2)).Where(parts => parts.Length == 2 && parts[1].Length > 0)
            .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);

    internal static object Describe(byte[]? bytes)
    {
        var stamp = Read(bytes);
        return new
        {
            present = stamp.TryGetValue("present", out var present) && present == "true",
            version = stamp.GetValueOrDefault("version"),
            contract = int.TryParse(stamp.GetValueOrDefault("contract"), out var contract) ? contract : (int?)null,
            stamped = bytes is not null
        };
    }

    /// <summary>This assembly's own stamp.</summary>
    internal static Dictionary<string, string> Own()
    {
        using var stream = typeof(ReOverlayStamp).Assembly.GetManifestResourceStream(Resource);
        if (stream is null)
            return new(StringComparer.Ordinal);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return Read(copy.ToArray());
    }
}

internal static partial class ReOverlay
{
    /// <summary>The seam contract this tree implements; an overlay built for another contract is ignored.</summary>
    internal const int Contract = 2;

    internal static readonly IReOverlay? Current = Create();
    private static string? rejected;

    private static IReOverlay? Create()
    {
        IReOverlay? overlay = null;
        Register(ref overlay);
        if (overlay is not null && overlay.ContractVersion != Contract)
        {
            rejected = $"overlay contract {overlay.ContractVersion} != {Contract}";
            return null;
        }
        return overlay;
    }

    /// <summary>Implemented by the overlay; without it the compiler removes the call.</summary>
    static partial void Register(ref IReOverlay? overlay);

    internal static bool Present => Current is not null;

    /// <summary>Report shape used by system.worker.status, system.native_bindings.status and etch doctor.</summary>
    internal static object Status => new
    {
        present = Present,
        version = Current?.Version,
        contract = Contract,
        build_stamp = ReOverlayStamp.Own(),
        overlay_contract = Current?.ContractVersion,
        rejected_reason = rejected,
        unavailable_actions = Present ? [] : OverlayOnlyActions.Keys.Order(StringComparer.Ordinal).ToArray(),
        degraded_actions = Present ? [] : DegradedActions.Keys.Order(StringComparer.Ordinal).ToArray()
    };

    /// <summary>Actions that exist only with the overlay, and what a public build loses.</summary>
    internal static readonly IReadOnlyDictionary<string, string> OverlayOnlyActions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["draftsman.inspect"] = "Draftsman document model",
        ["draftsman.initialize"] = "Draftsman document model",
        ["draftsman.apply"] = "Draftsman document model",
        ["draftsman.export_pdf"] = "Draftsman document model (use an OutJob PDF output)",
        ["render.schdoc.vector.probe"] = "schematic vector export probe",
        ["multiboard.native_types"] = "multi-board native type census",
        ["multiboard.reconcile"] = "multi-board model edits",
        ["multiboard.author"] = "multi-board model edits",
        ["cam.verify.inspect"] = "CAM document structure reader",
        ["cam.verify.capture"] = "CAM document structure reader",
        ["design.annotation_swap.inspect"] = "annotation sheet list and physical annotation",
        ["design.annotation_swap.plan"] = "annotation sheet list and physical annotation",
        ["design.annotation_swap.trial"] = "annotation sheet list and physical annotation",
        ["design.annotation_swap.apply"] = "annotation sheet list, physical annotation and ECO execution",
        ["pcb.eco_from_schematic"] = "ECO execution of selected differences",
        ["design.draftsman.pull"] = "Draftsman document model",
        ["design.draftsman.initialize"] = "Draftsman document model",
        ["design.draftsman.apply"] = "Draftsman document model",
        ["design.draftsman.capture"] = "Draftsman document model",
    };

    /// <summary>Actions that run without the overlay with reduced output, and what is lost.</summary>
    internal static readonly IReadOnlyDictionary<string, string> DegradedActions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["render.document"] = "Draftsman documents fail with 501 OPTIONAL_RE_NOT_IN_BUILD (draftsman.editor_canvas)",
        ["schematic.sheet_plan.apply"] = "full-sheet capture has no EMF artifact (SVG and PNG only)",
        ["schematic.check"] = "full-sheet capture has no EMF artifact (SVG and PNG only)",
        ["schematic.refresh"] = "full-sheet capture has no EMF artifact (SVG and PNG only)",
        ["schematic.project.refresh"] = "full-sheet capture has no EMF artifact (SVG and PNG only)",
        ["schematic.pin.terminal.hunt"] = "runtime getter census omitted (getters list empty); SDK pin location/geometry only",
        ["multiboard.inspect"] = "no native model contract detail",
        ["multiboard.system.apply"] = "creating modules and connections fails with 501 OPTIONAL_RE_NOT_IN_BUILD (multiboard.system_route); a plan with no change still returns unchanged",
        ["multiboard.assembly.apply"] = "mate_removals unavailable",
        ["multiboard.assembly.validate"] = "native Check Collisions cross-check unavailable (run Check Collisions in the UI)",
        ["design.swap_optimizer.probe"] = "typed swap-member census only",
        ["design.pad_ownership.probe"] = "typed iterator filters only",
    };

    /// <summary>The capability object, or 501 OPTIONAL_RE_NOT_IN_BUILD naming the capability.</summary>
    internal static T Require<T>(Func<IReOverlay, T?> pick, string capability) where T : class =>
        (Current is null ? null : pick(Current))
        ?? throw new ApiException(501, "OPTIONAL_RE_NOT_IN_BUILD", $"Capability '{capability}' needs the private overlay, which this etch build does not include.",
            new { capability, re_overlay = new { present = Present, contract = Contract } });

    /// <summary>Dispatch an overlay-only action, or fail before any change.</summary>
    internal static object Action(string action, IClient client, JsonElement parameters)
    {
        RequireActions([action]);
        return Current!.Actions.TryGetValue(action, out var handler)
            ? handler(client, parameters)
            : throw new ApiException(501, "OPTIONAL_RE_NOT_IN_BUILD", $"Action '{action}' is not provided by this overlay.", new { capability = action });
    }

    /// <summary>Pre-flight for composites: fail with 501 before the first step when any step needs the overlay.</summary>
    internal static void RequireActions(IEnumerable<string> actions)
    {
        if (Present)
            return;
        var missing = actions.Where(OverlayOnlyActions.ContainsKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (missing.Length > 0)
            throw new ApiException(501, "OPTIONAL_RE_NOT_IN_BUILD", "These actions need the private overlay, which this etch build does not include; nothing was changed.",
                new { capability = missing[0], actions = missing, re_overlay = new { present = false, contract = Contract } });
    }
}

// Capability interfaces implemented by the overlay (members are added as the seam needs them).
internal interface ISchPainterRe
{
    string Backend { get; }
    bool TryExportSvg(SCH.ISch_Document schematic, string svgPath, bool stamp);
    bool TryExportMetafile(SCH.ISch_ServerInterface server, SCH.ISch_Document schematic, string sourcePath, string emfPath);
}
internal interface IDraftsmanRe
{
    System.Text.Json.Nodes.JsonObject NativeSnapshot(IClient client, string path);
    object SelectPageForCapture(IClient client, string path, int pageIndex);
    void CloseForTransaction(IClient client, string path);
    object Initialize(IClient client, JsonElement parameters);
    object Apply(IClient client, JsonElement parameters);
    object ExportPdf(IClient client, JsonElement parameters);
    void FitSheet(IClient client);
    IntPtr EditorHandle(IClient client);
}
internal interface ICamStructureRe
{
    string ModuleHash { get; }
    object Inspect(string path, string sourceHash);
}
/// <summary>Reads Altium's server-manager sign-in state without creating it and without any call that may prompt
/// (only the IsConnected / IsLoggedInToCloud field reads; SIGNIN-PRE2/PRE2B).</summary>
internal interface ISignInStateRe
{
    SignInRead ReadServerState();
}
internal interface IRuntimeCensusRe
{
    List<PinTerminalActions.GetterRow> PinGetters(SCH.ISch_Pin pin, SCH.ISch_Component owner);
    System.Text.Json.Nodes.JsonObject RuntimeSwapSurface(object value);
    object[] RoutingOptionCandidates();
    object[] LoadedSwapApiCandidates();
    object[] LoadedPreferenceCandidates();
    System.Text.Json.Nodes.JsonObject IteratorInvoke(object iterator, string name, object? requested, string? requestedName);
}
