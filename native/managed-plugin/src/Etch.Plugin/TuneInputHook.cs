using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Etch.Plugin;

/// <summary>TUNE-INPUT1 (owner H225 (b)): in-process input for Altium's interactive tools without the real mouse.
/// While installed, the import-table slots of every loaded module that point at user32's cursor/button reads
/// (GetCursorPos, GetPhysicalCursorPos, GetMessagePos, GetAsyncKeyState, GetKeyState) are redirected to a synthetic
/// cursor and button state; the real cursor is never moved and no window is activated. Probe only (TuneClick).</summary>
internal sealed class TuneInputHook : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate bool CursorFn(out HookPt point);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate uint MessagePosFn();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate bool CursorInfoFn(IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate short KeyFn(int vk);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr WindowFromPointFn(long point);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate bool TrackMouseFn(IntPtr tme);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate bool SetCursorFn(int x, int y);
    [StructLayout(LayoutKind.Sequential)] internal struct HookPt { public int X; public int Y; }

    // Kept alive for the process lifetime: a hung tool loop may still call through them after Dispose.
    static readonly CursorFn CursorHook = HookedCursor, PhysicalHook = HookedPhysical;
    static readonly MessagePosFn MessagePosHook = HookedMessagePos;
    static readonly CursorInfoFn CursorInfoHook = HookedCursorInfo;
    static readonly KeyFn AsyncHook = HookedAsync, KeyStateHook = HookedKeyState;
    static readonly WindowFromPointFn WindowFromPointHook = HookedWindowFromPoint;
    static readonly TrackMouseFn TrackMouseHook = HookedTrackMouse;
    static readonly SetCursorFn SetCursorHook = HookedSetCursor, SetPhysicalHook = HookedSetCursor;
    static long _setCursorCalls;   // v4: SetCursorPos/SetPhysicalCursorPos move the synthetic point, never the real cursor
    static IntPtr _window;   // v3: the input target view returned by WindowFromPoint for the synthetic point
    static long _windowReads, _trackReads;
    static volatile bool _active;
    static int _x, _y, _buttons;   // _buttons: 1 = left, 2 = right, 4 = escape
    static long _cursorReads, _messagePosReads, _keyReads;

    readonly List<(IntPtr Slot, IntPtr Original)> _patched = new();
    internal Dictionary<string, int> PatchedByModule { get; } = new();
    internal List<string> Errors { get; } = new();

    internal TuneInputHook(int screenX, int screenY)
    {
        Set(screenX, screenY, 0);
        var user32 = GetModuleHandle("user32.dll");
        if (user32 == IntPtr.Zero)
            throw new ApiException(500, "TUNE_HOOK_USER32_MISSING", "");
        var targets = new Dictionary<IntPtr, IntPtr>();
        // The originals are reached through this class's own P/Invokes (bound by GetProcAddress, not through an import table).
        void Target(string name, IntPtr hook)
        {
            var address = GetProcAddress(user32, name);
            if (address == IntPtr.Zero) { Errors.Add("no export " + name); return; }
            targets[address] = hook;
        }
        Target("GetCursorPos", Marshal.GetFunctionPointerForDelegate(CursorHook));
        Target("GetPhysicalCursorPos", Marshal.GetFunctionPointerForDelegate(PhysicalHook));
        Target("GetMessagePos", Marshal.GetFunctionPointerForDelegate(MessagePosHook));
        Target("GetAsyncKeyState", Marshal.GetFunctionPointerForDelegate(AsyncHook));
        Target("GetKeyState", Marshal.GetFunctionPointerForDelegate(KeyStateHook));
        Target("GetCursorInfo", Marshal.GetFunctionPointerForDelegate(CursorInfoHook));
        Target("WindowFromPoint", Marshal.GetFunctionPointerForDelegate(WindowFromPointHook));
        Target("TrackMouseEvent", Marshal.GetFunctionPointerForDelegate(TrackMouseHook));
        Target("SetCursorPos", Marshal.GetFunctionPointerForDelegate(SetCursorHook));
        Target("SetPhysicalCursorPos", Marshal.GetFunctionPointerForDelegate(SetPhysicalHook));
        foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
        {
            try { PatchModule(module.BaseAddress, module.ModuleName ?? "?", targets); }
            catch (Exception error) { Errors.Add((module.ModuleName ?? "?") + ": " + error.GetType().Name); }
        }
        _active = true;
    }

    internal static void Set(int screenX, int screenY, int buttons)
    {
        Volatile.Write(ref _x, screenX);
        Volatile.Write(ref _y, screenY);
        Volatile.Write(ref _buttons, buttons);
    }

    internal static void Window(IntPtr target) => _window = target;

    internal static object Reads() => new { cursor = Interlocked.Read(ref _cursorReads), message_pos = Interlocked.Read(ref _messagePosReads), keys = Interlocked.Read(ref _keyReads), window_from_point = Interlocked.Read(ref _windowReads), track_mouse = Interlocked.Read(ref _trackReads), set_cursor = Interlocked.Read(ref _setCursorCalls), synthetic = new[] { Volatile.Read(ref _x), Volatile.Read(ref _y) } };

    /// <summary>The real screen cursor (bypasses the hook), for the before/after "real mouse never moved" proof.</summary>
    internal static int[] RealCursor() => RealCursorPos(out var p) ? new[] { p.X, p.Y } : Array.Empty<int>();

    void PatchModule(IntPtr baseAddress, string name, Dictionary<IntPtr, IntPtr> targets)
    {
        if (Marshal.ReadInt16(baseAddress) != 0x5A4D) return;   // MZ
        var nt = baseAddress + Marshal.ReadInt32(baseAddress + 0x3C);
        if (Marshal.ReadInt32(nt) != 0x4550) return;            // PE\0\0
        var optional = nt + 24;
        if (Marshal.ReadInt16(optional) != 0x20B) return;      // PE32+ only (x64 process)
        var importRva = Marshal.ReadInt32(optional + 112 + 8);
        if (importRva == 0) return;
        var count = 0;
        for (var descriptor = baseAddress + importRva; ; descriptor += 20)
        {
            var nameRva = Marshal.ReadInt32(descriptor + 12);
            var firstThunk = Marshal.ReadInt32(descriptor + 16);
            if (nameRva == 0 && firstThunk == 0) break;
            if (firstThunk == 0) continue;
            for (var slot = baseAddress + firstThunk; ; slot += IntPtr.Size)
            {
                var value = Marshal.ReadIntPtr(slot);
                if (value == IntPtr.Zero) break;
                if (!targets.TryGetValue(value, out var hook)) continue;
                if (!VirtualProtect(slot, (UIntPtr)IntPtr.Size, 0x04, out var old)) { Errors.Add(name + ": protect"); continue; }
                Marshal.WriteIntPtr(slot, hook);
                VirtualProtect(slot, (UIntPtr)IntPtr.Size, old, out _);
                _patched.Add((slot, value));
                count++;
            }
        }
        if (count > 0) PatchedByModule[name] = count;
    }

    public void Dispose()
    {
        _active = false;
        foreach (var (slot, original) in _patched)
        {
            if (!VirtualProtect(slot, (UIntPtr)IntPtr.Size, 0x04, out var old)) { Errors.Add("restore protect"); continue; }
            Marshal.WriteIntPtr(slot, original);
            VirtualProtect(slot, (UIntPtr)IntPtr.Size, old, out _);
        }
        _patched.Clear();
    }

    static bool HookedCursor(out HookPt point)
    {
        if (!_active) return RealCursorPos(out point);
        Interlocked.Increment(ref _cursorReads);
        point = new HookPt { X = Volatile.Read(ref _x), Y = Volatile.Read(ref _y) };
        return true;
    }

    // v3: while active, the synthetic point is "over" the target view, and TrackMouseEvent is swallowed so the
    // view gets no WM_MOUSELEAVE from the real cursor being elsewhere.
    static IntPtr HookedWindowFromPoint(long point)
    {
        if (!_active || _window == IntPtr.Zero) return RealWindowFromPoint(point);
        Interlocked.Increment(ref _windowReads);
        return _window;
    }

    static bool HookedTrackMouse(IntPtr tme)
    {
        if (!_active) return RealTrackMouseEvent(tme);
        Interlocked.Increment(ref _trackReads);
        return true;
    }

    // v4: the view warps the cursor to the snap point and reads it back; keep that inside the synthetic point.
    static bool HookedSetCursor(int x, int y)
    {
        if (!_active) return RealSetCursorPos(x, y);
        Interlocked.Increment(ref _setCursorCalls);
        Volatile.Write(ref _x, x);
        Volatile.Write(ref _y, y);
        return true;
    }

    static bool HookedPhysical(out HookPt point)
    {
        if (!_active) return RealPhysicalCursorPos(out point);
        Interlocked.Increment(ref _cursorReads);
        point = new HookPt { X = Volatile.Read(ref _x), Y = Volatile.Read(ref _y) };
        return true;
    }

    static bool HookedCursorInfo(IntPtr info)
    {
        var ok = RealCursorInfo(info);
        if (!_active || !ok) return ok;
        Interlocked.Increment(ref _cursorReads);
        Marshal.WriteInt32(info + 16, Volatile.Read(ref _x));   // CURSORINFO.ptScreenPos (x64 layout)
        Marshal.WriteInt32(info + 20, Volatile.Read(ref _y));
        return true;
    }

    static uint HookedMessagePos()
    {
        if (!_active) return RealMessagePos();
        Interlocked.Increment(ref _messagePosReads);
        return (uint)(((Volatile.Read(ref _y) & 0xffff) << 16) | (Volatile.Read(ref _x) & 0xffff));
    }

    static short Synthetic(int vk, bool async)
    {
        var bit = vk switch { 0x01 => 1, 0x02 => 2, 0x1B => 4, _ => 0 };
        if (!_active || bit == 0) return async ? RealAsyncKeyState(vk) : RealKeyState(vk);
        Interlocked.Increment(ref _keyReads);
        return (Volatile.Read(ref _buttons) & bit) != 0 ? unchecked((short)0x8000) : (short)0;
    }

    static short HookedAsync(int vk) => Synthetic(vk, true);
    static short HookedKeyState(int vk) => Synthetic(vk, false);

    [DllImport("user32.dll", EntryPoint = "GetCursorPos")] static extern bool RealCursorPos(out HookPt point);
    [DllImport("user32.dll", EntryPoint = "GetPhysicalCursorPos")] static extern bool RealPhysicalCursorPos(out HookPt point);
    [DllImport("user32.dll", EntryPoint = "GetCursorInfo")] static extern bool RealCursorInfo(IntPtr info);
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")] static extern IntPtr RealWindowFromPoint(long point);
    [DllImport("user32.dll", EntryPoint = "SetCursorPos")] static extern bool RealSetCursorPos(int x, int y);
    [DllImport("user32.dll", EntryPoint = "TrackMouseEvent")] static extern bool RealTrackMouseEvent(IntPtr tme);
    [DllImport("user32.dll", EntryPoint = "GetMessagePos")] static extern uint RealMessagePos();
    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")] static extern short RealAsyncKeyState(int vk);
    [DllImport("user32.dll", EntryPoint = "GetKeyState")] static extern short RealKeyState(int vk);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, BestFitMapping = false)] static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")] static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint old);
}
