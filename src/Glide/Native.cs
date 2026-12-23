using System.Runtime.InteropServices;
using System.Text;

namespace Glide;

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }
    [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int W, H; }
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public int mouseData; public uint dwFlags, time; public nuint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nuint dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public INPUTUNION u; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
    [StructLayout(LayoutKind.Sequential)] public struct CURSORINFO { public int cbSize, flags; public nint hCursor; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] public struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public nint hbmMask, hbmColor; }
    [StructLayout(LayoutKind.Sequential)] public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public nuint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nuint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    public delegate bool MonitorEnumProc(nint h, nint dc, ref RECT r, nint data);
    public delegate bool EnumWindowsProc(nint h, nint l);
    public delegate nint HookProc(int code, nint w, nint l);

    [DllImport("user32", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32", SetLastError = true)] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32", SetLastError = true)] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32")] public static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorEnumProc cb, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(nint h, ref MONITORINFOEX mi);
    [DllImport("user32")] public static extern nint MonitorFromWindow(nint h, uint flags);
    [DllImport("shcore")] public static extern int GetDpiForMonitor(nint h, int type, out uint x, out uint y);
    [DllImport("user32")] public static extern nint WindowFromPoint(POINT p);
    [DllImport("user32")] public static extern nint GetAncestor(nint h, uint flags);
    [DllImport("user32")] public static extern nint GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(nint h);
    [DllImport("user32")] public static extern bool ShowWindow(nint h, int cmd);
    [DllImport("user32")] public static extern bool IsIconic(nint h);
    [DllImport("user32")] public static extern bool IsWindowVisible(nint h);
    [DllImport("user32")] public static extern bool GetWindowRect(nint h, out RECT r);
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetWindowText(nint h, StringBuilder sb, int max);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetClassName(nint h, StringBuilder sb, int max);
    [DllImport("user32")] public static extern bool EnumWindows(EnumWindowsProc cb, nint l);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] public static extern nint GetWindowLongPtr(nint h, int i);
    [DllImport("user32")] public static extern bool SetWindowPos(nint h, nint after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32", SetLastError = true)] public static extern bool SetWindowDisplayAffinity(nint h, uint a);
    [DllImport("user32")] public static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32")] public static extern bool GetIconInfo(nint h, out ICONINFO ii);
    [DllImport("user32")] public static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int w, int h, uint step, nint brush, uint flags);
    [DllImport("user32")] public static extern short VkKeyScanEx(char c, nint layout);
    [DllImport("user32")] public static extern uint MapVirtualKeyEx(uint code, uint type, nint layout);
    [DllImport("user32")] public static extern nint GetKeyboardLayout(uint tid);
    [DllImport("user32")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32", SetLastError = true)] public static extern nint SetWindowsHookEx(int id, HookProc cb, nint mod, uint tid);
    [DllImport("user32")] public static extern bool UnhookWindowsHookEx(nint h);
    [DllImport("user32")] public static extern nint CallNextHookEx(nint h, int code, nint w, nint l);
    [DllImport("user32", SetLastError = true)] public static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32")] public static extern bool CloseDesktop(nint h);
    [DllImport("user32")] public static extern nint GetDC(nint h);
    [DllImport("user32")] public static extern int ReleaseDC(nint h, nint dc);
    [DllImport("user32", SetLastError = true)] public static extern bool UpdateLayeredWindow(nint h, nint dst, ref POINT pos, ref SIZE size, nint src, ref POINT srcPos, int key, ref BLENDFUNCTION bf, int flags);
    [DllImport("gdi32")] public static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] public static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] public static extern nint SelectObject(nint dc, nint o);
    [DllImport("gdi32")] public static extern bool DeleteObject(nint o);
    [DllImport("gdi32", SetLastError = true)] public static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("dwmapi")] public static extern int DwmGetWindowAttribute(nint h, int a, out int v, int size);
    [DllImport("dwmapi")] public static extern int DwmSetWindowAttribute(nint h, int a, ref int v, int size);
    [DllImport("kernel32", SetLastError = true)] public static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32")] public static extern bool CloseHandle(nint h);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(nint h, uint f, StringBuilder sb, ref int n);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] public static extern nint GetModuleHandle(string? n);
    [DllImport("advapi32", SetLastError = true)] public static extern bool OpenProcessToken(nint p, uint access, out nint tok);
    [DllImport("advapi32", SetLastError = true)] public static extern bool GetTokenInformation(nint tok, int cls, nint buf, int len, out int ret);
    [DllImport("advapi32")] public static extern nint GetSidSubAuthority(nint sid, uint i);
    [DllImport("advapi32")] public static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("winmm")] public static extern uint timeBeginPeriod(uint ms);

    public const uint GA_ROOT = 2;

    public static string Title(nint h) { var sb = new StringBuilder(256); GetWindowText(h, sb, 256); return sb.ToString(); }
    public static string Class(nint h) { var sb = new StringBuilder(128); GetClassName(h, sb, 128); return sb.ToString(); }
    public static uint Pid(nint h) { GetWindowThreadProcessId(h, out var p); return p; }

    public static string ProcessName(uint pid)
    {
        var p = OpenProcess(0x1000, false, pid);
        if (p == 0) return "?";
        try { var sb = new StringBuilder(520); int n = 520; return QueryFullProcessImageName(p, 0, sb, ref n) ? Path.GetFileName(sb.ToString()) : "?"; }
        finally { CloseHandle(p); }
    }

    /// <summary>Windows integrity level (0x2000 medium, 0x3000 high/admin). Null when it cannot be read.</summary>
    public static int? Integrity(uint pid)
    {
        var p = OpenProcess(0x1000, false, pid);
        if (p == 0) return null;
        try
        {
            if (!OpenProcessToken(p, 8, out var tok)) return null;
            try
            {
                GetTokenInformation(tok, 25, 0, 0, out int len);
                if (len <= 0) return null;
                var buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (!GetTokenInformation(tok, 25, buf, len, out _)) return null;
                    var sid = Marshal.ReadIntPtr(buf);
                    int cnt = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(cnt - 1)));
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(tok); }
        }
        finally { CloseHandle(p); }
    }

    /// <summary>False when the lock screen or a UAC prompt owns the input desktop: Windows drops all injected input then.</summary>
    public static bool InputDesktopAvailable()
    {
        var d = OpenInputDesktop(0, false, 0x0100 /*DESKTOP_SWITCHDESKTOP*/);
        if (d == 0) return false;
        CloseDesktop(d);
        return true;
    }
}
