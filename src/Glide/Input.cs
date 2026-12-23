using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Glide;

internal enum MouseBtn { Left, Right, Middle }

/// <summary>A failure with a stable code: shown to the user, logged and returned to the model.</summary>
internal sealed class ActionError(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Watches the real Windows input stream. This is the proof that an injected click was accepted by Windows,
/// and it detects the emergency stop (Esc twice).
/// </summary>
internal sealed class InputWatcher : IDisposable
{
    readonly Thread _thread;
    readonly ManualResetEventSlim _ready = new();
    ApplicationContext? _ctx;
    Native.HookProc? _mouse, _keys;
    long _lastEsc;
    int _downs, _ups, _moves, _keyDowns, _wheels;

    public bool Active { get; private set; }
    public int Downs => Volatile.Read(ref _downs);
    public int Ups => Volatile.Read(ref _ups);
    public int Moves => Volatile.Read(ref _moves);
    public int KeyDowns => Volatile.Read(ref _keyDowns);
    public int Wheels => Volatile.Read(ref _wheels);
    public Point LastDown { get; private set; }
    public Point LastMove { get; private set; }
    public event Action? EmergencyStop;

    public InputWatcher()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "GlideInputWatcher", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(3000);
    }

    void Run()
    {
        var mod = Native.GetModuleHandle(null);
        _mouse = MouseHook; _keys = KeyHook;
        var h1 = Native.SetWindowsHookEx(14, _mouse, mod, 0);
        var h2 = Native.SetWindowsHookEx(13, _keys, mod, 0);
        Active = h1 != 0;
        if (h1 == 0 || h2 == 0) Log.Warn($"Invoercontrole beperkt beschikbaar (Windows-fout {Marshal.GetLastWin32Error()}).");
        _ctx = new ApplicationContext();
        _ready.Set();
        Application.Run(_ctx);
        if (h1 != 0) Native.UnhookWindowsHookEx(h1);
        if (h2 != 0) Native.UnhookWindowsHookEx(h2);
    }

    nint MouseHook(int code, nint w, nint l)
    {
        if (code >= 0)
        {
            var m = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(l);
            if (m.dwExtraInfo == InputController.Tag)
                switch ((int)w)
                {
                    case 0x200: LastMove = new(m.pt.X, m.pt.Y); Interlocked.Increment(ref _moves); break;
                    case 0x201 or 0x204 or 0x207: LastDown = new(m.pt.X, m.pt.Y); Interlocked.Increment(ref _downs); break;
                    case 0x202 or 0x205 or 0x208: Interlocked.Increment(ref _ups); break;
                    case 0x20A or 0x20E: Interlocked.Increment(ref _wheels); break;
                }
        }
        return Native.CallNextHookEx(0, code, w, l);
    }

    nint KeyHook(int code, nint w, nint l)
    {
        if (code >= 0 && ((int)w == 0x100 || (int)w == 0x104))
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(l);
            if (k.dwExtraInfo == InputController.Tag) Interlocked.Increment(ref _keyDowns);
            else if (k.vkCode == 0x1B)
            {
                long now = Environment.TickCount64;
                if (now - _lastEsc is > 40 and < 600) { _lastEsc = 0; ThreadPool.QueueUserWorkItem(_ => EmergencyStop?.Invoke()); }
                else _lastEsc = now;
            }
        }
        return Native.CallNextHookEx(0, code, w, l);
    }

    public void Dispose() { _ctx?.ExitThread(); _ready.Dispose(); }
}

/// <summary>Real mouse and keyboard input through SendInput. All coordinates are physical virtual-desktop pixels.</summary>
internal sealed class InputController(InputWatcher watcher)
{
    public static readonly nuint Tag = 0x474C4944; // "GLID"
    readonly HashSet<MouseBtn> _heldButtons = [];
    readonly HashSet<ushort> _heldKeys = [];
    readonly object _gate = new();
    public int PointerMs { get; set; } = 140;
    public InputWatcher Watcher => watcher;

    // ---- low level -------------------------------------------------------

    static void Send(params Native.INPUT[] inputs)
    {
        int size = Marshal.SizeOf<Native.INPUT>();
        uint n = Native.SendInput((uint)inputs.Length, inputs, size);
        if (n == 0)
        {
            // Nothing was inserted, so one retry can never cause a double click.
            Thread.Sleep(60);
            n = Native.SendInput((uint)inputs.Length, inputs, size);
        }
        if (n != inputs.Length)
        {
            int err = Marshal.GetLastWin32Error();
            if (!Native.InputDesktopAvailable())
                throw new ActionError("desktop_locked", "Windows accepteert nu geen invoer: het scherm is vergrendeld of er staat een UAC-venster open.");
            throw new ActionError("input_rejected", $"Windows weigerde de invoer ({n}/{inputs.Length} geaccepteerd, fout {err}).");
        }
    }

    static Native.INPUT Mouse(uint flags, int x = 0, int y = 0, int data = 0) =>
        new() { type = 0, u = new() { mi = new() { dx = x, dy = y, mouseData = data, dwFlags = flags, dwExtraInfo = Tag } } };

    static Native.INPUT Key(ushort vk, ushort scan, uint flags) =>
        new() { type = 1, u = new() { ki = new() { wVk = vk, wScan = scan, dwFlags = flags, dwExtraInfo = Tag } } };

    static Native.INPUT AbsMove(Point p)
    {
        int vx = Native.GetSystemMetrics(76), vy = Native.GetSystemMetrics(77), vw = Native.GetSystemMetrics(78), vh = Native.GetSystemMetrics(79);
        // Smallest 16-bit value that Windows floors back to exactly this pixel.
        static int N(int v, int size) => (int)(((long)v * 65536 + size - 1) / size);
        return Mouse(0x8000 | 0x4000 | 0x0001, N(p.X - vx, vw), N(p.Y - vy, vh));
    }

    public static Point Position()
    {
        return Native.GetCursorPos(out var p) ? new(p.X, p.Y) : throw new ActionError("desktop_locked", "Windows geeft de muispositie niet vrij; het scherm is mogelijk vergrendeld.");
    }

    static async Task Wait(double ms, CancellationToken ct)
    {
        // Task.Delay is too coarse for drawing; short waits spin on a precise clock.
        if (ms >= 20) { await Task.Delay((int)ms, ct); return; }
        long end = Stopwatch.GetTimestamp() + (long)(ms * Stopwatch.Frequency / 1000);
        while (Stopwatch.GetTimestamp() < end) { ct.ThrowIfCancellationRequested(); Thread.Sleep(ms > 3 ? 1 : 0); }
    }

    // ---- mouse -----------------------------------------------------------

    /// <summary>Moves the pointer and proves it arrived. Falls back to SetCursorPos for the last pixels.</summary>
    public async Task MoveTo(Point p, CancellationToken ct, int? ms = null)
    {
        var from = Position();
        double dist = Math.Sqrt(Math.Pow(p.X - from.X, 2) + Math.Pow(p.Y - from.Y, 2));
        int dur = dist < 3 ? 0 : (int)Math.Min(ms ?? PointerMs, 40 + dist / 4);
        int steps = Math.Max(1, dur / 8);
        for (int i = 1; i < steps; i++)
        {
            double t = (double)i / steps; t = t * t * (3 - 2 * t);
            Send(AbsMove(new((int)Math.Round(from.X + (p.X - from.X) * t), (int)Math.Round(from.Y + (p.Y - from.Y) * t))));
            await Wait(8, ct);
        }
        Send(AbsMove(p));
        await Confirm(p, ct);
    }

    static async Task Confirm(Point p, CancellationToken ct)
    {
        for (int i = 0; i < 12; i++) { if (Position() == p) return; await Wait(4, ct); }
        Native.SetCursorPos(p.X, p.Y);
        for (int i = 0; i < 12; i++) { if (Position() == p) return; await Wait(4, ct); }
        var at = Position();
        if (Math.Abs(at.X - p.X) <= 1 && Math.Abs(at.Y - p.Y) <= 1) return;
        throw new ActionError("cursor_mismatch", $"De muis staat op {at.X},{at.Y} in plaats van {p.X},{p.Y}. Er is niet geklikt. Een ander programma of een spel houdt de muis mogelijk vast.");
    }

    static (uint down, uint up) Flags(MouseBtn b)
    {
        if (Native.GetSystemMetrics(23) != 0) b = b switch { MouseBtn.Left => MouseBtn.Right, MouseBtn.Right => MouseBtn.Left, _ => b }; // swapped buttons
        return b switch { MouseBtn.Left => (2u, 4u), MouseBtn.Right => (8u, 16u), _ => (32u, 64u) };
    }

    public void Down(MouseBtn b) { Send(Mouse(Flags(b).down)); lock (_gate) _heldButtons.Add(b); }
    public void Up(MouseBtn b) { Send(Mouse(Flags(b).up)); lock (_gate) _heldButtons.Remove(b); }

    public async Task Click(MouseBtn b, int count, CancellationToken ct)
    {
        for (int i = 0; i < count; i++)
        {
            Down(b);
            try { await Wait(35, CancellationToken.None); } finally { Up(b); }
            if (i + 1 < count) await Wait(70, ct);
        }
    }

    /// <summary>Draws one continuous line with the button held. The pointer passes every few pixels so curves stay smooth.</summary>
    public async Task Stroke(IReadOnlyList<Point> pts, MouseBtn b, double pixelsPerSecond, CancellationToken ct)
    {
        await MoveTo(pts[0], ct, 60);
        await Wait(25, ct);
        Down(b);
        try
        {
            await Wait(25, ct);
            const double step = 5;
            for (int i = 1; i < pts.Count; i++)
            {
                Point a = pts[i - 1], z = pts[i];
                double d = Math.Sqrt(Math.Pow(z.X - a.X, 2) + Math.Pow(z.Y - a.Y, 2));
                int n = Math.Max(1, (int)Math.Ceiling(d / step));
                for (int k = 1; k <= n; k++)
                {
                    Send(AbsMove(new((int)Math.Round(a.X + (z.X - a.X) * (double)k / n), (int)Math.Round(a.Y + (z.Y - a.Y) * (double)k / n))));
                    await Wait(Math.Max(1.5, d / n / pixelsPerSecond * 1000), ct);
                }
            }
            await Confirm(pts[^1], ct);
            await Wait(30, ct);
        }
        finally { Up(b); }
        await Wait(15, ct);
    }

    public async Task Scroll(int notchesY, int notchesX, CancellationToken ct)
    {
        for (int i = 0; i < Math.Abs(notchesY); i++) { Send(Mouse(0x0800, data: 120 * Math.Sign(notchesY))); await Wait(22, ct); }
        for (int i = 0; i < Math.Abs(notchesX); i++) { Send(Mouse(0x1000, data: 120 * Math.Sign(notchesX))); await Wait(22, ct); }
    }

    /// <summary>Relative movement for games that capture the pointer.</summary>
    public async Task MoveRelative(int dx, int dy, int ms, CancellationToken ct)
    {
        int steps = Math.Max(1, ms / 10), doneX = 0, doneY = 0;
        for (int i = 1; i <= steps; i++)
        {
            int tx = dx * i / steps, ty = dy * i / steps;
            Send(Mouse(1, tx - doneX, ty - doneY)); doneX = tx; doneY = ty;
            await Wait(10, ct);
        }
    }

    // ---- keyboard --------------------------------------------------------

    static readonly Dictionary<string, ushort> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12, ["win"] = 0x5B, ["windows"] = 0x5B, ["meta"] = 0x5B, ["cmd"] = 0x5B,
        ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B, ["space"] = 0x20, ["spatie"] = 0x20, ["backspace"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27, ["arrowup"] = 0x26, ["arrowdown"] = 0x28, ["arrowleft"] = 0x25, ["arrowright"] = 0x27,
        ["capslock"] = 0x14, ["printscreen"] = 0x2C, ["menu"] = 0x5D, ["plus"] = 0xBB, ["minus"] = 0xBD, ["comma"] = 0xBC, ["period"] = 0xBE,
        ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["mute"] = 0xAD, ["playpause"] = 0xB3, ["nexttrack"] = 0xB0, ["prevtrack"] = 0xB1,
    };
    static readonly HashSet<ushort> Extended = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2C, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB3];

    static nint Layout() => Native.GetKeyboardLayout(Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _));

    public static List<ushort> ParseKeys(string combo)
    {
        var keys = new List<ushort>();
        var s = combo.Trim();
        // "ctrl++" means Ctrl and the plus key.
        var parts = (s.EndsWith("++") ? s[..^2] + "+plus" : s == "+" ? "plus" : s).Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
        {
            if (Named.TryGetValue(p, out var vk)) { keys.Add(vk); continue; }
            if (p.Length is 2 or 3 && (p[0] is 'f' or 'F') && int.TryParse(p[1..], out int f) && f is >= 1 and <= 24) { keys.Add((ushort)(0x70 + f - 1)); continue; }
            if (p.Length == 1)
            {
                short r = Native.VkKeyScanEx(char.ToLowerInvariant(p[0]), Layout());
                if (r != -1 && (r >> 8 & 6) == 0)
                {
                    if ((r >> 8 & 1) != 0 && !keys.Contains(0x10)) keys.Add(0x10);
                    keys.Add((ushort)(r & 0xFF));
                    continue;
                }
            }
            throw new ActionError("unknown_key", $"Onbekende toets '{p}' in '{combo}'.");
        }
        return keys.Count > 0 ? keys : throw new ActionError("unknown_key", "Geen toets opgegeven.");
    }

    static Native.INPUT VkInput(ushort vk, bool up)
    {
        // Scan codes as well: games read those instead of virtual keys.
        ushort scan = (ushort)Native.MapVirtualKeyEx(vk, 0, Layout());
        return Key(vk, scan, (up ? 2u : 0u) | (Extended.Contains(vk) ? 1u : 0u));
    }

    public void KeyDown(ushort vk) { Send(VkInput(vk, false)); lock (_gate) _heldKeys.Add(vk); }
    public void KeyUp(ushort vk) { Send(VkInput(vk, true)); lock (_gate) _heldKeys.Remove(vk); }

    public async Task Press(List<ushort> keys, int holdMs, CancellationToken ct)
    {
        var down = new Stack<ushort>();
        try
        {
            foreach (var k in keys) { KeyDown(k); down.Push(k); await Wait(12, ct); }
            await Wait(Math.Max(25, holdMs), ct);
        }
        finally { while (down.TryPop(out var k)) KeyUp(k); }
    }

    public async Task Type(string text, CancellationToken ct)
    {
        foreach (var ch in text.ReplaceLineEndings("\n"))
        {
            ct.ThrowIfCancellationRequested();
            if (ch == '\n') { Send(VkInput(0x0D, false), VkInput(0x0D, true)); await Wait(15, ct); }
            else if (ch == '\t') Send(VkInput(0x09, false), VkInput(0x09, true));
            else Send(Key(0, ch, 4), Key(0, ch, 4 | 2));
            await Wait(4, ct);
        }
    }

    /// <summary>Lets go of everything Glide is holding. Safe to call at any time.</summary>
    public void ReleaseAll()
    {
        MouseBtn[] b; ushort[] k;
        lock (_gate) { b = [.. _heldButtons]; k = [.. _heldKeys]; }
        foreach (var x in b) try { Up(x); } catch (ActionError e) { Log.Warn(e.Message); }
        foreach (var x in k) try { KeyUp(x); } catch (ActionError e) { Log.Warn(e.Message); }
    }
}
