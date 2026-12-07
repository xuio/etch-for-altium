using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Etch.Plugin;

/// <summary>How a click-driven feature feeds an Altium canvas (H83 level 3, only where no object-API or process-call route
/// exists). Measured on 26.12 (PCB interactive router): Altium takes pick positions from the cursor, so window messages
/// (posted or sent) reach key handling but make no picks; SystemInput does.</summary>
internal enum CanvasTransport
{
    /// <summary>Window messages posted to the exact process-owned canvas HWND: no system cursor, no foreground, no global input.</summary>
    WindowMessages,
    /// <summary>Research variant: the same messages sent (SendMessageTimeout) instead of posted.</summary>
    WindowMessagesSent,
    /// <summary>SendInput with the real cursor: needs the foreground and the cross-instance foreground lease (one desktop, one cursor).</summary>
    SystemInput
}

internal sealed record CanvasEvent(string Kind, int ClientX, int ClientY, uint Code, bool Delivered, long UnixMs);

internal sealed record CanvasWindowInfo(IntPtr Handle, string ClassName, int Width, int Height);

/// <summary>
/// One input session on one Altium canvas (reusable by any click-driven feature): the transport (window messages or SendInput), the hands-off notice (a
/// topmost, non-activating, unowned window with a Stop button) and the guard that aborts on real user input
/// (low-level hooks: any mouse or keyboard event without the injected flag, or the Stop button). Cursor position
/// and the foreground window are restored on dispose. Everything is in process; nothing reads pixels or the clipboard.
/// </summary>
internal sealed class CanvasInput : IDisposable
{
    internal const string NoticeText = "etch is controlling the Altium editor. Do not use the mouse or keyboard until this notice closes.";
    private static int _active;

    internal static bool SessionActive => Volatile.Read(ref _active) > 0;

    private readonly IntPtr _canvas;
    private readonly IntPtr _main;
    private readonly uint _uiThread;
    private readonly NativePoint _cursorBefore;
    private readonly IntPtr _foregroundBefore;
    private readonly Thread _guardThread;
    private readonly ManualResetEventSlim _guardReady = new(false);
    private Form? _notice;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private MouseHookProc? _mouseProc;
    private KeyboardHookProc? _keyboardProc;
    private string? _abortReason;
    private int _realEvents;
    private bool _disposed;

    internal CanvasTransport Transport { get; }
    internal ConcurrentQueue<CanvasEvent> Events { get; } = new();
    internal string? AbortReason => Volatile.Read(ref _abortReason);
    internal bool Aborted => AbortReason is not null;
    internal int RealInputEvents => Volatile.Read(ref _realEvents);
    internal Rectangle NoticeBounds { get; private set; }
    internal string? NoticeError { get; private set; }

    internal CanvasInput(IntPtr main, CanvasWindowInfo canvas, CanvasTransport transport)
    {
        _canvas = canvas.Handle;
        // The IClient main handle can be VCL's hidden application window: use the canvas's top-level form.
        var root = GetAncestor(_canvas, 2);   // GA_ROOT
        _main = root != IntPtr.Zero ? root : main;
        Transport = transport;
        _uiThread = GetWindowThreadProcessId(_canvas, out _);
        _ = GetCursorPos(out _cursorBefore);
        _foregroundBefore = GetForegroundWindow();
        if (transport == CanvasTransport.SystemInput)
            ForegroundLease.Acquire();   // one desktop, one cursor: the cross-instance lease serialises every SystemInput run
        Interlocked.Increment(ref _active);
        _guardThread = new Thread(GuardThread) { IsBackground = true, Name = "etch-hands-off" };
        _guardThread.SetApartmentState(ApartmentState.STA);
        _guardThread.Start();
        if (!_guardReady.Wait(TimeSpan.FromSeconds(10)) || _mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero || _notice is null)
        {
            Dispose();
            throw new ApiException(500, "HANDS_OFF_GUARD_UNAVAILABLE", "The hands-off notice or the input guard could not start; no input was sent.", new { notice_error = NoticeError });
        }
    }

    /// <summary>Abort from the guard or the caller; the first reason wins.</summary>
    internal void Abort(string reason) => Interlocked.CompareExchange(ref _abortReason, reason, null);

    // ------------------------------------------------------------ transport

    internal void Move(int x, int y)
    {
        ThrowIfAborted();
        if (Transport != CanvasTransport.SystemInput)
            Post(0x0200, IntPtr.Zero, x, y, "move");
        else
            SendMouse(x, y, 0x8000 | 0x4000 | 0x0001, "sendinput-move");
    }

    internal void Click(int x, int y, bool right = false)
    {
        ThrowIfAborted();
        if (Transport != CanvasTransport.SystemInput)
        {
            Post(0x0200, IntPtr.Zero, x, y, "move");
            Post(right ? 0x0204u : 0x0201u, new IntPtr(right ? 2 : 1), x, y, right ? "right-down" : "left-down");
            Thread.Sleep(40);
            Post(right ? 0x0205u : 0x0202u, IntPtr.Zero, x, y, right ? "right-up" : "left-up");
        }
        else
        {
            RequireForeground();
            SendMouse(x, y, 0x8000 | 0x4000 | 0x0001, "sendinput-move");
            SendMouse(x, y, right ? 0x0008u : 0x0002u, right ? "sendinput-right-down" : "sendinput-left-down");
            Thread.Sleep(40);
            SendMouse(x, y, right ? 0x0010u : 0x0004u, right ? "sendinput-right-up" : "sendinput-left-up");
        }
    }

    /// <summary>One key, optionally with Shift. Window messages: posted WM_KEYDOWN/UP to the canvas; Shift is the UI
    /// thread's key state (AttachThreadInput + SetKeyboardState, restored after), never a global key.</summary>
    internal void Key(ushort vk, bool shift = false, bool force = false)
    {
        if (!force)
            ThrowIfAborted();
        if (Transport == CanvasTransport.SystemInput && !force)
        {
            RequireForeground();
            var inputs = new List<NativeInput>();
            if (shift) inputs.Add(NativeInput.Keyboard(0x10, false));
            inputs.Add(NativeInput.Keyboard(vk, false));
            inputs.Add(NativeInput.Keyboard(vk, true));
            if (shift) inputs.Add(NativeInput.Keyboard(0x10, true));
            var sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<NativeInput>());
            Events.Enqueue(new(shift ? "sendinput-shift-key" : "sendinput-key", 0, 0, vk, sent == inputs.Count, Now()));
            if (sent != inputs.Count)
                throw new ApiException(422, "SYNTHESIZED_KEY_INPUT_REJECTED", $"VK 0x{vk:x2}");
            return;
        }
        var scan = MapVirtualKey(vk, 0);
        var down = new IntPtr(1 | (int)(scan << 16));
        var up = new IntPtr(unchecked((int)(1 | (scan << 16) | 0xC0000000)));
        var current = GetCurrentThreadId();
        var attached = shift && _uiThread != 0 && _uiThread != current && AttachThreadInput(current, _uiThread, true);
        var saved = new byte[256];
        try
        {
            if (shift)
            {
                _ = GetKeyboardState(saved);
                var state = (byte[])saved.Clone();
                state[0x10] = 0x80;
                state[0xA0] = 0x80;
                _ = SetKeyboardState(state);
                Events.Enqueue(new("thread-key-state-shift", 0, 0, 0x10, attached, Now()));
            }
            _ = GetClientRect(_canvas, out var area);
            var target = InputTarget((area.Right - area.Left) / 2, (area.Bottom - area.Top) / 2).Handle;
            var a = PostMessage(target, 0x0100, new IntPtr(vk), down);
            Thread.Sleep(30);
            var b = PostMessage(target, 0x0101, new IntPtr(vk), up);
            Events.Enqueue(new(shift ? "posted-shift-key" : "posted-key", 0, 0, vk, a && b, Now()));
            if (shift)
                Thread.Sleep(350);   // the UI thread reads the shared key state while it handles the posted keys
        }
        finally
        {
            if (shift)
            {
                saved[0x10] = 0;
                saved[0xA0] = 0;
                _ = SetKeyboardState(saved);
            }
            if (attached)
                _ = AttachThreadInput(current, _uiThread, false);
        }
    }

    internal bool MainOwnsForeground()
    {
        var foreground = GetForegroundWindow();
        _ = GetWindowThreadProcessId(foreground, out var pid);
        return pid == Environment.ProcessId && (foreground == _main || GetAncestor(foreground, 2) == _main);
    }

    private void RequireForeground()
    {
        if (!MainOwnsForeground())
        {
            var current = GetCurrentThreadId();
            var attached = _uiThread != 0 && AttachThreadInput(current, _uiThread, true);
            try
            {
                _ = BringWindowToTop(_main);
                _ = SetForegroundWindow(_main);
            }
            finally
            {
                if (attached)
                    _ = AttachThreadInput(current, _uiThread, false);
            }
            Thread.Sleep(150);
        }
        if (!MainOwnsForeground())
        {
            Abort("foreground-lost");
            throw new ApiException(422, "ALTIUM_FOREGROUND_REQUIRED", "SystemInput needs the Altium main window in the foreground; it is not.");
        }
    }

    internal void ThrowIfAborted()
    {
        if (AbortReason is { } reason)
            throw new ApiException(409, "HANDS_OFF_INPUT_ABORTED", "Input stopped: " + reason, new { reason, real_input_events = RealInputEvents });
    }

    private void Post(uint message, IntPtr wParam, int x, int y, string kind)
    {
        var (target, tx, ty, _) = InputTarget(x, y);
        var lParam = new IntPtr((ty << 16) | (tx & 0xffff));
        var posted = Transport == CanvasTransport.WindowMessagesSent
            ? SendMessageTimeout(target, message, wParam, lParam, 0x0002, 2000, out _) != IntPtr.Zero
            : PostMessage(target, message, wParam, lParam);
        Events.Enqueue(new(kind, x, y, message, posted, Now()));
        if (!posted)
            throw new ApiException(422, "CANVAS_MESSAGE_NOT_POSTED", kind);
    }

    private void SendMouse(int x, int y, uint flags, string kind)
    {
        var screen = new NativePoint { X = x, Y = y };
        if (!ClientToScreen(_canvas, ref screen))
            throw new ApiException(422, "CANVAS_CLIENT_TO_SCREEN_FAILED", kind);
        var vx = GetSystemMetrics(76);
        var vy = GetSystemMetrics(77);
        var vw = GetSystemMetrics(78);
        var vh = GetSystemMetrics(79);
        var dx = (int)Math.Round((screen.X - vx) * 65535d / Math.Max(1, vw - 1));
        var dy = (int)Math.Round((screen.Y - vy) * 65535d / Math.Max(1, vh - 1));
        var inputs = new[] { NativeInput.Mouse(dx, dy, flags) };
        var sent = SendInput(1, inputs, Marshal.SizeOf<NativeInput>());
        Events.Enqueue(new(kind, x, y, flags, sent == 1, Now()));
        if (sent != 1)
            throw new ApiException(422, "SYNTHESIZED_MOUSE_INPUT_REJECTED", kind);
    }

    /// <summary>The deepest visible child of the canvas under a canvas client point (independent of other
    /// processes' windows on the shared desktop) and the point in that child's client coordinates.</summary>
    internal (IntPtr Handle, int X, int Y, string ClassName) InputTarget(int x, int y)
    {
        var handle = _canvas;
        var point = new NativePoint { X = x, Y = y };
        for (var depth = 0; depth < 8; depth++)
        {
            var child = ChildWindowFromPointEx(handle, point, 0x0001 | 0x0004);   // CWP_SKIPINVISIBLE | CWP_SKIPTRANSPARENT
            if (child == IntPtr.Zero || child == handle)
                break;
            _ = MapWindowPoints(handle, child, ref point, 1);
            handle = child;
        }
        return (handle, point.X, point.Y, ClassOf(handle));
    }

    /// <summary>Main-window facts for evidence: rectangle, minimised, visible process window classes.</summary>
    internal object WindowFacts()
    {
        _ = GetWindowRect(_main, out var rect);
        var classes = ProcessWindows().Where(IsWindowVisible).Select(ClassOf).GroupBy(c => c).Select(g => g.Key + (g.Count() > 1 ? "*" + g.Count() : "")).Take(80).ToArray();
        return new { main_rect = new[] { rect.Left, rect.Top, rect.Right, rect.Bottom }, main_minimised = IsIconic(_main), visible_classes = classes };
    }

    /// <summary>The real cursor in canvas client coordinates (evidence: does Altium follow the messages or the cursor?).</summary>
    internal (int X, int Y) CursorInClient()
    {
        _ = GetCursorPos(out var point);
        _ = ScreenToClient(_canvas, ref point);
        return (point.X, point.Y);
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // ------------------------------------------------------------ guard + notice

    private void GuardThread()
    {
        try
        {
            var module = GetModuleHandle(null);
            _mouseProc = (int code, IntPtr wParam, ref MouseHookData data) =>
            {
                if (code >= 0 && (data.Flags & 0x3) == 0)   // LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED absent: a real event
                {
                    Interlocked.Increment(ref _realEvents);
                    Abort("real-mouse-input");
                }
                return CallNextHookEx(IntPtr.Zero, code, wParam, ref data);
            };
            _keyboardProc = (int code, IntPtr wParam, ref KeyboardHookData data) =>
            {
                if (code >= 0 && (data.Flags & 0x12) == 0)   // LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED absent: a real event
                {
                    Interlocked.Increment(ref _realEvents);
                    Abort("real-keyboard-input");
                }
                return CallNextHookEx(IntPtr.Zero, code, wParam, ref data);
            };
            _mouseHook = SetWindowsHookEx(14, _mouseProc, module, 0);
            _keyboardHook = SetWindowsHookEx(13, _keyboardProc, module, 0);
            _notice = BuildNotice();
            _notice.Shown += (_, _) => _guardReady.Set();
            Application.Run(_notice);
        }
        catch (Exception error)
        {
            NoticeError = error.GetBaseException().Message;
            _guardReady.Set();
        }
        finally
        {
            if (_mouseHook != IntPtr.Zero) _ = UnhookWindowsHookEx(_mouseHook);
            if (_keyboardHook != IntPtr.Zero) _ = UnhookWindowsHookEx(_keyboardHook);
        }
    }

    private Form BuildNotice()
    {
        var form = new NoticeForm { Text = "etch", FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, TopMost = true, ShowInTaskbar = false, BackColor = Color.FromArgb(255, 196, 0), Padding = new Padding(8) };
        var label = new Label { Text = NoticeText, AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), ForeColor = Color.Black };
        var stop = new Button { Text = "Stop", Dock = DockStyle.Right, Width = 80, BackColor = Color.White };
        stop.Click += (_, _) => Abort("stop-button");
        form.Controls.Add(label);
        form.Controls.Add(stop);
        form.Size = new Size(620, 52);
        // Above the canvas (title/menu area of the main window), never over a click point.
        _ = GetWindowRect(_main, out var main);
        var canvasTop = new NativePoint { X = 0, Y = 0 };
        _ = ClientToScreen(_canvas, ref canvasTop);
        var x = main.Left + Math.Max(0, (main.Right - main.Left - form.Width) / 2);
        var y = Math.Max(main.Top, canvasTop.Y - form.Height - 4);
        form.Location = new System.Drawing.Point(x, y);
        NoticeBounds = new Rectangle(form.Location, form.Size);
        return form;
    }

    private sealed class NoticeForm : Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var value = base.CreateParams;
                value.ExStyle |= 0x08000000 | 0x00000008 | 0x00000080;   // WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW
                return value;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            if (_notice is { IsHandleCreated: true } notice)
                notice.BeginInvoke(new Action(() => notice.Close()));
        }
        catch (Exception) { /* already closed */ }
        _ = _guardThread.Join(TimeSpan.FromSeconds(5));
        if (Transport == CanvasTransport.SystemInput)
            _ = SetCursorPos(_cursorBefore.X, _cursorBefore.Y);
        if (_foregroundBefore != IntPtr.Zero && GetForegroundWindow() != _foregroundBefore && IsWindow(_foregroundBefore))
            _ = SetForegroundWindow(_foregroundBefore);
        Interlocked.Decrement(ref _active);
    }

    /// <summary>Restoration evidence: cursor and foreground before/after.</summary>
    internal object Restoration()
    {
        _ = GetCursorPos(out var now);
        return new
        {
            cursor_before = new[] { _cursorBefore.X, _cursorBefore.Y },
            cursor_after = new[] { now.X, now.Y },
            cursor_restored = now.X == _cursorBefore.X && now.Y == _cursorBefore.Y,
            foreground_restored = GetForegroundWindow() == _foregroundBefore
        };
    }

    // ------------------------------------------------------------ canvas + status bar

    /// <summary>The largest visible process-owned <c>TPCBView_GraphicalForm</c> (the active PCB canvas).</summary>
    internal static CanvasWindowInfo ResolveCanvas(IntPtr main)
    {
        if (main == IntPtr.Zero || !IsWindow(main))
            throw new ApiException(422, "ALTIUM_MAIN_WINDOW_UNAVAILABLE", "The native main HWND is unavailable.");
        var found = new List<CanvasWindowInfo>();
        foreach (var handle in ProcessWindows())
        {
            if (!IsWindowVisible(handle) || !ClassOf(handle).Equals("TPCBView_GraphicalForm", StringComparison.OrdinalIgnoreCase))
                continue;
            _ = GetClientRect(handle, out var rect);
            if (rect.Right - rect.Left >= 100 && rect.Bottom - rect.Top >= 100)
                found.Add(new(handle, ClassOf(handle), rect.Right - rect.Left, rect.Bottom - rect.Top));
        }
        var ordered = found.DistinctBy(value => value.Handle).OrderByDescending(value => value.Width * value.Height).ToArray();
        if (ordered.Length == 0)
            throw new ApiException(422, "PCB_CANVAS_WINDOW_NOT_FOUND", "No visible process-owned PCB canvas window.");
        if (ordered.Length > 1 && ordered[0].Width * ordered[0].Height == ordered[1].Width * ordered[1].Height)
            throw new ApiException(422, "PCB_CANVAS_WINDOW_AMBIGUOUS", "More than one PCB canvas has the largest client area.");
        return ordered[0];
    }

    /// <summary>Status-bar panel texts of this process (in-process WM_GETTEXT / SB_GETTEXTW with a timeout).</summary>
    internal static List<string> StatusTexts()
    {
        var texts = new List<string>();
        foreach (var handle in ProcessWindows())
        {
            var cls = ClassOf(handle);
            if (!IsWindowVisible(handle) || cls.IndexOf("status", StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            var own = WindowText(handle);
            if (own.Length > 0)
                texts.Add(cls + ":" + own);
            if (SendMessageTimeout(handle, 0x0406, IntPtr.Zero, IntPtr.Zero, 2, 200, out var parts) == IntPtr.Zero)   // SB_GETPARTS
                continue;
            for (var i = 0; i < Math.Min(32, (int)parts); i++)
            {
                if (SendMessageTimeout(handle, 0x040C, new IntPtr(i), IntPtr.Zero, 2, 200, out var length) == IntPtr.Zero)   // SB_GETTEXTLENGTHW
                    continue;
                var size = ((int)length & 0xffff) + 1;
                if (size <= 1 || size > 2048)
                    continue;
                var buffer = Marshal.AllocHGlobal(size * 2);
                try
                {
                    if (SendMessageTimeout(handle, 0x040D, new IntPtr(i), buffer, 2, 200, out _) != IntPtr.Zero)   // SB_GETTEXTW
                        texts.Add(cls + "[" + i + "]:" + Marshal.PtrToStringUni(buffer));
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        return texts.Select(text => text.Length > 200 ? text[..200] : text).Distinct().Take(40).ToList();
    }

    private static List<IntPtr> ProcessWindows()
    {
        var all = new List<IntPtr>();
        _ = EnumWindows((root, ignored) =>
        {
            _ = GetWindowThreadProcessId(root, out var pid);
            if (pid != Environment.ProcessId)
                return true;
            all.Add(root);
            _ = EnumChildWindows(root, (child, unused) => { all.Add(child); return true; }, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
        return all;
    }

    private static string ClassOf(IntPtr handle)
    {
        var text = new StringBuilder(256);
        _ = GetClassName(handle, text, text.Capacity);
        return text.ToString();
    }

    private static string WindowText(IntPtr handle)
    {
        var text = new StringBuilder(512);
        if (SendMessageTimeout(handle, 0x000D, new IntPtr(text.Capacity), text, 2, 200, out _) == IntPtr.Zero)
            return "";
        return text.ToString();
    }

    // ------------------------------------------------------------ interop

    private delegate IntPtr MouseHookProc(int code, IntPtr wParam, ref MouseHookData data);
    private delegate IntPtr KeyboardHookProc(int code, IntPtr wParam, ref KeyboardHookData data);

    [StructLayout(LayoutKind.Sequential)] private struct MouseHookData { public NativePoint Point; public uint MouseData; public uint Flags; public uint Time; public IntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardHookData { public uint VirtualKey; public uint ScanCode; public uint Flags; public uint Time; public IntPtr ExtraInfo; }
    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr value);

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public NativeInputUnion Data;
        internal static NativeInput Mouse(int x, int y, uint flags) => new() { Type = 0, Data = new NativeInputUnion { Mouse = new MouseInput { X = x, Y = y, Flags = flags } } };
        internal static NativeInput Keyboard(ushort key, bool up) => new() { Type = 1, Data = new NativeInputUnion { Keyboard = new KeyboardInput { VirtualKey = key, Flags = up ? 0x0002u : 0u } } };
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X; public int Y; public uint MouseData; public uint Flags; public uint Time; public IntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort VirtualKey; public ushort ScanCode; public uint Flags; public uint Time; public IntPtr ExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr handle, uint message, IntPtr wParam, StringBuilder lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr handle, ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr handle, ref NativePoint point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr handle);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool value);
    [DllImport("user32.dll")] private static extern bool GetKeyboardState(byte[] state);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] state);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int hook, MouseHookProc callback, IntPtr module, uint threadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int hook, KeyboardHookProc callback, IntPtr module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, ref MouseHookData data);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, ref KeyboardHookData data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr handle, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr ChildWindowFromPointEx(IntPtr parent, NativePoint point, uint flags);
    [DllImport("user32.dll")] private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref NativePoint point, uint count);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr value);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder value, int count);
}
