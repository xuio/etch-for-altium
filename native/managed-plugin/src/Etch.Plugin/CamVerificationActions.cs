using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Build-bound, read-only CAMtastic inspection and dialog-shape acquisition.
/// Bitmap generation remains visual evidence; this typed inspection is the gate.
/// </summary>
internal static partial class CamVerificationActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "cam.verify.inspect params", "path", "expected_sha256", "artifact_path");
        return InspectionArtifacts.Complete(parameters, InspectCore(client, parameters));
    }

    internal static object Capture(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "cam.verify.capture params", "path", "expected_sha256", "artifact_path");
        var inspection = InspectCore(client, parameters);
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.cam-verification",
            version = "1.0.0",
            status = "passed-with-degraded-visual-evidence",
            gate_passed = true,
            inspection,
            visual_evidence = new
            {
                status = "degraded",
                bitmap_generated = false,
                artifact = (object?)null,
                code = "CAM_BITMAP_SELECTION_REQUIRES_COORDINATE_INPUT",
                reason = "This CAMtastic build requires a coordinate-defined selection before it creates the Export Bitmap dialog. Its registered GetMouseClickPosition command explicitly reports screen coordinates and LeftBtn_Click/MouseMove expose no registered document-coordinate parameters. The approved dialog driver therefore cannot be entered without forbidden coordinate or foreground dependence.",
                gate_effect = "none",
                modal_stranded = false,
                typed_evidence_only = true,
                retry_trigger = "an Altium build/API exposes non-modal native CAM view capture"
            },
            exception = new
            {
                name = "M17 CAMtastic in-process modal-dialog exception",
                operator_approved_date = "2026-08-23",
                scope = "CAMtastic Export Bitmap and Save As dialogs only",
                used = false,
                reason_not_used = "No compliant non-coordinate route reached the first dialog, so exact dialog fingerprints could not be established."
            },
            authority = "typed native CAM inspection is the sole gate; absent bitmap evidence is explicit degradation under the operator decision"
        });
    }

    private static object InspectCore(IClient client, JsonElement parameters)
    {
        var path = RequiredPath(parameters);
        var expected = JsonFields.String(parameters, "expected_sha256");
        var sourceHash = HashFile(path);
        if (!string.IsNullOrWhiteSpace(expected) && !SameHash(expected, sourceHash))
            throw new ApiException(409, "CAM_SOURCE_HASH_MISMATCH", "CAM source changed before native inspection.", new
            {
                expected,
                actual = sourceHash
            });

        _ = OpenFresh(client, path);
        Pump();

        return ReOverlay.Require(o => o.Cam, "cam.structure").Inspect(path, sourceHash);
    }

    internal static object ProbeDialog(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "cam.verify.dialog_probe params", "path", "expected_sha256", "timeout_ms", "command");
        // Main grant H88 (O06): the five CAMtastic export commands may be opened once per call on a copy, read and
        // cancelled. The allow-list is closed; anything else is refused before a document is opened.
        var command = JsonFields.String(parameters, "command") ?? "FileSaveBitmap";
        if (command is not ("FileSaveBitmap" or "GerberWrite" or "DrillSave" or "FileExportODB" or "FileExportIPCD356A" or "FileExportNetList"))
            throw new ApiException(400, "CAM_DIALOG_COMMAND_NOT_ALLOWED", "cam.verify.dialog_probe runs only FileSaveBitmap or one of the granted CAMtastic export commands.", new
            {
                command,
                allowed = DialogProbeCommands
            });
        var path = RequiredPath(parameters);
        var expected = JsonFields.String(parameters, "expected_sha256");
        var sourceHash = HashFile(path);
        if (!string.IsNullOrWhiteSpace(expected) && !SameHash(expected, sourceHash))
            throw new ApiException(409, "CAM_SOURCE_HASH_MISMATCH", "CAM source changed before dialog probe.", new
            {
                expected,
                actual = sourceHash
            });
        var timeout = Math.Clamp(JsonFields.Int(parameters, "timeout_ms", 15000), 1000, 30000);
        _ = OpenFresh(client, path);
        Pump();
        if (command == "FileSaveBitmap")
            return ProbeBitmapDialog(client, path, sourceHash, timeout);
        return CensusCommandDialogs(client, command, path, sourceHash, timeout);
    }

    internal static readonly string[] DialogProbeCommands =
        ["FileSaveBitmap", "GerberWrite", "DrillSave", "FileExportODB", "FileExportIPCD356A", "FileExportNetList"];

    private static object CensusCommandDialogs(IClient client, string command, string path, string sourceHash, int timeout)
    {
        using var driver = CamBitmapDialogDriver.CensusAndDismiss(TimeSpan.FromMilliseconds(timeout));
        try
        {
            Run(client, "CAMTASTIC:" + command, "");
            Pump();
            var census = driver.CompleteCensus(TimeSpan.FromMilliseconds(500));
            return new
            {
                schema = "org.etch.cam-dialog-probe",
                version = "0.2.0",
                status = census.DialogCount == 0 ? "no-dialog-observed" : census.RemainedOpen == 0 ? "observed-and-dismissed" : "dismissal-incomplete",
                command,
                path,
                source_sha256 = sourceHash,
                camdxp_sha256 = ReOverlay.Current?.Cam?.ModuleHash,
                camdxp_sha256_unavailable = ReOverlay.Current?.Cam is null ? "CAM structure reader not in this build (public build, re_overlay absent)" : null,
                dialogs = census.Dialogs,
                dialog_count = census.DialogCount,
                sign_in_observed = census.SignInObserved,
                remained_open = census.RemainedOpen,
                deadline_reached = census.DeadlineReached,
                dismissal = census.Dismissal,
                authority = "candidate-only: one allow-listed CAMtastic command on a caller copy; every new process-owned captioned window is enumerated (class, title, controls; non-button text withheld) and closed with WM_CLOSE (Cancel); OK/Save never pressed; no global input, coordinates, pixels, clipboard or focus"
            };
        }
        finally
        {
            driver.DismissAnyObserved();
        }
    }

    private static object ProbeBitmapDialog(IClient client, string path, string sourceHash, int timeout)
    {
        using var driver = CamBitmapDialogDriver.ObserveAndDismiss(TimeSpan.FromMilliseconds(timeout));
        try
        {
            Run(client, "CAMTASTIC:FileSaveBitmap", "");
            Run(client, "CAMTASTIC:RightBtn_Click", "");
            Pump();
            var result = driver.Complete(TimeSpan.FromMilliseconds(timeout + 2000));
            Run(client, "CAMTASTIC:EscapeBreak", "");
            return new
            {
                schema = "org.etch.cam-dialog-probe",
                version = "0.1.0",
                status = "observed-and-dismissed",
                command = "FileSaveBitmap",
                path,
                source_sha256 = sourceHash,
                camdxp_sha256 = ReOverlay.Current?.Cam?.ModuleHash,
                camdxp_sha256_unavailable = ReOverlay.Current?.Cam is null ? "CAM structure reader not in this build (public build, re_overlay absent)" : null,
                dialog = result,
                authority = "candidate-only in-process process-owned window/control enumeration followed only by WM_CLOSE; no global input, coordinates, pixels, clipboard or focus manipulation"
            };
        }
        finally
        {
            driver.DismissAnyObserved();
            try
            {
                Run(client, "CAMTASTIC:EscapeBreak", "");
            }
            catch { }
        }
    }

    private static string RequiredPath(JsonElement parameters)
    {
        var supplied = JsonFields.String(parameters, "path");
        if (string.IsNullOrWhiteSpace(supplied))
            throw new ApiException(400, "PATH_REQUIRED", "CAM verification requires params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(supplied);
        // A design document opened as a CAM file hangs the CAM dialog wait for minutes; refuse it before opening anything.
        if (NotCamExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            throw new ApiException(409, "CAM_INPUT_KIND_UNSUPPORTED", "CAM verification needs a CAM file (Gerber, ODB++, NC drill), not an Altium design document.", new { path });
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        return path;
    }

    private static readonly string[] NotCamExtensions =
        [".PcbDoc", ".SchDoc", ".PrjPcb", ".PcbLib", ".SchLib", ".IntLib", ".OutJob", ".PcbDwf", ".PrjMbd", ".MbsDoc", ".MbaDoc", ".Harness", ".BomDoc"];

    private static IServerDocument OpenFresh(IClient client, string path)
    {
        var existing = IClientHelper.GetDocumentByPath(client, path);
        if (existing is not null)
        {
            if (existing.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to recycle a modified CAM document for verification.", new
                {
                    path
                });
            IClientHelper.CloseDocument(client, existing);
            Pump();
            if (IClientHelper.GetDocumentByPath(client, path) is not null)
                throw new ApiException(422, "CAM_DOCUMENT_CLOSE_FAILED", "Could not close the stale CAM document before deterministic re-import.", new
                {
                    path
                });
        }
        // Gerber/drill inputs are not lifecycle document kinds, so params.path does not declare them: lease the file
        // before opening it, or reconciliation closes it as unexpected and fails the job with UNEXPECTED_DOCUMENT_OPENED
        // (live 26.12, O06-CENSUS-LIVE1 / CAM-ABI-LIVE1). Leased, it is job-owned and closed by the lifecycle.
        AutomationModule.LeaseDocumentPaths([path]);
        return IClientHelper.OpenDocument(client, "CAMtastic", path) ?? throw new ApiException(422, "CAM_DOCUMENT_OPEN_FAILED", path);
    }

    private static void Run(IClient client, string process, string parameters)
    {
        NativeProcessPolicy.Dispatch(client, process, ref parameters, IClientHelper.GetCurrentView(client));
    }

    private static void Pump()
    {
        using var profSpan = Prof.Span("ui.pump");
        for (var index = 0; index < 4; index++)
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(15);
        }
    }

    private static bool SameHash(string left, string right) => left.Trim().Replace("sha256:", "", StringComparison.OrdinalIgnoreCase).Equals(right, StringComparison.OrdinalIgnoreCase);
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
}
