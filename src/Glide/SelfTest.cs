using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Glide;

/// <summary>
/// Windows that really receive input, in a separate process. They write down every message they get, so the test
/// measures what an application experiences instead of what Glide thinks it did.
/// </summary>
internal static class SelfTestTarget
{
    public static readonly (string id, Color color, float x, float y, int size)[] Targets =
    [
        ("magenta", Color.FromArgb(255, 0, 255), .05f, .10f, 60), ("cyan", Color.FromArgb(0, 255, 255), .90f, .10f, 40), ("yellow", Color.FromArgb(255, 255, 0), .47f, .30f, 24),
        ("red", Color.FromArgb(255, 0, 0), .05f, .55f, 16), ("lime", Color.FromArgb(0, 255, 0), .92f, .55f, 14),
    ];
    static readonly object Gate = new();
    static string _log = "";
    static void W(JsonObject o) { lock (Gate) File.AppendAllText(_log, o.ToJsonString() + "\n"); }

    sealed class Area : Panel { public Area() { DoubleBuffered = true; SetStyle(ControlStyles.Selectable | ControlStyles.StandardDoubleClick, true); } }

    public static void Run(string log)
    {
        _log = log;
        var forms = new List<Form>();
        foreach (var m in MonitorInfo.All())
        {
            int n = m.Number;
            var f = new Form { Text = $"Glide test {n}", StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.None, BackColor = Color.FromArgb(40, 44, 52), AutoScaleMode = AutoScaleMode.None, TopMost = true, ShowInTaskbar = false };
            f.Load += (_, _) => f.Bounds = m.Bounds;
            foreach (var (id, color, x, y, size) in Targets)
            {
                var a = new Area { BackColor = color, Bounds = new((int)(m.Bounds.Width * x), (int)(m.Bounds.Height * y), size, size) };
                void Ev(string e, MouseEventArgs p) { var s = a.PointToScreen(p.Location); W(new() { ["ev"] = e, ["mon"] = n, ["id"] = id, ["btn"] = p.Button.ToString(), ["x"] = s.X, ["y"] = s.Y, ["ctrl"] = Control.ModifierKeys.HasFlag(Keys.Control) }); }
                a.MouseDown += (_, e) => Ev("down", e); a.MouseUp += (_, e) => Ev("up", e); a.MouseDoubleClick += (_, e) => Ev("double", e);
                f.Controls.Add(a);
            }
            var canvas = new Area { BackColor = Color.White, Bounds = new((int)(m.Bounds.Width * .12), (int)(m.Bounds.Height * .12), (int)(m.Bounds.Width * .32), (int)(m.Bounds.Height * .60)) };
            var ink = new Bitmap(canvas.Width, canvas.Height); using (var g = Graphics.FromImage(ink)) g.Clear(Color.White);
            Point? last = null; var pts = new List<Point>();
            canvas.MouseDown += (_, e) => { last = e.Location; pts.Clear(); pts.Add(e.Location); };
            canvas.MouseMove += (_, e) =>
            {
                if (last is not { } l || e.Button != MouseButtons.Left) return;
                using (var g = Graphics.FromImage(ink)) { g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias; using var pen = new Pen(Color.Navy, 3) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round }; g.DrawLine(pen, l, e.Location); }
                last = e.Location; pts.Add(e.Location); canvas.Invalidate();
            };
            canvas.MouseUp += (_, e) => { last = null; W(new() { ["ev"] = "stroke", ["mon"] = n, ["n"] = pts.Count, ["x0"] = pts.Min(p => p.X), ["x1"] = pts.Max(p => p.X), ["y0"] = pts.Min(p => p.Y), ["y1"] = pts.Max(p => p.Y), ["w"] = canvas.Width, ["h"] = canvas.Height }); };
            canvas.Paint += (_, e) => e.Graphics.DrawImageUnscaled(ink, 0, 0);
            canvas.MouseWheel += (_, e) => W(new() { ["ev"] = "wheel", ["mon"] = n, ["delta"] = e.Delta });
            f.Controls.Add(canvas);
            var box = new TextBox { Multiline = true, BackColor = Color.FromArgb(255, 200, 120), Font = new("Segoe UI", 12), Bounds = new((int)(m.Bounds.Width * .55), (int)(m.Bounds.Height * .30), (int)(m.Bounds.Width * .32), (int)(m.Bounds.Height * .2)) };
            box.TextChanged += (_, _) => W(new() { ["ev"] = "text", ["mon"] = n, ["text"] = box.Text });
            f.Controls.Add(box);
            // Changes colour completely, for the stale-image test.
            var mover = new Area { BackColor = Color.FromArgb(0, 0, 255), Bounds = new((int)(m.Bounds.Width * .55), (int)(m.Bounds.Height * .60), 120, 120) };
            mover.MouseDown += (_, _) => W(new() { ["ev"] = "down", ["mon"] = n, ["id"] = "mover" });
            f.Controls.Add(mover);
            var trigger = new System.Windows.Forms.Timer { Interval = 40 };
            trigger.Tick += (_, _) => { if (File.Exists(_log + ".change")) mover.BackColor = Color.White; if (File.Exists(_log + ".quit")) Application.Exit(); };
            trigger.Start();
            forms.Add(f);
        }
        foreach (var f in forms) f.Show();
        W(new() { ["ev"] = "ready", ["dpi"] = new JsonArray(forms.Select(f => (JsonNode)f.DeviceDpi).ToArray()) });
        Application.Run();
    }
}

/// <summary>Runs the complete route the model uses: screen image → 0–999 coordinates → tool call → Windows input → receiving program.</summary>
internal static class SelfTest
{
    static readonly StringBuilder Out = new();
    static int _ok, _bad;
    static void Say(string s) { Out.AppendLine(s); try { Console.WriteLine(s); } catch (IOException) { } }
    static void Check(bool ok, string name, string detail = "") { if (ok) _ok++; else _bad++; Say($"{(ok ? "GOED" : "FOUT")}  {name}{(detail.Length > 0 ? "  –  " + detail : "")}"); }

    public static int Run(string? report, bool apps = false)
    {
        try { return RunAsync(report, apps).GetAwaiter().GetResult(); }
        catch (Exception e) { Say("FOUT  Test afgebroken: " + e); Save(report); return 2; }
    }
    static void Save(string? report) { if (report != null) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!); File.WriteAllText(report, Out.ToString()); } }

    static List<JsonObject> Events(string log)
    {
        try { using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); using var r = new StreamReader(fs); return r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList(); }
        catch (Exception e) when (e is IOException or JsonException) { return []; }
    }
    static string S(JsonObject o, string k) => o[k]?.ToString() ?? "";

    /// <summary>Finds a colour in the JPEG and returns model coordinates, using only what the model would see.</summary>
    static (int x, int y)? See(Frame f, Color c)
    {
        using var ms = new MemoryStream(f.Jpeg); using var b = new Bitmap(ms);
        long sx = 0, sy = 0, n = 0;
        var d = b.LockBits(new(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        unsafe
        {
            for (int y = 0; y < b.Height; y++)
            {
                byte* p = (byte*)d.Scan0 + y * d.Stride;
                for (int x = 0; x < b.Width; x++, p += 3)
                    if (Math.Abs(p[2] - c.R) < 60 && Math.Abs(p[1] - c.G) < 60 && Math.Abs(p[0] - c.B) < 60) { sx += x; sy += y; n++; }
            }
        }
        b.UnlockBits(d);
        return n < 4 ? null : ((int)((sx / (double)n + 0.5) * 1000 / b.Width), (int)((sy / (double)n + 0.5) * 1000 / b.Height));
    }

    static async Task<int> RunAsync(string? report, bool apps)
    {
        Log.Folder = Path.Combine(Path.GetTempPath(), "GlideTest");
        Directory.CreateDirectory(Log.Folder);
        var log = Path.Combine(Log.Folder, $"events-{Environment.ProcessId}.jsonl");
        foreach (var f in Directory.GetFiles(Log.Folder, "events-*")) File.Delete(f);
        Say($"Glide 0.02 bedieningstest – {Environment.OSVersion}");
        var mons = MonitorInfo.All();
        foreach (var m in mons) Say($"Scherm {m.Number}: {m.Bounds.Width}x{m.Bounds.Height} op {m.Bounds.Left},{m.Bounds.Top}, schaal {m.ScalePercent}%");

        using var watcher = new InputWatcher();
        var input = new InputController(watcher);
        var hub = new FrameHub(new ScreenCapture());
        var exec = new Executor(hub, input);
        int asked = 0; exec.Confirm = (_, _, _) => { asked++; return Task.FromResult(false); };
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        using var target = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--testtarget", log }, UseShellExecute = false })!;
        int nr = 0;
        Task<JsonObject> Call(string name, JsonObject a, string? id = null) => exec.Run(new ToolCall(id ?? "t" + ++nr, name, a));
        try
        {
            for (int i = 0; i < 150 && !Events(log).Any(e => S(e, "ev") == "ready"); i++) await Task.Delay(100);
            var ready = Events(log).FirstOrDefault(e => S(e, "ev") == "ready");
            Check(ready != null, "Testvenster geopend in een apart programma", ready == null ? "" : "DPI per scherm: " + ready["dpi"]!.ToJsonString());
            if (ready == null) return Done(report);
            await Task.Delay(500);
            var loop = Task.Run(() => hub.RunAsync(cts.Token));

            foreach (var m in mons)
            {
                Say($"--- Scherm {m.Number} ---");
                hub.Pin(m.Number);
                var f = await hub.FreshAsync(cts.Token); f = await hub.FreshAsync(cts.Token);
                Check(f.Monitor.Device == m.Device, "Beeld komt van het juiste scherm");
                double worst = 0; int hits = 0; double maxMs = 0;
                foreach (var t in SelfTestTarget.Targets)
                {
                    f = hub.Latest!;
                    if (See(f, t.color) is not { } at) { Check(false, $"Doel {t.id} zichtbaar in beeld"); continue; }
                    int before = Events(log).Count;
                    var sw = Stopwatch.StartNew();
                    double inputMs = 0;
                    var run = Call("click", new() { ["x"] = at.x, ["y"] = at.y });
                    while (!run.IsCompleted && inputMs == 0) { if (Events(log).Skip(before).Any(e => S(e, "ev") == "up")) inputMs = sw.Elapsed.TotalMilliseconds; await Task.Delay(5); }
                    var r = await run; await Task.Delay(80);
                    var ev = Events(log).Skip(before).ToList();
                    var downs = ev.Where(e => S(e, "ev") == "down").ToList();
                    bool ok = downs.Count == 1 && ev.Count(e => S(e, "ev") == "up") == 1 && S(downs[0], "id") == t.id && S(downs[0], "mon") == m.Number.ToString() && r["ok"]!.GetValue<bool>();
                    if (ok)
                    {
                        hits++; maxMs = Math.Max(maxMs, inputMs);
                        double cx = m.Bounds.Left + (int)(m.Bounds.Width * t.x) + t.size / 2.0, cy = m.Bounds.Top + (int)(m.Bounds.Height * t.y) + t.size / 2.0;
                        worst = Math.Max(worst, Math.Max(Math.Abs(double.Parse(S(downs[0], "x")) - cx), Math.Abs(double.Parse(S(downs[0], "y")) - cy)));
                    }
                    else Check(false, $"Klik op {t.id} ({t.size}px)", $"ontvangen: {string.Join(", ", downs.Select(d => S(d, "id")))}; resultaat {r.ToJsonString()}");
                }
                Check(hits == SelfTestTarget.Targets.Length, $"{hits}/{SelfTestTarget.Targets.Length} doelen (14–60 px) precies één keer geklikt", $"grootste afwijking {worst:0.#} px, traagste klik {maxMs:0} ms");

                // The example from the bug report: X192 / Y435 on a 0–999 scale, straight onto a "document".
                await Task.Delay(1100);
                f = hub.Latest!; int n0 = Events(log).Count;
                var doc = await Call("click", new() { ["x"] = 192, ["y"] = 435 }); await Task.Delay(100);
                Check(doc["ok"]!.GetValue<bool>() && Events(log).Skip(n0).Count(e => S(e, "ev") == "stroke") == 1, "X192/Y435 op een leeg document geeft precies één echte klik", $"pixel {doc["pixel"]}, bevestigd door Windows: {doc["clicks_confirmed_by_windows"]}");

                n0 = Events(log).Count;
                await Call("draw_shape", new() { ["shape"] = "circle", ["x1"] = 160, ["y1"] = 200, ["x2"] = 300, ["y2"] = 400 }); await Task.Delay(100);
                var st = Events(log).Skip(n0).Where(e => S(e, "ev") == "stroke").ToList();
                Check(st.Count == 1 && st[0]["n"]!.GetValue<int>() > 40, "Cirkel tekenen in één vloeiende lijn", st.Count > 0 ? $"{st[0]["n"]} punten" : "geen lijn ontvangen");
                n0 = Events(log).Count;
                var cur = await Call("write_cursive", new() { ["text"] = "Hallo Glide", ["x1"] = 135, ["y1"] = 440, ["x2"] = 420, ["y2"] = 640 }); await Task.Delay(100);
                st = Events(log).Skip(n0).Where(e => S(e, "ev") == "stroke").ToList();
                Check(cur["ok"]!.GetValue<bool>() && st.Count == cur["strokes_done"]?.GetValue<int>() && st.Count is > 1 and < 14, "Aan elkaar geschreven tekst met de muis", $"{st.Count} pennenstreken");
                if (Environment.GetEnvironmentVariable("GLIDE_TEST_IMAGES") is { Length: > 0 } dir) File.WriteAllBytes(Path.Combine(dir, $"scherm{m.Number}.jpg"), (await hub.FreshAsync(cts.Token)).Jpeg);

                n0 = Events(log).Count;
                await Call("scroll", new() { ["x"] = 300, ["y"] = 300, ["direction"] = "down", ["amount"] = 3 }); await Task.Delay(100);
                Check(Events(log).Skip(n0).Where(e => S(e, "ev") == "wheel").Sum(e => e["delta"]!.GetValue<int>()) == -360, "Scrollen: drie stappen omlaag");

                const string text = "Hé Glide, één test: €5 & \"ok\"";
                var ty = await Call("type_text", new() { ["text"] = text, ["x"] = 700, ["y"] = 380 }); await Task.Delay(150);
                var got = Events(log).LastOrDefault(e => S(e, "ev") == "text");
                Check(got != null && S(got, "text") == text, "Klikken in tekstveld en typen met accenten", got == null ? ty.ToJsonString() : S(got, "text"));
                await Call("press_keys", new() { ["keys"] = "ctrl+a" }); await Call("press_keys", new() { ["keys"] = "delete" }); await Task.Delay(100);
                got = Events(log).LastOrDefault(e => S(e, "ev") == "text");
                Check(got != null && S(got, "text") == "", "Sneltoetsen Ctrl+A en Delete");
            }

            Say("--- Betrouwbaarheid ---");
            hub.Pin(1); await hub.FreshAsync(cts.Token); await hub.FreshAsync(cts.Token);
            (int x, int y) P(string id) => See(hub.Latest!, SelfTestTarget.Targets.First(t => t.id == id).color) ?? (0, 0);
            async Task<(JsonObject r, List<JsonObject> ev)> Do(string tool, JsonObject a, string? id = null) { int k = Events(log).Count; var r = await Call(tool, a, id); await Task.Delay(100); return (r, Events(log).Skip(k).ToList()); }

            var p1 = P("magenta");
            var (r1, e1) = await Do("click", new() { ["x"] = p1.x, ["y"] = p1.y, ["button"] = "right" });
            Check(e1.Count(e => S(e, "ev") == "down" && S(e, "btn") == "Right") == 1, "Rechtsklik");
            await Task.Delay(600);
            (r1, e1) = await Do("click", new() { ["x"] = p1.x, ["y"] = p1.y, ["count"] = 2 });
            Check(e1.Count(e => S(e, "ev") == "double") == 1, "Dubbelklik wordt als één dubbelklik herkend");
            await Task.Delay(1100);
            (r1, e1) = await Do("click", new() { ["x"] = p1.x, ["y"] = p1.y, ["modifiers"] = "ctrl" });
            Check(e1.Any(e => S(e, "ev") == "down" && S(e, "ctrl") == "true"), "Ctrl+klik");
            await Task.Delay(1100);
            var y = P("yellow");
            (r1, e1) = await Do("click", new() { ["x"] = y.x, ["y"] = y.y, ["repeat"] = 3 });
            Check(e1.Count(e => S(e, "ev") == "down") == 3 && e1.All(e => S(e, "ev") != "double"), "Drie losse klikken met repeat");
            await Task.Delay(1100);

            int k0 = Events(log).Count;
            var both = await Task.WhenAll(Call("click", new() { ["x"] = p1.x, ["y"] = p1.y }), Call("click", new() { ["x"] = p1.x, ["y"] = p1.y })); await Task.Delay(100);
            Check(Events(log).Skip(k0).Count(e => S(e, "ev") == "down") == 1 && both.Count(b => S(b, "code") == "duplicate_click") == 1, "Twee identieke opdrachten tegelijk geven één klik");
            await Task.Delay(1100);
            k0 = Events(log).Count;
            await Call("click", new() { ["x"] = y.x, ["y"] = y.y }, "same"); await Call("click", new() { ["x"] = y.x, ["y"] = y.y }, "same"); await Task.Delay(100);
            Check(Events(log).Skip(k0).Count(e => S(e, "ev") == "down") == 1, "Herhaalde opdracht met hetzelfde nummer geeft één klik");

            // The screen changes after the model has looked: refuse once, then accept.
            await hub.FreshAsync(cts.Token);
            var blue = See(hub.Latest!, Color.FromArgb(0, 0, 255));
            var old = hub.Latest!;
            File.WriteAllText(log + ".change", ""); await Task.Delay(200);
            if (blue is { } bl)
            {
                var (rs, es) = await Do("click", new() { ["x"] = bl.x, ["y"] = bl.y, ["frame"] = old.Id });
                Check(S(rs, "code") == "screen_changed" && es.All(e => S(e, "ev") != "down"), "Verouderd beeld: geen klik, wel duidelijke melding", S(rs, "message"));
                (rs, es) = await Do("click", new() { ["x"] = bl.x, ["y"] = bl.y });
                Check(es.Count(e => S(e, "ev") == "down" && S(e, "id") == "mover") == 1, "Nieuw beeld: dezelfde plek wordt wel geklikt");
            }
            else Check(false, "Blauw doel zichtbaar");

            (r1, e1) = await Do("click", new() { ["x"] = 1500, ["y"] = 20 });
            Check(S(r1, "code") == "bad_coordinates" && e1.Count == 0, "Onmogelijke coördinaten: geen klik, duidelijke foutcode");
            (r1, e1) = await Do("click", new() { ["x"] = y.x, ["y"] = y.y, ["risk"] = "risky" });
            Check(asked == 1 && S(r1, "code") == "denied_by_user" && e1.Count == 0, "Risicovolle klik wacht op toestemming");
            // Zoom, then click the smallest target.
            var lime = P("lime");
            await Call("set_view", new() { ["x1"] = lime.x - 40, ["y1"] = lime.y - 40, ["x2"] = lime.x + 40, ["y2"] = lime.y + 40 });
            var z = P("lime");
            bool zoomed = hub.Zoomed;
            (r1, e1) = await Do("click", new() { ["x"] = z.x, ["y"] = z.y });
            Check(zoomed && e1.Count(e => S(e, "ev") == "down" && S(e, "id") == "lime") == 1 && !hub.Zoomed, "Inzoomen en in het vergrote beeld klikken");
            await Task.Delay(1100);
            (r1, e1) = await Do("drag", new() { ["x1"] = 200, ["y1"] = 250, ["x2"] = 350, ["y2"] = 500 });
            var ds = e1.Where(e => S(e, "ev") == "stroke").ToList();
            var fr = hub.Latest!; Point da = fr.ToScreen(200, 250)!.Value, dz = fr.ToScreen(350, 500)!.Value;
            Check(ds.Count == 1 && ds[0]["x1"]!.GetValue<int>() - ds[0]["x0"]!.GetValue<int>() == dz.X - da.X && ds[0]["y1"]!.GetValue<int>() - ds[0]["y0"]!.GetValue<int>() == dz.Y - da.Y, "Slepen van begin- tot eindpunt, op de pixel");
            // A square "board" on the canvas: e2-e4 seen from white must give two clicks in the same column, two squares apart.
            var src = fr.Source; double u = 1000.0 / (fr.ImageH + fr.StripH) * fr.ImageH / src.Height, v = 1000.0 / src.Width; int side = Math.Min((int)(src.Width * .28), (int)(src.Height * .5));
            await Do("set_mode", new() { ["mode"] = "chess" });
            (r1, e1) = await Do("chess_move", new() { ["from"] = "e2", ["to"] = "e4", ["x1"] = src.Width * .13 * v, ["y1"] = src.Height * .15 * u, ["x2"] = (src.Width * .13 + side) * v, ["y2"] = (src.Height * .15 + side) * u, ["white_at_bottom"] = true });
            ds = e1.Where(e => S(e, "ev") == "stroke").ToList();
            double left = src.Width * .13 - (int)(src.Width * .12), top = src.Height * .15 - (int)(src.Height * .12), sq = side / 8.0;
            bool In(JsonObject e, int col, int row) => (int)((e["x0"]!.GetValue<int>() - left) / sq) == col && (int)((e["y0"]!.GetValue<int>() - top) / sq) == row;
            Check(ds.Count == 2 && In(ds[0], 4, 6) && In(ds[1], 4, 4), "Schaakzet e2-e4 klikt de juiste twee velden", ds.Count == 2 ? "" : r1.ToJsonString());
            // Game input: focus the text box, then hold keys and look around with relative mouse movement.
            await Do("set_mode", new() { ["mode"] = "normal" }); await Do("click", new() { ["x"] = 700, ["y"] = 380 });
            await Do("set_mode", new() { ["mode"] = "minecraft" });
            var at0 = watcher.LastDown;
            (r1, e1) = await Do("game_input", new() { ["steps"] = new JsonArray(new JsonObject { ["keys"] = "w", ["ms"] = 120 }, new JsonObject { ["look_x"] = 60, ["look_y"] = -30, ["ms"] = 100 }) });
            var at1 = watcher.LastMove; // what the system delivered; games read this and often reset the pointer themselves
            Check(r1["ok"]!.GetValue<bool>() && e1.Any(e => S(e, "ev") == "text" && S(e, "text").StartsWith('w')) && at1.X > at0.X && at1.Y < at0.Y, "Spelinvoer: toets vasthouden en rondkijken", $"muis {at1.X - at0.X},{at1.Y - at0.Y}; {string.Join(" ", e1.Select(e => S(e, "ev") + ":" + S(e, "text")))}" + (r1["ok"]!.GetValue<bool>() ? "" : r1.ToJsonString()));
            await Do("set_mode", new() { ["mode"] = "normal" }); await hub.FreshAsync(cts.Token);
            // Stop halfway through a long drawing: the button must be released.
            var longDraw = Call("draw_shape", new() { ["shape"] = "rectangle", ["x1"] = 140, ["y1"] = 150, ["x2"] = 420, ["y2"] = 680 });
            await Task.Delay(700); exec.StopAll(); var stopped = await longDraw; await Task.Delay(50);
            Check(S(stopped, "code") == "stopped" && Native.GetAsyncKeyState(1) >= 0, "Noodstop halverwege een tekening laat de muisknop los");
            if (apps)
            {
                // Opens real programs, so only on request (used on the test servers).
                Say("--- Apps openen ---");
                Say("Knopnaam onder de muis: " + (UiaProbe.NameAt(InputController.Position(), 3000) ?? "(geen)"));
                foreach (var (name, app) in new[] { ("Kladblok", "notepad"), ("Paint", "mspaint"), ("Notepad", "notepad"), ("Task Manager", "taskmgr"), ("Instellingen", ""), ("example.com", "") })
                {
                    var o = await Call("open_app", new() { ["name"] = name });
                    Check(o["ok"]!.GetValue<bool>() && (app == "" || S(o, "app").StartsWith(app, StringComparison.OrdinalIgnoreCase)), "Openen: " + name, o.ToJsonString());
                }
                var no = await Call("open_app", new() { ["name"] = "Bestaat Niet 123" });
                Check(S(no, "code") == "app_not_found", "Onbekende app geeft duidelijke melding", S(no, "message"));
                var lw = await Call("list_windows", new()); Check(lw["ok"]!.GetValue<bool>(), "Vensterlijst", lw.ToJsonString());
                var fw = await Call("focus_window", new() { ["title"] = "Paint" }); Check(fw["ok"]!.GetValue<bool>(), "Venster naar voren", fw.ToJsonString());
                var ks = await Call("press_keys", new() { ["keys"] = "win" }); Check(ks["ok"]!.GetValue<bool>(), "Windows-toets", ks.ToJsonString());
                var ty = await Call("type_text", new() { ["text"] = "paint" }); Check(S(ty, "code") != "internal_error", "Typen in het Startmenu", ty.ToJsonString());
            }
        }
        finally
        {
            input.ReleaseAll(); cts.Cancel();
            File.WriteAllText(log + ".quit", "");
            if (!target.WaitForExit(4000)) target.Kill();
        }
        return Done(report);
    }

    static int Done(string? report)
    {
        Say($"--- {_ok} goed, {_bad} fout ---");
        Save(report);
        return _bad == 0 ? 0 : 1;
    }
}
