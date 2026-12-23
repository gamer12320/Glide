using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Glide;

/// <summary>The small floating bar: orb, status, captions, buttons and confirmations. Never takes keyboard focus.</summary>
internal sealed class Overlay : Form
{
    readonly Settings _s;
    readonly Agent _agent;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 40 };
    readonly List<(Rectangle r, string id)> _hits = [];
    AgentState _state = AgentState.Off;
    string _status = "Klik op de bol om te starten", _caption = "";
    bool _captionUser;
    string? _hover, _press;
    Point _grab; bool _drag;
    double _phase, _level;
    (string title, string why, TaskCompletionSource<bool> done)? _ask;
    int _hidden;
    int _ticks;
    /// <summary>Another always-on-top window or a full-screen app may have moved in front.</summary>
    void StayOnTop() { if (IsHandleCreated && Visible && (_ask != null || Volatile.Read(ref _hidden) == 0)) Native.SetWindowPos(Handle, -1, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200); }
    void Unhide() { if (Interlocked.Decrement(ref _hidden) == 0) Ui(() => Native.ShowWindow(Handle, 8)); }

    public event Action? OpenSettings;
    public event Action? OpenText;

    public Overlay(Settings s, Agent agent)
    {
        _s = s; _agent = agent;
        Text = "Glide"; FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new(0, 0, 1280, 720);
        var pos = new Point(s.OverlayX, s.OverlayY);
        Size = Scaled();
        Location = s.OverlayX != int.MinValue && Screen.AllScreens.Any(x => x.WorkingArea.Contains(pos)) ? pos : new(wa.Left + (wa.Width - Width) / 2, wa.Bottom - Height - 16);
        agent.StateChanged += (st, t) => Ui(() => { _state = st; if (t.Length > 0) _status = t; if (st == AgentState.Off) { _status = "Klik op de bol om te starten"; _caption = ""; } });
        agent.Caption += (t, u) => Ui(() => { _caption = t; _captionUser = u; });
        _timer.Tick += (_, _) => { _phase += 0.04; _level = _level * 0.7 + _agent.Level * 0.3; if (++_ticks % 12 == 0 || _ask != null) StayOnTop(); Render(); };
        _timer.Start();
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x80000 | 0x8 | 0x08000000; // layered, topmost, no-activate
            // OBS only lists normal windows, so the bar is a tool window unless it should be visible there.
            if (_s?.ShowInCapture != true) p.ExStyle |= 0x80;
            return p;
        }
    }

    void Ui(Action a) { if (IsHandleCreated && !IsDisposed) try { BeginInvoke(a); } catch (InvalidOperationException) { } }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ApplyCapture(); }

    /// <summary>Hidden from screen capture by default, so neither the model nor a recording sees it.</summary>
    void ApplyCapture()
    {
        if (!Native.SetWindowDisplayAffinity(Handle, _s.ShowInCapture ? 0u : 0x11u) && !_s.ShowInCapture)
            Log.Info("Deze Windows-versie kan de Glide-balk niet verbergen voor schermopname.");
    }
    public void CaptureSettingChanged() { RecreateHandle(); Render(); }

    float K => DeviceDpi / 96f;
    Size Scaled() { float k = IsHandleCreated ? K : 1; return new((int)(384 * k), (int)((_ask == null ? 76 : 172) * k)); }

    // ---- used by the executor (any thread) ---------------------------------

    public IDisposable? Uncover(Point p)
    {
        if (!IsHandleCreated || IsDisposed) return null;
        bool covers = Native.GetWindowRect(Handle, out var r) && r.ToRectangle().Contains(p);
        if (!covers || !Visible) return null;
        Interlocked.Increment(ref _hidden);
        Invoke(() => Native.ShowWindow(Handle, 0));
        Thread.Sleep(40);
        return new Restore(this);
    }
    sealed class Restore(Overlay o) : IDisposable
    {
        int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            o.Unhide();
        }
    }

    public async Task<bool> Ask(string title, string why, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int hidden = Volatile.Read(ref _hidden);
        Ui(() => { _ask = (title, why, tcs); _state = AgentState.Confirming; if (hidden > 0) Native.ShowWindow(Handle, 8); Resize2(); });
        try { return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(90), ct); }
        catch (TimeoutException) { return false; }
        finally { Ui(() => { _ask = null; _state = AgentState.Acting; Resize2(); if (Volatile.Read(ref _hidden) > 0) Native.ShowWindow(Handle, 0); }); await Task.Delay(120, CancellationToken.None); }
    }

    void Resize2()
    {
        var old = Bounds; var n = Scaled();
        int bottom = old.Bottom;
        Bounds = new(old.X, Math.Max(SystemInformation.VirtualScreen.Top, bottom - n.Height), n.Width, n.Height);
        Render();
    }

    // ---- drawing -----------------------------------------------------------

    void Render()
    {
        if (!IsHandleCreated || !Visible) return;
        var size = Scaled();
        using var b = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(b))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.ScaleTransform(K, K);
            PaintBar(g, size.Width / K, size.Height / K);
        }
        var scr = Native.GetDC(0); var mem = Native.CreateCompatibleDC(scr); var hb = b.GetHbitmap(Color.FromArgb(0)); var old = Native.SelectObject(mem, hb);
        try
        {
            var pos = new Native.POINT { X = Left, Y = Top }; var sz = new Native.SIZE { W = size.Width, H = size.Height }; var zero = new Native.POINT();
            var bf = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
            Native.UpdateLayeredWindow(Handle, scr, ref pos, ref sz, mem, ref zero, 0, ref bf, 2);
        }
        finally { Native.SelectObject(mem, old); Native.DeleteObject(hb); Native.DeleteDC(mem); Native.ReleaseDC(0, scr); }
    }

    static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath(); float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90); p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    void PaintBar(Graphics g, float w, float h)
    {
        _hits.Clear();
        void Hit(RectangleF r, string id) => _hits.Add((Rectangle.Round(new RectangleF(r.X * K, r.Y * K, r.Width * K, r.Height * K)), id));
        using (var p = Round(new(4, 4, w - 8, h - 8), 30))
        {
            using var bg = new SolidBrush(Color.FromArgb(238, 18, 20, 28)); g.FillPath(bg, p);
            using var edge = new Pen(Color.FromArgb(70, 140, 170, 255)); g.DrawPath(edge, p);
        }
        float top = h - 76; // the bar itself is the lowest 76 units
        Orb(g, new(16, top + 16, 44, 44));
        Hit(new(12, top + 12, 52, 52), "orb");

        using var f1 = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var f2 = new Font("Segoe UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
        using var wrap = new StringFormat { Trimming = StringTrimming.EllipsisWord };
        bool running = _agent.Running;
        float tw = w - 72 - (running ? 124 : 48);
        var note = _agent.TaskNote;
        bool err = _state == AgentState.Error;
        if (_caption.Length > 0 && !err)
        {
            g.DrawString(_state == AgentState.Acting ? _status : note.Length > 0 ? note : _status, f1, Brushes.White, new RectangleF(70, top + 18, tw, 19), fmt);
            // Show the end of a long caption: that is what is being said now.
            var cap = _caption; while (cap.Length > 8 && g.MeasureString("…" + cap, f2).Width > tw) cap = cap[Math.Max(1, cap.Length / 20)..];
            using var cb = new SolidBrush(_captionUser ? Color.FromArgb(150, 200, 255) : Color.FromArgb(190, 195, 210));
            g.DrawString(cap.Length < _caption.Length ? "…" + cap : cap, f2, cb, new RectangleF(70, top + 38, tw, 18), fmt);
        }
        else
        {
            using var sb = new SolidBrush(err ? Color.FromArgb(255, 150, 140) : Color.White);
            g.DrawString(_status, err ? f2 : f1, sb, new RectangleF(70, top + (err ? 12 : 27), tw, err ? 52 : 20), err ? wrap : fmt);
        }

        float x = w - 16;
        void Btn(string id, Action<Graphics, RectangleF> icon)
        {
            x -= 28; var r = new RectangleF(x, top + 24, 28, 28); Hit(r, id);
            if (_hover == id) { using var hb = new SolidBrush(Color.FromArgb(46, 255, 255, 255)); g.FillEllipse(hb, r); }
            icon(g, r);
        }
        using var pen = new Pen(Color.FromArgb(225, 230, 240), 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        Btn("settings", (g2, r) => { float cx = r.X + 14, cy = r.Y + 14; g2.DrawEllipse(pen, cx - 3, cy - 3, 6, 6); for (int i = 0; i < 8; i++) { double a = i * Math.PI / 4; g2.DrawLine(pen, cx + (float)Math.Cos(a) * 5.6f, cy + (float)Math.Sin(a) * 5.6f, cx + (float)Math.Cos(a) * 8, cy + (float)Math.Sin(a) * 8); } });
        if (running)
        {
            Btn("stop", (g2, r) => { using var red = new SolidBrush(Color.FromArgb(255, 105, 97)); using var q = Round(new(r.X + 8.5f, r.Y + 8.5f, 11, 11), 2.5f); g2.FillPath(red, q); });
            Btn("mic", (g2, r) =>
            {
                float cx = r.X + 14, y = r.Y + 6; using var q = Round(new(cx - 3, y, 6, 10), 2.9f); g2.DrawPath(pen, q); g2.DrawArc(pen, cx - 6, y + 2, 12, 11, 20, 140); g2.DrawLine(pen, cx, y + 13, cx, y + 16);
                if (_agent.Muted) { using var red = new Pen(Color.FromArgb(255, 105, 97), 2.2f); g2.DrawLine(red, r.X + 6, r.Y + 6, r.X + 22, r.Y + 22); }
            });
            Btn("text", (g2, r) => { using var q = Round(new(r.X + 5, r.Y + 8, 18, 12), 2.5f); g2.DrawPath(pen, q); g2.DrawLine(pen, r.X + 10, r.Y + 16.5f, r.X + 18, r.Y + 16.5f); g2.DrawLine(pen, r.X + 9, r.Y + 12, r.X + 9.4f, r.Y + 12); g2.DrawLine(pen, r.X + 14, r.Y + 12, r.X + 14.4f, r.Y + 12); g2.DrawLine(pen, r.X + 18.6f, r.Y + 12, r.X + 19, r.Y + 12); });
        }

        if (_ask is { } ask)
        {
            g.DrawString(ask.title, f1, Brushes.White, new RectangleF(22, 16, w - 44, 38), wrap);
            using var why = new SolidBrush(Color.FromArgb(255, 205, 120)); g.DrawString(ask.why, f2, why, new RectangleF(22, 52, w - 44, 18), fmt);
            void Choice(float bx, string id, string t, Color c)
            {
                var r = new RectangleF(bx, 74, 164, 30); Hit(r, id);
                using var q = Round(r, 14); using var br = new SolidBrush(_hover == id ? ControlPaint.Light(c, 0.3f) : c); g.FillPath(br, q);
                using var mid = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }; g.DrawString(t, f1, Brushes.White, r, mid);
            }
            Choice(22, "yes", "Toestaan", Color.FromArgb(38, 98, 225)); Choice(w - 186, "no", "Weigeren", Color.FromArgb(72, 76, 92));
        }
    }

    void Orb(Graphics g, RectangleF r)
    {
        var (a, b) = _state switch
        {
            AgentState.Off => (Color.FromArgb(120, 135, 165), Color.FromArgb(55, 65, 90)),
            AgentState.Error => (Color.FromArgb(255, 150, 130), Color.FromArgb(170, 40, 45)),
            AgentState.Confirming => (Color.FromArgb(255, 220, 130), Color.FromArgb(215, 130, 20)),
            AgentState.Acting => (Color.FromArgb(150, 255, 225), Color.FromArgb(10, 140, 150)),
            _ => (Color.FromArgb(140, 215, 255), Color.FromArgb(25, 85, 240)),
        };
        float pulse = _state is AgentState.Off or AgentState.Error ? 0 : (float)(Math.Sin(_phase * 2) * 0.8 + _level * 7);
        var glow = RectangleF.Inflate(r, 3 + Math.Max(0, pulse), 3 + Math.Max(0, pulse));
        using (var gb = new SolidBrush(Color.FromArgb(_state == AgentState.Off ? 0 : 55, a))) g.FillEllipse(gb, glow);
        using var path = new GraphicsPath(); path.AddEllipse(r);
        using var br = new PathGradientBrush(path)
        {
            CenterPoint = new(r.X + r.Width * (0.36f + 0.06f * (float)Math.Sin(_phase)), r.Y + r.Height * (0.32f + 0.05f * (float)Math.Cos(_phase * 0.8))),
            CenterColor = a, SurroundColors = [b],
        };
        g.FillEllipse(br, r);
    }

    // ---- mouse -------------------------------------------------------------

    [DllImport("user32")] static extern nint GetMessageExtraInfo();
    /// <summary>Input made by Glide itself can never press these buttons, least of all "Toestaan".</summary>
    static bool Injected => (nuint)GetMessageExtraInfo() == InputController.Tag;

    string? At(Point p) => _hits.LastOrDefault(h => h.r.Contains(p)).id;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x21) { m.Result = 3; return; } // WM_MOUSEACTIVATE: do not activate
        base.WndProc(ref m);
    }
    protected override void OnMouseDown(MouseEventArgs e) { if (Injected || e.Button != MouseButtons.Left) return; _press = At(e.Location); _grab = e.Location; _drag = false; }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        _hover = At(e.Location); Cursor = _hover == null ? Cursors.SizeAll : Cursors.Hand;
        if (e.Button == MouseButtons.Left && !Injected && (_drag || Math.Abs(e.X - _grab.X) + Math.Abs(e.Y - _grab.Y) > 6)) { _drag = true; Location = new(Left + e.X - _grab.X, Top + e.Y - _grab.Y); Render(); }
    }
    protected override void OnMouseLeave(EventArgs e) => _hover = null;
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (Injected || e.Button != MouseButtons.Left) return;
        if (_drag) { _drag = false; _s.OverlayX = Left; _s.OverlayY = Bottom - (int)(76 * K); _s.Save(); return; }
        var id = At(e.Location); if (id != _press) return;
        switch (id)
        {
            case "orb": if (_agent.Running) _agent.Stop(); else _agent.Start(); break;
            case "stop": _agent.Stop(); break;
            case "mic": _agent.Muted = !_agent.Muted; break;
            case "text": OpenText?.Invoke(); break;
            case "settings": OpenSettings?.Invoke(); break;
            case "yes": _ask?.done.TrySetResult(true); break;
            case "no": _ask?.done.TrySetResult(false); break;
        }
    }
    protected override void OnFormClosing(FormClosingEventArgs e) { _timer.Stop(); base.OnFormClosing(e); }
}
