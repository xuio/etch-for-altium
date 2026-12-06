using System.Runtime.InteropServices;

namespace Etch.Plugin;

internal static class NativeWindowProbe
{
    [DllImport("user32.dll")] internal static extern UIntPtr GetLastActivePopup(UIntPtr hWnd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindowVisible(UIntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")]
    private static extern int GetWindowText(UIntPtr hWnd, [Out] char[] text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassName(UIntPtr hWnd, [Out] char[] text, int count);
    internal static string Title(UIntPtr handle)
    {
        var text = new char[512];
        var count = GetWindowText(handle, text, text.Length);
        return count <= 0 ? string.Empty : new string(text, 0, count);
    }
    internal static string ClassName(UIntPtr handle)
    {
        var text = new char[256];
        var count = GetClassName(handle, text, text.Length);
        return count <= 0 ? string.Empty : new string(text, 0, count);
    }

    private delegate bool EnumWindowsProc(UIntPtr handle, IntPtr value);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr value);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(UIntPtr handle, out int processId);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(UIntPtr handle, out ClientRect rect);
    [StructLayout(LayoutKind.Sequential)] private struct ClientRect { public int Left, Top, Right, Bottom; }

    /// <summary>Class and client size of every visible top-level window of this (Altium) process.</summary>
    internal static List<(string Class, int Width, int Height)> VisibleTopWindows()
    {
        var windows = new List<(string Class, int Width, int Height)>();
        var self = Environment.ProcessId;
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var pid);
            if (pid == self && IsWindowVisible(handle) && GetClientRect(handle, out var rect))
                windows.Add((ClassName(handle), rect.Right, rect.Bottom));
            return true;
        }, IntPtr.Zero);
        return windows;
    }
}
