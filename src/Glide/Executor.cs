using System.Globalization;
using System.Text.Json.Nodes;

namespace Glide;

internal sealed record ToolCall(string Id, string Name, JsonObject Args) { public DateTime Received { get; } = DateTime.UtcNow; }

/// <summary>
/// Turns tool calls into real input. Every call ends in exactly one of two ways: Windows received the input, or there is
/// an error code that says why not. No step depends on finding a UI element.
/// </summary>
internal sealed class Executor(FrameHub hub, InputController input)
{
    readonly SemaphoreSlim _one = new(1, 1);
    readonly Dictionary<string, Task<JsonObject>> _byId = [];
    readonly HashSet<string> _cancelled = [];
    readonly object _gate = new();
    CancellationTokenSource _stop = new();
    string? _runningId;
    CancellationTokenSource? _running;

    (Point p, MouseBtn b, DateTime done, int latestFrame)? _lastClick;
    (double x, double y, int latestFrame)? _refused;

    public string Mode { get; private set; } = "normal";
    /// <summary>Asks the user; true = allowed.</summary>
    public Func<string, string, CancellationToken, Task<bool>> Confirm { get; set; } = (_, _, _) => Task.FromResult(false);
    /// <summary>Hides Glide's own bar if it covers the point; disposing shows it again.</summary>
    public Func<Point, IDisposable?> Uncover { get; set; } = _ => null;
    public event Action<string>? Activity;
    public event Action<string, string>? TaskChanged;
    public event Action<string, JsonObject>? Finished;

    // ---- entry -----------------------------------------------------------

    public void StopAll()
    {
        lock (_gate) { _stop.Cancel(); _stop = new(); }
        input.ReleaseAll();
    }

    public void Cancel(string id)
    {
        lock (_gate) { _cancelled.Add(id); if (_runningId == id) _running?.Cancel(); }
    }

    /// <summary>The same call id is never executed twice, even if the server repeats it after a reconnect.</summary>
    public Task<JsonObject> Run(ToolCall call, bool lastOfBatch = true)
    {
        lock (_gate)
        {
            if (_byId.TryGetValue(call.Id, out var t)) { Log.Warn($"Dubbele aanroep {call.Id} genegeerd."); return t; }
            if (_byId.Count > 400) foreach (var k in _byId.Where(p => p.Value.IsCompleted).Select(p => p.Key).Take(200).ToList()) { _byId.Remove(k); _cancelled.Remove(k); }
            return _byId[call.Id] = RunCore(call, lastOfBatch, _stop.Token);
        }
    }

    async Task<JsonObject> RunCore(ToolCall call, bool last, CancellationToken stop)
    {
        await Task.Yield();
        JsonObject r;
        bool entered = false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            await _one.WaitAsync(cts.Token); entered = true;
            lock (_gate)
            {
                if (_cancelled.Contains(call.Id)) throw new ActionError("cancelled", "De opdracht is ingetrokken voordat er invoer was.");
                _runningId = call.Id; _running = cts;
            }
            r = await Dispatch(call, cts.Token);
            r["ok"] = r["ok"] ?? true;
        }
        catch (ActionError e) { r = Fail(e.Code, e.Message); }
        catch (OperationCanceledException) { r = Fail("stopped", "Gestopt. Alle knoppen en toetsen zijn losgelaten."); }
        catch (Exception e) { Log.Error(e.ToString()); r = Fail("internal_error", $"Interne fout in Glide bij {call.Name}: {e.GetType().Name}: {e.Message}"); }
        finally { lock (_gate) { _running = null; _runningId = null; } if (entered) _one.Release(); }

        // The model only gets its result after a new image, so its next coordinates are always current.
        if (last && !stop.IsCancellationRequested && call.Name is not ("task_update" or "list_windows" or "set_mode"))
            try { r["new_frame"] = (await hub.FreshAsync(stop)).Id; }
            catch (Exception e) when (e is ActionError or TimeoutException or OperationCanceledException) { r["new_frame"] = null; }
        if (_lastClick is { } lc && call.Name == "click" && r["clicked"] != null) _lastClick = lc with { done = DateTime.UtcNow };

        bool ok = r["ok"]?.GetValue<bool>() == true;
        // Typed text is private: only its length is logged.
        var shown = call.Args.DeepClone().AsObject();
        if (shown["text"] is { } tx) shown["text"] = $"<{tx.ToString().Length} tekens>";
        (ok ? (Action<string>)Log.Info : Log.Warn)($"ACTIE {call.Name} {shown.ToJsonString()} -> {r.ToJsonString()}");
        Finished?.Invoke(call.Name, r);
        return r;
    }

    static JsonObject Fail(string code, string msg) => new() { ["ok"] = false, ["code"] = code, ["message"] = msg };

    Task<JsonObject> Dispatch(ToolCall c, CancellationToken ct) => c.Name switch
    {
        "click" => Click(c, ct),
        "move_mouse" => Move(c, ct),
        "drag" => Drag(c, ct),
        "scroll" => Scroll(c, ct),
        "type_text" => TypeText(c, ct),
        "press_keys" => PressKeys(c, ct),
        "draw" => Draw(c, ct),
        "draw_shape" => DrawShape(c, ct),
        "write_cursive" => WriteCursive(c, ct),
        "open_app" => OpenApp(c, ct),
        "list_windows" => Task.FromResult(ListWindows()),
        "focus_window" => Focus(c, ct),
        "set_view" => SetView(c),
        "wait" => WaitFor(c, ct),
        "task_update" => Task.FromResult(TaskUpdate(c)),
        "set_mode" => Task.FromResult(SetMode(c)),
        "game_input" => GameInput(c, ct),
        "chess_move" => ChessMove(c, ct),
        _ => throw new ActionError("unknown_tool", $"Onbekende functie '{c.Name}'."),
    };

    // ---- arguments -------------------------------------------------------

    static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        // Integers, decimals and numbers sent as text are all valid. JsonValue does not convert int to double by itself.
        if (v.TryGetValue(out double d)) return d;
        return double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : null;
    }
    static int Int(JsonObject a, string k, int def, int min, int max) => Num(a[k]) is { } d && double.IsFinite(d) ? (int)Math.Clamp(Math.Round(d), min, max) : def;
    static string Str(JsonObject a, string k) => a[k] is JsonValue v ? v.ToString() : "";
    static bool Bool(JsonObject a, string k, bool def = false) => a[k] is JsonValue v ? v.TryGetValue(out bool b) ? b : bool.TryParse(v.ToString(), out b) ? b : def : def;
    static MouseBtn Button(JsonObject a) => Str(a, "button").ToLowerInvariant() switch { "right" => MouseBtn.Right, "middle" => MouseBtn.Middle, _ => MouseBtn.Left };
    static List<ushort> Modifiers(JsonObject a) => Str(a, "modifiers") is { Length: > 0 } s ? InputController.ParseKeys(s) : [];

    /// <summary>x/y, or the Gemini forms point=[y,x] and box_2d=[ymin,xmin,ymax,xmax].</summary>
    static (double x, double y) XY(JsonObject a, string kx = "x", string ky = "y")
    {
        double? x = Num(a[kx]), y = Num(a[ky]);
        if (kx == "x" && (x is null || y is null))
        {
            if (a["point"] is JsonArray { Count: 2 } p) { y = Num(p[0]); x = Num(p[1]); }
            else if (a["box_2d"] is JsonArray { Count: 4 } b && Num(b[0]) is { } y0 && Num(b[1]) is { } x0 && Num(b[2]) is { } y1 && Num(b[3]) is { } x1) { x = (x0 + x1) / 2; y = (y0 + y1) / 2; }
        }
        if (x is null || y is null) throw new ActionError("bad_coordinates", $"Er ontbreken coördinaten ({kx}, {ky}). Geef gehele getallen van 0 tot 999.");
        if (!(x >= 0 && x <= 1000 && y >= 0 && y <= 1000)) throw new ActionError("bad_coordinates", $"Coördinaat {x},{y} valt buiten 0–999. Er is niet geklikt.");
        return (x.Value, y.Value);
    }

    // ---- from model point to physical pixel --------------------------------

    /// <summary>Finds the image the coordinates belong to and checks that its monitor still exists unchanged.</summary>
    Frame FrameFor(ToolCall c)
    {
        var latest = hub.Latest ?? throw new ActionError("no_frame", "Er is nog geen schermbeeld verzonden.");
        var f = latest;
        if (Num(c.Args["frame"]) is { } id && hub.Get((int)id) is { } named) f = named;
        else if (latest.AutoSwitched && hub.Previous is { } prev && !prev.SameView(latest) && c.Received - latest.SentAt < TimeSpan.FromSeconds(1.5))
            throw new ActionError("stale_frame", "Het beeld is net naar een ander scherm gegaan. Kijk naar het nieuwe beeld en geef nieuwe coördinaten.");
        if (!f.SameView(latest)) throw new ActionError("stale_frame", $"Frame {f.Id} toont een ander scherm of een andere zoom dan het huidige beeld. Gebruik het nieuwe beeld.");
        if (!MonitorInfo.All().Any(m => m.Device == f.Monitor.Device && m.Bounds == f.Monitor.Bounds))
            throw new ActionError("stale_frame", "De schermindeling of resolutie is veranderd. Gebruik het nieuwe beeld.");
        return f;
    }

    static Point Pixel(Frame f, double x, double y) =>
        f.ToScreen(x, y) ?? throw new ActionError("bad_coordinates", $"Punt {x},{y} ligt in de zwarte balk onder het schermbeeld. Er is niet geklikt.");

    /// <summary>
    /// Compares the area around the target with what the model saw. If it really changed, the action is refused once and the
    /// model gets a new image. A second try at the same place always goes through, so moving content can never block clicking.
    /// </summary>
    byte[]? CheckCurrent(Frame f, double nx, double ny, Point p, nint root)
    {
        if (Mode is "game" or "minecraft") return null;
        var now = ScreenCapture.GrayNow(f);
        double change = Frame.PatchChange(f.Gray, now, f.ImageW, f.ImageH, f.ToImage(p), 36);
        bool newWindow = root != 0 && f.Windows.Count is > 0 and < 80 && f.Windows.All(w => w.Hwnd != root);
        if (change > 0.15 || newWindow)
        {
            var latest = hub.Latest!;
            bool second = _refused is { } r && Math.Abs(r.x - nx) <= 40 && Math.Abs(r.y - ny) <= 40 && latest.Id > r.latestFrame;
            if (!second)
            {
                _refused = (nx, ny, latest.Id);
                throw new ActionError("screen_changed", $"Het scherm is op die plek veranderd sinds frame {f.Id} ({(newWindow ? "nieuw venster" : $"{change:P0} anders")}). Er is niet geklikt. Kijk naar het nieuwe beeld en geef opnieuw coördinaten.");
            }
            Log.Info("Doel verandert steeds; tweede poging wordt uitgevoerd.");
        }
        _refused = null;
        return now;
    }

    readonly record struct Target(nint Root, string Title, string Process, uint Pid, bool MaybeElevated);

    Target WindowAt(Point p)
    {
        if (!Native.InputDesktopAvailable()) throw new ActionError("desktop_locked", "Het scherm is vergrendeld of er staat een UAC-venster open. Dat kan alleen de gebruiker bedienen.");
        var h = Native.WindowFromPoint(new() { X = p.X, Y = p.Y });
        if (h == 0) return new(0, "", "?", 0, false);
        var root = Native.GetAncestor(h, Native.GA_ROOT);
        if (root == 0) root = h;
        return Describe(root);
    }

    Target Describe(nint root)
    {
        uint pid = Native.Pid(root);
        if (pid == Environment.ProcessId) throw new ActionError("own_window", "Op die plek staat een venster van Glide zelf. Sluit of verplaats het eerst.");
        var proc = Native.ProcessName(pid);
        int own = Native.Integrity((uint)Environment.ProcessId) ?? 0x2000;
        var theirs = Native.Integrity(pid);
        if (theirs > own)
            throw new ActionError("elevated_window", $"'{Native.Title(root)}' draait als administrator. Windows blokkeert daarom invoer van Glide. Start Glide als administrator via Instellingen.");
        return new(root, Native.Title(root), proc, pid, theirs is null && own < 0x3000);
    }

    async Task Gate(ToolCall c, string what, string? localReason, CancellationToken ct)
    {
        var risk = Str(c.Args, "risk").ToLowerInvariant();
        if (localReason == null && risk is not ("risky" or "unclear")) return;
        var why = localReason ?? (risk == "unclear" ? "De bedoeling is niet duidelijk" : "Dit is een risicovolle actie");
        Log.Info($"Bevestiging gevraagd: {what} ({why})");
        if (!await Confirm(what, why, ct)) throw new ActionError("denied_by_user", "De gebruiker heeft dit niet toegestaan. Doe deze stap niet.");
    }

    /// <summary>Checks that Windows really passed our button presses on.</summary>
    async Task<bool> Observed(int downsBefore, int movesBefore, int expected)
    {
        var w = input.Watcher;
        if (!w.Active) return false;
        for (int i = 0; i < 40 && w.Downs - downsBefore < expected; i++) await Task.Delay(8);
        int seen = w.Downs - downsBefore;
        if (seen >= expected) return true;
        if (seen == 0 && w.Moves == movesBefore) return false; // the watcher itself is not receiving anything
        throw new ActionError("input_not_observed", $"Windows heeft {seen} van de {expected} klikken doorgegeven. Een ander programma houdt de muisinvoer mogelijk tegen.");
    }

    // ---- mouse tools -------------------------------------------------------

    async Task<JsonObject> Click(ToolCall c, CancellationToken ct)
    {
        var (nx, ny) = XY(c.Args);
        var f = FrameFor(c);
        var p = Pixel(f, nx, ny);
        var b = Button(c.Args);
        int count = Int(c.Args, "count", 1, 1, 3), repeat = Int(c.Args, "repeat", 1, 1, 30);
        if (_lastClick is { } l && l.b == b && Math.Abs(l.p.X - p.X) <= 8 && Math.Abs(l.p.Y - p.Y) <= 8 && (c.Received <= l.done || hub.Latest!.Id <= l.latestFrame))
            throw new ActionError("duplicate_click", "Hier is net al geklikt en het nieuwe beeld was nog niet bekeken. Er is geen tweede klik gedaan. Bekijk eerst het nieuwe beeld.");

        var what = Str(c.Args, "target") is { Length: > 0 } t ? t : "deze plek";
        Activity?.Invoke($"Klikt op {what}");
        using var _ = Uncover(p);
        var win = WindowAt(p);
        var before = CheckCurrent(f, nx, ny, p, win.Root);
        var local = Mode is "game" or "minecraft" ? null : Safety.RiskyControl(UiaProbe.NameAt(p));
        await Gate(c, $"Klikken op {what} in '{win.Title}'", local, ct);
        if (local != null || Str(c.Args, "risk") is "risky" or "unclear") { win = WindowAt(p); before = CheckCurrent(f, nx, ny, p, win.Root); }

        var r = await ClickAt(f, p, b, count, repeat, Modifiers(c.Args), win, before, ct);
        return r;
    }

    async Task<JsonObject> ClickAt(Frame f, Point p, MouseBtn b, int count, int repeat, List<ushort> mods, Target win, byte[]? before, CancellationToken ct)
    {
        hub.ExpectSwitch();
        int downs = input.Watcher.Downs, moves = input.Watcher.Moves;
        await input.MoveTo(p, ct);
        await Task.Delay(30, ct);
        // Hover effects are fine, but another window sliding under the pointer is not.
        var now = WindowAt(p);
        if (now.Pid != win.Pid && now.Root != 0) throw new ActionError("screen_changed", $"Vlak voor de klik kwam '{now.Title}' ervoor te staan. Er is niet geklikt.");
        bool seen;
        try
        {
            foreach (var m in mods) input.KeyDown(m);
            for (int i = 0; i < repeat; i++)
            {
                await input.Click(b, count, ct);
                // Separate presses must not merge into a double click.
                if (i + 1 < repeat) await Task.Delay(SystemInformation.DoubleClickTime + 30, ct);
            }
            _lastClick = (p, b, DateTime.UtcNow, hub.Latest?.Id ?? 0);
            seen = await Observed(downs, moves, count * repeat);
        }
        finally { foreach (var m in Enumerable.Reverse(mods)) input.KeyUp(m); }

        bool? changed = before == null ? null : await Changed(f, before, ct);
        if (hub.Zoomed) hub.Zoom(null);
        if (win.MaybeElevated && changed == false)
            throw new ActionError("elevated_window", $"Er gebeurde niets in '{win.Title}'. Dat venster draait waarschijnlijk als administrator. Start Glide als administrator via Instellingen.");
        return new JsonObject
        {
            ["clicked"] = true, ["frame_used"] = f.Id, ["pixel"] = $"{p.X},{p.Y}", ["monitor"] = f.Monitor.Number, ["window"] = win.Title, ["app"] = win.Process,
            ["clicks_confirmed_by_windows"] = seen ? count * repeat : null, ["screen_changed"] = changed,
        };
    }

    /// <summary>Waits briefly until something visible happens.</summary>
    static async Task<bool> Changed(Frame f, byte[] before, CancellationToken ct)
    {
        for (int i = 0; i < 4; i++)
        {
            await Task.Delay(i == 0 ? 70 : 90, ct);
            if (Frame.TotalChange(before, ScreenCapture.GrayNow(f)) > 0.0004) return true;
        }
        return false;
    }

    async Task<JsonObject> Move(ToolCall c, CancellationToken ct)
    {
        var (nx, ny) = XY(c.Args);
        var f = FrameFor(c);
        var p = Pixel(f, nx, ny);
        WindowAt(p);
        await input.MoveTo(p, ct);
        await Task.Delay(250, ct);
        return new() { ["pixel"] = $"{p.X},{p.Y}", ["monitor"] = f.Monitor.Number };
    }

    async Task<JsonObject> Drag(ToolCall c, CancellationToken ct)
    {
        var (x1, y1) = XY(c.Args, "x1", "y1"); var (x2, y2) = XY(c.Args, "x2", "y2");
        var f = FrameFor(c);
        Point a = Pixel(f, x1, y1), z = Pixel(f, x2, y2);
        Activity?.Invoke("Sleept");
        using var u1 = Uncover(a); using var u2 = Uncover(z);
        var win = WindowAt(a);
        var before = CheckCurrent(f, x1, y1, a, win.Root);
        await Gate(c, $"Slepen in '{win.Title}'", null, ct);
        return await Strokes(f, [[a, z]], Button(c.Args), Modifiers(c.Args), 1400, win, before, ct);
    }

    async Task<JsonObject> Strokes(Frame f, List<List<Point>> strokes, MouseBtn b, List<ushort> mods, double speed, Target win, byte[]? before, CancellationToken ct)
    {
        hub.ExpectSwitch();
        int downs = input.Watcher.Downs, moves = input.Watcher.Moves;
        bool seen;
        try
        {
            foreach (var m in mods) input.KeyDown(m);
            foreach (var s in strokes) await input.Stroke(s, b, speed, ct);
            seen = await Observed(downs, moves, strokes.Count);
        }
        finally { foreach (var m in Enumerable.Reverse(mods)) input.KeyUp(m); }
        bool? changed = before == null ? null : await Changed(f, before, ct);
        if (hub.Zoomed) hub.Zoom(null);
        return new()
        {
            ["strokes_done"] = strokes.Count, ["frame_used"] = f.Id, ["window"] = win.Title, ["app"] = win.Process,
            ["strokes_confirmed_by_windows"] = seen ? strokes.Count : null, ["screen_changed"] = changed,
        };
    }

    async Task<JsonObject> Scroll(ToolCall c, CancellationToken ct)
    {
        var (nx, ny) = XY(c.Args);
        var f = FrameFor(c);
        var p = Pixel(f, nx, ny);
        int n = Int(c.Args, "amount", 5, 1, 30);
        Activity?.Invoke("Scrolt");
        using var _ = Uncover(p);
        var win = WindowAt(p);
        var before = ScreenCapture.GrayNow(f);
        await input.MoveTo(p, ct);
        var mods = Modifiers(c.Args);
        try
        {
            foreach (var m in mods) input.KeyDown(m);
            var (dy, dx) = Str(c.Args, "direction").ToLowerInvariant() switch
            {
                "up" => (n, 0), "down" => (-n, 0), "left" => (0, -n), "right" => (0, n),
                _ => throw new ActionError("bad_arguments", "Richting moet up, down, left of right zijn."),
            };
            await input.Scroll(dy, dx, ct);
        }
        finally { foreach (var m in Enumerable.Reverse(mods)) input.KeyUp(m); }
        return new() { ["scrolled"] = n, ["window"] = win.Title, ["screen_changed"] = await Changed(f, before, ct) };
    }

    // ---- drawing -----------------------------------------------------------

    Rectangle Box(Frame f, JsonObject a)
    {
        var (x1, y1) = XY(a, "x1", "y1"); var (x2, y2) = XY(a, "x2", "y2");
        Point p = Pixel(f, Math.Min(x1, x2), Math.Min(y1, y2)), q = Pixel(f, Math.Max(x1, x2), Math.Max(y1, y2));
        return Rectangle.FromLTRB(p.X, p.Y, Math.Max(q.X, p.X + 1), Math.Max(q.Y, p.Y + 1));
    }

    async Task<JsonObject> DrawAll(ToolCall c, Frame f, List<List<Point>> strokes, double speed, string label, CancellationToken ct)
    {
        Activity?.Invoke(label);
        var first = strokes[0][0];
        var covers = strokes.SelectMany(s => s).Select(p => Uncover(p)).Where(d => d != null).Take(1).ToList();
        try
        {
            var win = WindowAt(first);
            if (strokes.Any(s => WindowAt(s[0]).Pid != win.Pid))
                throw new ActionError("outside_window", $"De tekening valt deels buiten '{win.Title}'. Kies een kleiner vlak. Er is niets getekend.");
            var img = f.ToImage(first);
            var before = CheckCurrent(f, img.X * 1000.0 / f.ImageW, img.Y * 1000.0 / (f.ImageH + f.StripH), first, win.Root);
            return await Strokes(f, strokes, MouseBtn.Left, [], speed, win, before, ct);
        }
        finally { foreach (var d in covers) d!.Dispose(); }
    }

    Task<JsonObject> Draw(ToolCall c, CancellationToken ct)
    {
        var f = FrameFor(c);
        bool smooth = Bool(c.Args, "smooth", true);
        if (c.Args["strokes"] is not JsonArray { Count: > 0 } arr) throw new ActionError("bad_arguments", "Er zijn geen lijnen opgegeven.");
        if (arr.Count > 200) throw new ActionError("bad_arguments", "Maximaal 200 lijnen per keer.");
        var strokes = new List<List<Point>>();
        foreach (var s in arr)
        {
            var nums = ((s as JsonObject)?["points"] as JsonArray ?? s as JsonArray)?.SelectMany(n => n is JsonArray q ? q.Select(Num) : [Num(n)]).ToList() ?? [];
            if (nums.Count < 4 || nums.Count % 2 != 0 || nums.Any(n => n is null or < 0 or > 1000)) throw new ActionError("bad_coordinates", "Elke lijn heeft minstens twee punten nodig: x1,y1,x2,y2 van 0 tot 999.");
            var pts = new List<Point>();
            for (int i = 0; i < nums.Count; i += 2) pts.Add(Pixel(f, nums[i]!.Value, nums[i + 1]!.Value));
            strokes.Add(smooth && pts.Count > 2 ? Cursive.Smooth(pts.Select(p => (PointF)p).ToList(), f.Source) : pts);
        }
        return DrawAll(c, f, strokes, 1100, "Tekent", ct);
    }

    Task<JsonObject> DrawShape(ToolCall c, CancellationToken ct)
    {
        var f = FrameFor(c);
        var name = Str(c.Args, "shape").ToLowerInvariant();
        if (name == "line")
        {
            var (x1, y1) = XY(c.Args, "x1", "y1"); var (x2, y2) = XY(c.Args, "x2", "y2");
            return DrawAll(c, f, [[Pixel(f, x1, y1), Pixel(f, x2, y2)]], 1100, "Tekent een lijn", ct);
        }
        var b = Box(f, c.Args);
        double cx = b.Left + b.Width / 2.0, cy = b.Top + b.Height / 2.0, rx = b.Width / 2.0, ry = b.Height / 2.0;
        Point At(double x, double y) => new((int)Math.Round(cx + x * rx), (int)Math.Round(cy + y * ry));
        IEnumerable<Point> pts = name switch
        {
            "circle" => Enumerable.Range(0, 97).Select(i => At(Math.Sin(i * Math.PI / 48), -Math.Cos(i * Math.PI / 48))),
            "rectangle" => [At(-1, -1), At(1, -1), At(1, 1), At(-1, 1), At(-1, -1)],
            "triangle" => [At(0, -1), At(1, 1), At(-1, 1), At(0, -1)],
            "star" => Enumerable.Range(0, 11).Select(i => { double r = i % 2 == 0 ? 1 : 0.42, t = i * Math.PI / 5; return At(r * Math.Sin(t), -r * Math.Cos(t)); }),
            "heart" => Enumerable.Range(0, 97).Select(i => { double t = i * Math.PI / 48; return At(Math.Pow(Math.Sin(t), 3), -(13 * Math.Cos(t) - 5 * Math.Cos(2 * t) - 2 * Math.Cos(3 * t) - Math.Cos(4 * t) + 2.5) / 14.6); }),
            _ => throw new ActionError("bad_arguments", $"Onbekende vorm '{name}'."),
        };
        return DrawAll(c, f, [pts.ToList()], 1100, "Tekent", ct);
    }

    Task<JsonObject> WriteCursive(ToolCall c, CancellationToken ct)
    {
        var f = FrameFor(c);
        return DrawAll(c, f, Cursive.Layout(Str(c.Args, "text"), Box(f, c.Args)), 900, "Schrijft", ct);
    }

    // ---- keyboard tools ------------------------------------------------------

    Target Focused()
    {
        if (!Native.InputDesktopAvailable()) throw new ActionError("desktop_locked", "Het scherm is vergrendeld of er staat een UAC-venster open.");
        var h = Native.GetForegroundWindow();
        return h == 0 ? throw new ActionError("no_focus", "Er is geen actief venster. Klik eerst in het juiste venster.") : Describe(h);
    }

    async Task<JsonObject> TypeText(ToolCall c, CancellationToken ct)
    {
        var text = Str(c.Args, "text");
        if (text.Length == 0) throw new ActionError("empty_text", "Er is geen tekst om te typen.");
        if (text.Length > 20000) throw new ActionError("bad_arguments", "De tekst is te lang voor één keer.");
        if (Num(c.Args["x"]) != null && Num(c.Args["y"]) != null)
        {
            var (nx, ny) = XY(c.Args);
            var f = FrameFor(c); var p = Pixel(f, nx, ny);
            using var _ = Uncover(p);
            var win = WindowAt(p);
            var before = CheckCurrent(f, nx, ny, p, win.Root);
            await ClickAt(f, p, MouseBtn.Left, 1, 1, [], win, before, ct);
        }
        var t = Focused();
        bool enter = Bool(c.Args, "press_enter");
        var reason = Safety.RiskyText(text, t.Process) ?? (UiaProbe.FocusIsPassword() ? "Dit is een wachtwoordveld" : null);
        await Gate(c, $"Typen in '{t.Title}'", reason, ct);
        t = Focused();
        Activity?.Invoke("Typt");
        int keys = input.Watcher.KeyDowns;
        if (Bool(c.Args, "clear_first")) { await input.Press(InputController.ParseKeys("ctrl+a"), 0, ct); await input.Press(InputController.ParseKeys("delete"), 0, ct); }
        // Focus can jump while typing long text: check between blocks so text never lands in another app.
        foreach (var part in text.ReplaceLineEndings("\n").Chunk(60))
        {
            var fg = Native.GetForegroundWindow();
            if (fg != t.Root && Native.Pid(fg) != t.Pid) throw new ActionError("focus_lost", $"'{t.Title}' verloor de focus tijdens het typen. Het typen is gestopt; controleer wat er al staat.");
            await input.Type(new string(part), ct);
        }
        if (enter) await input.Press([0x0D], 0, ct);
        await Task.Delay(80, ct);
        return new() { ["typed_characters"] = text.Length, ["window"] = t.Title, ["app"] = t.Process, ["confirmed_by_windows"] = input.Watcher.Active ? input.Watcher.KeyDowns > keys : null };
    }

    async Task<JsonObject> PressKeys(ToolCall c, CancellationToken ct)
    {
        var combo = Str(c.Args, "keys");
        var keys = InputController.ParseKeys(combo);
        // Win and Alt+Tab work without an active window.
        var title = keys.Contains(0x5B) ? "Windows" : Focused().Title;
        await Gate(c, $"Toets {combo} in '{title}'", Safety.RiskyKeys(combo), ct);
        Activity?.Invoke($"Toets {combo}");
        int before = input.Watcher.KeyDowns, n = Int(c.Args, "repeat", 1, 1, 100);
        hub.ExpectSwitch();
        for (int i = 0; i < n; i++) { await input.Press(keys, Int(c.Args, "hold_ms", 0, 0, 5000), ct); if (i + 1 < n) await Task.Delay(35, ct); }
        await Task.Delay(150, ct);
        return new() { ["pressed"] = combo, ["times"] = n, ["window"] = title, ["confirmed_by_windows"] = input.Watcher.Active ? input.Watcher.KeyDowns > before : null };
    }

    // ---- apps and view ---------------------------------------------------------

    async Task<JsonObject> OpenApp(ToolCall c, CancellationToken ct)
    {
        var name = Str(c.Args, "name").Trim();
        if (name.Length == 0) throw new ActionError("bad_arguments", "Geen app opgegeven.");
        await Gate(c, $"Openen: {name}", Safety.RiskyLaunch(name), ct);
        Activity?.Invoke($"Opent {name}");
        hub.ExpectSwitch();
        var before = ScreenCapture.TopWindows().Select(w => w.Hwnd).ToHashSet();
        var fg = Native.GetForegroundWindow();
        var opened = await Apps.Launch(name);
        for (int i = 0; i < 60; i++)
        {
            await Task.Delay(100, ct);
            var h = Native.GetForegroundWindow();
            if (h != 0 && Native.Pid(h) != Environment.ProcessId && (h != fg || !before.Contains(h)) && Native.Title(h).Length > 0)
            {
                await Task.Delay(250, ct);
                hub.ExpectSwitch();
                return new() { ["opened"] = opened, ["window"] = Native.Title(h), ["app"] = Native.ProcessName(Native.Pid(h)) };
            }
        }
        var fresh = ScreenCapture.TopWindows().FirstOrDefault(w => !before.Contains(w.Hwnd) && Native.Title(w.Hwnd).Length > 0 && Native.Pid(w.Hwnd) != Environment.ProcessId);
        if (fresh.Hwnd != 0) { Apps.ToFront(fresh.Hwnd); return new() { ["opened"] = opened, ["window"] = Native.Title(fresh.Hwnd) }; }
        return new() { ["opened"] = opened, ["window"] = null, ["message"] = "Gestart, maar nog geen nieuw venster gezien. Wacht even en kijk naar het beeld." };
    }

    static IEnumerable<(nint h, string title, string app)> Windows() => ScreenCapture.TopWindows()
        .Select(w => (w.Hwnd, Native.Title(w.Hwnd), Native.ProcessName(Native.Pid(w.Hwnd))))
        .Where(w => w.Item2.Length > 0 && w.Item2 != "Program Manager" && Native.Pid(w.Hwnd) != Environment.ProcessId);

    static JsonObject ListWindows()
    {
        var all = MonitorInfo.All();
        return new() { ["windows"] = new JsonArray(Windows().Take(40).Select(w => (JsonNode)new JsonObject { ["title"] = w.title, ["app"] = w.app, ["monitor"] = MonitorInfo.ForWindow(w.h, all)?.Number }).ToArray()) };
    }

    async Task<JsonObject> Focus(ToolCall c, CancellationToken ct)
    {
        var q = Str(c.Args, "title").Trim();
        nint found = 0;
        Native.EnumWindows((h, _) =>
        {
            if (q.Length > 0 && Native.IsWindowVisible(h) && Native.Pid(h) != Environment.ProcessId && Native.Title(h) is { Length: > 0 } t
                && (t.Contains(q, StringComparison.OrdinalIgnoreCase) || Native.ProcessName(Native.Pid(h)).Contains(q, StringComparison.OrdinalIgnoreCase))) { found = h; return false; }
            return true;
        }, 0);
        if (found == 0) throw new ActionError("window_not_found", $"Geen open venster gevonden voor '{q}'.");
        hub.ExpectSwitch();
        bool ok = Apps.ToFront(found);
        await Task.Delay(200, ct);
        return new() { ["ok"] = ok, ["window"] = Native.Title(found), ["message"] = ok ? null : "Windows hield het venster op de achtergrond. Klik op het pictogram in de taakbalk." };
    }

    Task<JsonObject> SetView(ToolCall c)
    {
        if (Num(c.Args["monitor"]) is { } m)
        {
            int n = MonitorInfo.All().Count;
            if (m < 0 || m > n) throw new ActionError("bad_arguments", $"Scherm {m} bestaat niet. Er zijn {n} schermen.");
            hub.Pin((int)m);
        }
        if (Bool(c.Args, "full")) hub.Zoom(null);
        else if (Num(c.Args["x1"]) != null)
        {
            var b = Box(FrameFor(c), c.Args);
            if (b.Width < 40 || b.Height < 24) b = Rectangle.Inflate(b, 60, 40);
            var mon = hub.Latest!.Monitor.Bounds;
            b.Intersect(mon);
            hub.Zoom(b);
        }
        return Task.FromResult(new JsonObject { ["message"] = "Het nieuwe beeld hoort bij deze weergave." });
    }

    static async Task<JsonObject> WaitFor(ToolCall c, CancellationToken ct)
    {
        await Task.Delay((int)(Math.Clamp(Num(c.Args["seconds"]) ?? 1, 0.2, 15) * 1000), ct);
        return [];
    }

    JsonObject TaskUpdate(ToolCall c)
    {
        var st = Str(c.Args, "status");
        TaskChanged?.Invoke(st, Str(c.Args, "next") is { Length: > 0 } n ? n : Str(c.Args, "goal"));
        return new() { ["message"] = st == "working" ? "Ga nu zelfstandig door met de volgende stap." : "Genoteerd." };
    }

    // ---- games -------------------------------------------------------------------

    JsonObject SetMode(ToolCall c)
    {
        var m = Str(c.Args, "mode").ToLowerInvariant();
        if (m is not ("normal" or "game" or "minecraft" or "chess")) throw new ActionError("bad_arguments", $"Onbekende modus '{m}'.");
        Mode = m;
        Activity?.Invoke("Modus: " + m);
        return new() { ["mode"] = m };
    }
    public void ResetMode() => Mode = "normal";

    async Task<JsonObject> GameInput(ToolCall c, CancellationToken ct)
    {
        if (Mode is not ("game" or "minecraft")) throw new ActionError("wrong_mode", "Zet eerst set_mode op 'minecraft' of 'game'.");
        if (c.Args["steps"] is not JsonArray { Count: > 0 and <= 12 } steps) throw new ActionError("bad_arguments", "Geef 1 tot 12 stappen.");
        // Parse everything first: a mistake in step 5 must not leave a half-played sequence.
        var plan = steps.Select(s => s as JsonObject ?? throw new ActionError("bad_arguments", "Ongeldige stap.")).Select(s => (
            keys: Str(s, "keys") is { Length: > 0 } k ? InputController.ParseKeys(k) : [], dx: Int(s, "look_x", 0, -4000, 4000), dy: Int(s, "look_y", 0, -4000, 4000),
            btn: Str(s, "button") is { Length: > 0 } ? Button(s) : (MouseBtn?)null, ms: Int(s, "ms", 100, 20, 5000))).ToList();
        var t = Focused();
        Activity?.Invoke("Speelt");
        foreach (var s in plan)
        {
            if (Native.Pid(Native.GetForegroundWindow()) != t.Pid) throw new ActionError("focus_lost", "Het spel is niet meer het actieve venster. Gestopt.");
            try
            {
                foreach (var k in s.keys) input.KeyDown(k);
                if (s.btn is { } b) input.Down(b);
                if (s.dx != 0 || s.dy != 0) { int look = Math.Min(s.ms, 400); await input.MoveRelative(s.dx, s.dy, look, ct); await Task.Delay(s.ms - look, ct); }
                else await Task.Delay(s.ms, ct);
            }
            finally
            {
                if (s.btn is { } b) input.Up(b);
                foreach (var k in s.keys) input.KeyUp(k);
            }
        }
        return new() { ["steps_done"] = plan.Count, ["window"] = t.Title };
    }

    async Task<JsonObject> ChessMove(ToolCall c, CancellationToken ct)
    {
        var f = FrameFor(c);
        var b = Box(f, c.Args);
        double ratio = (double)b.Width / b.Height;
        if (ratio is < 0.9 or > 1.1) throw new ActionError("bad_board", $"Het bordvak is {b.Width}x{b.Height} pixels en dus niet vierkant. Bepaal de hoeken van het 8x8-bord opnieuw.");
        bool white = Bool(c.Args, "white_at_bottom", true);
        Point Sq(string s)
        {
            s = s.Trim().ToLowerInvariant();
            if (s.Length != 2 || s[0] is < 'a' or > 'h' || s[1] is < '1' or > '8') throw new ActionError("bad_arguments", $"'{s}' is geen veld.");
            int col = s[0] - 'a', row = s[1] - '1';
            if (white) row = 7 - row; else col = 7 - col;
            return new(b.Left + (int)((col + 0.5) * b.Width / 8), b.Top + (int)((row + 0.5) * b.Height / 8));
        }
        string from = Str(c.Args, "from"), to = Str(c.Args, "to");
        Point p = Sq(from), q = Sq(to);
        if (p == q) throw new ActionError("bad_arguments", "Begin- en eindveld zijn gelijk.");
        Activity?.Invoke($"Speelt {from}-{to}");
        using var u1 = Uncover(p); using var u2 = Uncover(q);
        var win = WindowAt(p);
        var img = f.ToImage(p);
        var before = CheckCurrent(f, img.X * 1000.0 / f.ImageW, img.Y * 1000.0 / (f.ImageH + f.StripH), p, win.Root);
        await ClickAt(f, p, MouseBtn.Left, 1, 1, [], win, before, ct);
        await Task.Delay(120, ct);
        var r = await ClickAt(f, q, MouseBtn.Left, 1, 1, [], WindowAt(q), before, ct);
        r["move"] = $"{from}{to}";
        r["message"] = "Controleer op het nieuwe beeld of de zet is uitgevoerd.";
        return r;
    }
}
