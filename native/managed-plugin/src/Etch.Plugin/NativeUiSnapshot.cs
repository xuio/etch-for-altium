using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Etch.Plugin;

internal sealed record NativeUiSnapshotResult(string Target, string Title, string WindowClass, Rectangle Bounds, string Sha256, byte[] Png);

internal static class NativeUiSnapshot
{
    internal static NativeUiSnapshotResult Capture(string requested, int width, int height)
    {
        var target = requested.Trim().ToLowerInvariant();
        if (target is not ("window" or "dialog"))
            throw new ApiException(400, "UI_CAPTURE_TARGET_INVALID", "target must be window or dialog.");
        var main = FindMainWindow();
        var handle = main;
        if (target == "dialog")
        {
            var popup = (IntPtr)NativeWindowProbe.GetLastActivePopup((UIntPtr)main);
            if (popup == IntPtr.Zero || popup == main || !IsWindowVisible(popup) || string.IsNullOrWhiteSpace(Title(popup)))
                throw new ApiException(409, "ACTIVE_DIALOG_NOT_FOUND", "Altium has no visible titled active dialog.");
            handle = popup;
        }
        if (!GetWindowRect(handle, out var native) || native.Right <= native.Left || native.Bottom <= native.Top)
            throw new ApiException(422, "UI_CAPTURE_BOUNDS_INVALID", "The selected Altium window has invalid bounds.");
        var bounds = Rectangle.FromLTRB(native.Left, native.Top, native.Right, native.Bottom);
        using var source = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(source))
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        var scale = Math.Min(width / (double)bounds.Width, height / (double)bounds.Height);
        var outputWidth = Math.Max(1, (int)Math.Round(bounds.Width * scale));
        var outputHeight = Math.Max(1, (int)Math.Round(bounds.Height * scale));
        using var output = new Bitmap(outputWidth, outputHeight, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(output))
            graphics.DrawImage(source, new Rectangle(0, 0, outputWidth, outputHeight));
        using var stream = new MemoryStream();
        output.Save(stream, ImageFormat.Png);
        var bytes = stream.ToArray();
        return new(target, Title(handle), ClassName(handle), bounds, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes);
    }

    private static IntPtr FindMainWindow()
    {
        var processId = Environment.ProcessId;
        var candidates = new List<(IntPtr Handle, long Area)>();
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var pid);
            if (pid != processId || !IsWindowVisible(handle) || !GetWindowRect(handle, out var rect))
                return true;
            var title = Title(handle);
            if (!string.IsNullOrWhiteSpace(title))
                candidates.Add((handle, (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top)));
            return true;
        }, IntPtr.Zero);
        var handle = candidates.OrderByDescending(value => value.Area).Select(value => value.Handle).FirstOrDefault();
        if (handle != IntPtr.Zero)
            return handle;
        var fallback = Process.GetCurrentProcess().MainWindowHandle;
        return fallback != IntPtr.Zero ? fallback : throw new ApiException(422, "ALTIUM_WINDOW_NOT_FOUND", "No visible Altium top-level window was found.");
    }
    private static string Title(IntPtr handle)
    {
        var value = new StringBuilder(512);
        GetWindowText(handle, value, value.Capacity);
        return value.ToString();
    }
    private static string ClassName(IntPtr handle)
    {
        var value = new StringBuilder(256);
        GetClassName(handle, value, value.Capacity);
        return value.ToString();
    }
    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out int processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder text, int count);
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }
}
