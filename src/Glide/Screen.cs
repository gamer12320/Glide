using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Glide;

internal sealed record MonitorInfo(int Number, string Device, Rectangle Bounds, uint Dpi, bool Primary)
{
    public int ScalePercent => (int)Math.Round(Dpi / 96.0 * 100);

    /// <summary>Always asks Windows again: resolution, layout and scaling can change while Glide runs.</summary>
    public static List<MonitorInfo> All()
    {
        var raw = new List<(string dev, Rectangle b, uint dpi, bool prim)>();
        Native.EnumDisplayMonitors(0, 0, (nint h, nint _, ref Native.RECT r, nint _) =>
        {
            var mi = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>(), szDevice = "" };
            if (Native.GetMonitorInfo(h, ref mi))
            {
                uint dpi = 96;
                try { if (Native.GetDpiForMonitor(h, 0, out var x, out _) == 0) dpi = x; } catch (DllNotFoundException) { } catch (EntryPointNotFoundException) { }
                raw.Add((mi.szDevice, mi.rcMonitor.ToRectangle(), dpi, (mi.dwFlags & 1) != 0));
            }
            return true;
        }, 0);
        // Number 1 is always the primary monitor, the rest from left to right.
        return raw.OrderByDescending(m => m.prim).ThenBy(m => m.b.Left).ThenBy(m => m.b.Top)
            .Select((m, i) => new MonitorInfo(i + 1, m.dev, m.b, m.dpi, m.prim)).ToList();
    }

    public static MonitorInfo? ForWindow(nint hwnd, List<MonitorInfo> all)
    {
        if (hwnd == 0) return null;
        var mi = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>(), szDevice = "" };
        var h = Native.MonitorFromWindow(hwnd, 2);
        return h != 0 && Native.GetMonitorInfo(h, ref mi) ? all.FirstOrDefault(m => m.Device == mi.szDevice && m.Bounds == mi.rcMonitor.ToRectangle()) : null;
    }
}

internal readonly record struct WindowRef(nint Hwnd, Rectangle Bounds);

/// <summary>
/// One image the model has received, with everything needed to translate a point in that image back to a physical pixel:
/// the monitor, the captured rectangle, the image size and what was on screen at that moment.
/// </summary>
internal sealed class Frame
{
    public required int Id { get; init; }
    public required MonitorInfo Monitor { get; init; }
    /// <summary>Captured rectangle in physical virtual-desktop pixels.</summary>
    public required Rectangle Source { get; init; }
    public required int ImageW { get; init; }
    /// <summary>Height of the screen part; the label strip sits below it.</summary>
    public required int ImageH { get; init; }
    public required int StripH { get; init; }
    public required byte[] Gray { get; init; }
    public required byte[] Jpeg { get; init; }
    public required List<WindowRef> Windows { get; init; }
    public DateTime SentAt { get; set; }
    /// <summary>The view moved without the model asking for it (active window went to another monitor).</summary>
    public bool AutoSwitched { get; init; }

    public bool SameView(Frame o) => o.Source == Source && o.Monitor.Device == Monitor.Device;

    /// <summary>Normalised model coordinates (0–999, 1000 is accepted) to a physical pixel. Null when the point lies in the label strip.</summary>
    public Point? ToScreen(double nx, double ny)
    {
        double ix = Math.Min((nx + 0.5) / 1000.0, 0.999999) * ImageW;
        double iy = Math.Min((ny + 0.5) / 1000.0, 0.999999) * (ImageH + StripH);
        if (iy >= ImageH + 2) return null;
        iy = Math.Min(iy, ImageH - 0.001);
        int x = Source.Left + (int)(ix * Source.Width / ImageW);
        int y = Source.Top + (int)(iy * Source.Height / ImageH);
        return new Point(Math.Clamp(x, Source.Left, Source.Right - 1), Math.Clamp(y, Source.Top, Source.Bottom - 1));
    }

    public Point ToImage(Point screen) => new(
        Math.Clamp((int)((screen.X - Source.Left + 0.5) * ImageW / Source.Width), 0, ImageW - 1),
        Math.Clamp((int)((screen.Y - Source.Top + 0.5) * ImageH / Source.Height), 0, ImageH - 1));

    /// <summary>Share of clearly different pixels around a point (image pixels), 0..1.</summary>
    public static double PatchChange(byte[] a, byte[] b, int w, int h, Point c, int radius)
    {
        int x0 = Math.Max(0, c.X - radius), x1 = Math.Min(w, c.X + radius + 1), y0 = Math.Max(0, c.Y - radius), y1 = Math.Min(h, c.Y + radius + 1);
        int n = 0, diff = 0;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++) { n++; if (Math.Abs(a[y * w + x] - b[y * w + x]) > 40) diff++; }
        return n == 0 ? 0 : (double)diff / n;
    }

    public static double TotalChange(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return 1;
        int diff = 0, n = 0;
        for (int i = 0; i < a.Length; i += 3) { n++; if (Math.Abs(a[i] - b[i]) > 24) diff++; }
        return n == 0 ? 0 : (double)diff / n;
    }
}

internal sealed class ScreenCapture
{
    int _next;
    public int MaxWidth { get; set; } = 1600;
    public long JpegQuality { get; set; } = 82;
    const int Strip = 24;

    /// <summary>Raw copy of a screen rectangle, scaled to the image size.</summary>
    static Bitmap Grab(Rectangle src, int w, int h, bool cursor, out byte[] gray)
    {
        using var full = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(full))
        {
            var dst = g.GetHdc();
            var scr = Native.GetDC(0);
            try
            {
                const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
                if (!Native.BitBlt(dst, 0, 0, src.Width, src.Height, scr, src.Left, src.Top, SRCCOPY | CAPTUREBLT))
                    throw new InvalidOperationException($"Schermopname mislukt (Windows-fout {Marshal.GetLastWin32Error()}). Het scherm is mogelijk vergrendeld.");
            }
            finally { Native.ReleaseDC(0, scr); g.ReleaseHdc(dst); }
        }
        var img = Scale(full, w, h);
        gray = ToGray(img);
        if (cursor) DrawCursor(img, src, w, h);
        return img;
    }

    static Bitmap Scale(Bitmap full, int w, int h)
    {
        var img = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(img);
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.InterpolationMode = full.Width == w && full.Height == h ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBilinear;
        g.DrawImage(full, new Rectangle(0, 0, w, h), 0, 0, full.Width, full.Height, GraphicsUnit.Pixel);
        return img;
    }

    static void DrawCursor(Bitmap img, Rectangle src, int w, int h)
    {
        var ci = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref ci) || (ci.flags & 1) == 0 || ci.hCursor == 0 || !src.Contains(ci.pt.X, ci.pt.Y)) return;
        int hx = 0, hy = 0;
        if (Native.GetIconInfo(ci.hCursor, out var ii))
        {
            hx = ii.xHotspot; hy = ii.yHotspot;
            if (ii.hbmMask != 0) Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != 0) Native.DeleteObject(ii.hbmColor);
        }
        using var g = Graphics.FromImage(img);
        var dc = g.GetHdc();
        try { Native.DrawIconEx(dc, (ci.pt.X - src.Left) * w / src.Width - hx, (ci.pt.Y - src.Top) * h / src.Height - hy, ci.hCursor, 0, 0, 0, 0, 3); }
        finally { g.ReleaseHdc(dc); }
    }

    static unsafe byte[] ToGray(Bitmap b)
    {
        int w = b.Width, h = b.Height;
        var o = new byte[w * h];
        var d = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                byte* p = (byte*)d.Scan0 + y * d.Stride;
                for (int x = 0; x < w; x++, p += 4) o[y * w + x] = (byte)((p[0] * 29 + p[1] * 150 + p[2] * 77) >> 8);
            }
        }
        finally { b.UnlockBits(d); }
        return o;
    }

    public static byte[] GrayNow(Frame like)
    {
        using var b = Grab(like.Source, like.ImageW, like.ImageH, false, out var g);
        return g;
    }

    public Frame Capture(MonitorInfo mon, Rectangle? region, int monitorCount, bool autoSwitched)
    {
        var src = region is { } r ? Rectangle.Intersect(r, mon.Bounds) : mon.Bounds;
        // Zoomed views may be enlarged so small controls become readable.
        double f = region is null ? Math.Min(1.0, (double)MaxWidth / Math.Max(src.Width, src.Height)) : Math.Min(3.0, (double)MaxWidth / Math.Max(src.Width, src.Height));
        int w = Math.Max(16, (int)Math.Round(src.Width * f)), h = Math.Max(16, (int)Math.Round(src.Height * f));
        int id = Interlocked.Increment(ref _next);
        using var img = Grab(src, w, h, true, out var gray);
        using var final = new Bitmap(w, h + Strip, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(final))
        {
            g.DrawImageUnscaled(img, 0, 0);
            g.FillRectangle(Brushes.Black, 0, h, w, Strip);
            using var font = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString($"FRAME {id}  |  SCREEN {mon.Number} OF {monitorCount}{(region is null ? "" : "  |  ZOOMED IN")}", font, Brushes.White, 6, h + 3);
        }
        return new Frame
        {
            Id = id, Monitor = mon, Source = src, ImageW = w, ImageH = h, StripH = Strip, Gray = gray, Jpeg = Encode(final),
            Windows = TopWindows(), AutoSwitched = autoSwitched,
        };
    }

    byte[] Encode(Bitmap b)
    {
        using var ms = new MemoryStream();
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
        b.Save(ms, ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid), p);
        return ms.ToArray();
    }

    /// <summary>Visible top-level windows, front to back.</summary>
    public static List<WindowRef> TopWindows()
    {
        var l = new List<WindowRef>();
        Native.EnumWindows((h, _) =>
        {
            if (l.Count >= 80) return false;
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
            if (((long)Native.GetWindowLongPtr(h, -20) & 0x20) != 0) return true; // click-through
            if (Native.DwmGetWindowAttribute(h, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;
            if (Native.GetWindowRect(h, out var r) && r.Right > r.Left && r.Bottom > r.Top) l.Add(new(h, r.ToRectangle()));
            return true;
        }, 0);
        return l;
    }
}
