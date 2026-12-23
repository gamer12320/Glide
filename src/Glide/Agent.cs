using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Glide;

internal enum AgentState { Off, Connecting, Listening, Speaking, Acting, Confirming, Error }

/// <summary>Ties microphone, screen, Gemini and input together, and keeps long tasks going.</summary>
internal sealed class Agent : IDisposable
{
    readonly Settings _s;
    readonly InputWatcher _watcher;
    public InputController Input { get; }
    public FrameHub Hub { get; }
    public Executor Exec { get; }

    CancellationTokenSource? _cts;
    Task? _loop;
    AudioIo? _audio;
    LiveClient? _live;
    int _generation, _pending, _nudges;
    volatile bool _taskActive;
    string _taskNote = "";
    CancellationTokenSource? _nudgeTimer;
    readonly StringBuilderBuffer _user = new(), _model = new();

    public event Action<AgentState, string>? StateChanged;
    public event Action<string, bool>? Caption;
    public AgentState State { get; private set; }
    public bool Running => _cts != null;
    public bool Muted { get => _audio?.Muted ?? false; set { if (_audio != null) _audio.Muted = value; } }
    public float Level => Math.Max(_audio is { Muted: false } a ? a.Level : 0, _audio?.Playing == true ? _audio.OutLevel : 0);
    public string TaskNote => _taskActive ? _taskNote : "";

    sealed class StringBuilderBuffer
    {
        string _t = ""; DateTime _last;
        public string Add(string s) { if (DateTime.UtcNow - _last > TimeSpan.FromSeconds(2.5)) _t = ""; _last = DateTime.UtcNow; _t += s; if (_t.Length > 220) _t = _t[^220..]; return _t.TrimStart(); }
        public void Reset() => _t = "";
    }

    public Agent(Settings s)
    {
        _s = s;
        _watcher = new InputWatcher();
        Input = new InputController(_watcher) { PointerMs = s.PointerMs };
        Hub = new FrameHub(new ScreenCapture());
        Exec = new Executor(Hub, Input);
        Exec.Activity += t => Set(AgentState.Acting, t);
        Exec.TaskChanged += (st, note) =>
        {
            _taskActive = st == "working"; _taskNote = note; _nudges = 0;
            Log.Info($"Taak: {st} {note}");
        };
        Exec.Finished += (_, r) => { if (r["code"]?.GetValue<string>() == "internal_error") Caption?.Invoke(r["message"]!.GetValue<string>(), false); };
        _watcher.EmergencyStop += () => { if (Running) { Log.Info("Noodstop: twee keer Esc."); Stop(); } };
    }

    void Set(AgentState st, string text) { State = st; StateChanged?.Invoke(st, text); }

    public void Start()
    {
        if (Running) return;
        if (_s.ApiKey.Length == 0) { Set(AgentState.Error, "Vul eerst je Gemini API-sleutel in bij Instellingen."); return; }
        _cts = new();
        _taskActive = false; _nudges = 0; _pending = 0;
        Exec.ResetMode();
        Hub.Clear(); Hub.Pin(_s.Monitor);
        Input.PointerMs = _s.PointerMs;
        Hub.Capture.MaxWidth = _s.IsDuplex ? 1280 : 1600;
        var ct = _cts.Token;
        var previous = _loop;
        // A quick stop/start must not leave two sessions sharing the microphone.
        _loop = Task.Run(async () => { if (previous != null) await previous; await Loop(ct); });
    }

    /// <summary>Stops everything at once: input, sound and connection.</summary>
    public void Stop()
    {
        var c = Interlocked.Exchange(ref _cts, null);
        if (c == null) return;
        _taskActive = false;
        c.Cancel();
        Exec.StopAll();
        _audio?.StopPlayback();
        Set(AgentState.Off, "Gestopt");
    }

    public async Task SendText(string text)
    {
        var live = _live; var ct = _cts?.Token ?? default;
        if (live == null || !Running) { Set(AgentState.Error, "Start Glide eerst."); return; }
        try { _nudges = 0; Caption?.Invoke(text, true); await live.SendText(text, ct); }
        catch (LiveError e) { Caption?.Invoke(e.Message, false); }
        catch (OperationCanceledException) { }
    }

    async Task Loop(CancellationToken ct)
    {
        int fails = 0;
        var since = DateTime.MaxValue;
        var audio = _audio = new AudioIo(_s);
        LiveClient client = _s.IsDuplex ? new DuplexClient(_s) : new BidiClient(_s);
        var mic = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(50) { FullMode = BoundedChannelFullMode.DropOldest });
        var undelivered = new ConcurrentQueue<(ToolCall, JsonObject)>();
        try
        {
            _audio.Chunk += b => mic.Writer.TryWrite(b);
            _audio.Start();
            CancellationTokenSource? leg = null;
            Wire(client, undelivered, () => leg?.Cancel(), ct);
            while (!ct.IsCancellationRequested)
            {
                leg = CancellationTokenSource.CreateLinkedTokenSource(ct);
                try
                {
                    Set(AgentState.Connecting, fails == 0 ? "Verbinden…" : "Opnieuw verbinden…");
                    await client.ConnectAsync(ct);
                    _live = client; Interlocked.Increment(ref _generation);
                    Log.Info($"Verbonden met {_s.Model}.");
                    since = DateTime.UtcNow;
                    Set(AgentState.Listening, _audio.HasMic ? "Ik luister" : "Geen microfoon: typ je opdracht");
                    Hub.Send = (f, c) => client.SendImage(f.Jpeg, c);
                    var rx = client.RunAsync(leg.Token);
                    var tx = PumpMic(client, mic.Reader, leg.Token);
                    var video = Hub.RunAsync(leg.Token);
                    await Redeliver(client, undelivered, ct);
                    var first = await Task.WhenAny(rx, tx, video);
                    leg.Cancel();
                    // Always let all three finish before the socket is reused.
                    try { await Task.WhenAll(rx, tx, video); } catch (Exception) when (first.IsFaulted) { }
                    await first;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Log.Info("Verbinding wordt vernieuwd."); }
                catch (LiveError e) when (!ct.IsCancellationRequested)
                {
                    Log.Warn(e.Message);
                    // Only a session that really lasted counts as recovered; otherwise a server that hangs up at once would be retried forever.
                    if (since != DateTime.MaxValue && DateTime.UtcNow - since > TimeSpan.FromSeconds(20)) fails = 0;
                    since = DateTime.MaxValue;
                    if (e.Fatal || ++fails > 6) { Fail(e.Message); return; }
                    if (fails is 2 or 4) client.Simplify();
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, Math.Pow(2, fails - 1))), ct);
                }
                finally { _live = null; leg.Cancel(); }
            }
        }
        catch (OperationCanceledException) { }
        catch (LiveError) when (ct.IsCancellationRequested) { }
        catch (Exception e) { Log.Error(e.ToString()); Fail("Onverwachte fout: " + e.Message); }
        finally
        {
            _nudgeTimer?.Cancel();
            await client.DisposeAsync();
            audio.Dispose();
        }
    }

    void Fail(string msg)
    {
        Interlocked.Exchange(ref _cts, null)?.Cancel();
        Exec.StopAll();
        Set(AgentState.Error, msg);
    }

    async Task PumpMic(LiveClient c, ChannelReader<byte[]> r, CancellationToken ct)
    {
        while (r.TryRead(out _)) { } // no stale speech after a reconnect
        if (_audio!.HasMic) { await foreach (var b in r.ReadAllAsync(ct)) await c.SendAudio(b, ct); return; }
        // Without a microphone the session still needs a running audio stream.
        var silence = new byte[3200];
        while (true) { await c.SendAudio(silence, ct); await Task.Delay(100, ct); }
    }

    static async Task Redeliver(LiveClient c, ConcurrentQueue<(ToolCall call, JsonObject result)> q, CancellationToken ct)
    {
        while (q.TryDequeue(out var r))
            if (c.AcceptsText) await c.SendText($"[Glide] De verbinding was even weg. Resultaat van {r.call.Name}: {r.result.ToJsonString()} Voer dit niet nogmaals uit.", ct);
    }

    void Wire(LiveClient c, ConcurrentQueue<(ToolCall, JsonObject)> undelivered, Action reconnect, CancellationToken ct)
    {
        c.Audio += (pcm, rate) => { if (ct.IsCancellationRequested) return; _audio!.Play(pcm, rate); if (State is AgentState.Listening) Set(AgentState.Speaking, ""); };
        c.Interrupted += () => { _audio!.StopPlayback(); if (State == AgentState.Speaking) Set(AgentState.Listening, "Ik luister"); };
        c.Transcript += (t, user, final) =>
        {
            if (user) { _nudges = 0; _model.Reset(); }
            var b = user ? _user : _model;
            Caption?.Invoke(final ? b.Add(t) : t, user);
        };
        c.ToolCancelled += Exec.Cancel;
        c.ReconnectWanted += async () =>
        {
            // Finish the current action first, so its result still reaches the model.
            for (int i = 0; i < 40 && Volatile.Read(ref _pending) > 0; i++) await Task.Delay(100, CancellationToken.None);
            reconnect();
        };
        // One queue: separate calls that arrive right after each other keep their order.
        var queue = Channel.CreateUnbounded<List<ToolCall>>(new() { SingleReader = true });
        c.ToolCalls += calls => { _nudgeTimer?.Cancel(); _nudges = 0; Interlocked.Increment(ref _pending); queue.Writer.TryWrite(calls); };
        _ = Task.Run(async () =>
        {
            var failedAt = DateTime.MinValue;
            try
            {
                await foreach (var calls in queue.Reader.ReadAllAsync(ct))
                {
                    int gen = _generation;
                    var results = new List<(ToolCall, JsonObject)>();
                    try
                    {
                        for (int i = 0; i < calls.Count; i++)
                        {
                            // Decided before the failure was known, so based on a wrong picture: typing now could end up anywhere.
                            if (calls[i].Received <= failedAt)
                            {
                                results.Add((calls[i], new() { ["ok"] = false, ["code"] = "skipped", ["message"] = "Overgeslagen omdat de vorige actie mislukte. Er is geen invoer gedaan. Bekijk het nieuwe beeld." }));
                                continue;
                            }
                            var r = await Exec.Run(calls[i], i == calls.Count - 1);
                            results.Add((calls[i], r));
                            if (r["ok"]?.GetValue<bool>() == false)
                            {
                                if (i < calls.Count - 1) try { await Hub.FreshAsync(ct); } catch (Exception e) when (e is ActionError or TimeoutException) { }
                                failedAt = DateTime.UtcNow;
                            }
                        }
                        if (gen == _generation && _live != null) await c.SendResults(results, ct);
                        else foreach (var r in results) undelivered.Enqueue(r);
                    }
                    catch (LiveError) { foreach (var r in results) undelivered.Enqueue(r); }
                    finally
                    {
                        if (Interlocked.Decrement(ref _pending) == 0 && !ct.IsCancellationRequested && (State is AgentState.Acting or AgentState.Confirming))
                            Set(AgentState.Listening, _taskActive ? _taskNote : "Ik luister");
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
        c.Idle += idle =>
        {
            if (idle && State == AgentState.Speaking) Set(AgentState.Listening, "Ik luister");
            if (idle && _taskActive && c.AcceptsText) Nudge(c, ct);
        };
    }

    /// <summary>A long task continues by itself: if the model falls silent halfway, it is asked to take the next step.</summary>
    void Nudge(LiveClient c, CancellationToken ct)
    {
        _nudgeTimer?.Cancel();
        var t = _nudgeTimer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(async () =>
        {
            try
            {
                while (_audio!.Playing) await Task.Delay(100, t.Token);
                await Task.Delay(1500, t.Token);
                if (!_taskActive || Volatile.Read(ref _pending) > 0) return;
                if (++_nudges > 4) { _taskActive = false; Set(AgentState.Listening, "De taak staat stil. Wat wil je dat ik doe?"); Log.Warn("Taak gepauzeerd: vier keer geen vervolgstap."); return; }
                await Hub.FreshAsync(t.Token);
                await c.SendText("[Glide] De taak is nog niet klaar. Bekijk het nieuwste beeld en voer direct de volgende stap uit, of meld task_update 'done' of 'blocked'.", t.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or LiveError or ActionError or TimeoutException) { }
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        Stop();
        try { _loop?.Wait(2500); } catch (AggregateException) { }
        _watcher.Dispose();
    }
}
