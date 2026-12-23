namespace Glide;

/// <summary>Captures and streams the screen, and remembers which frames the model has seen.</summary>
internal sealed class FrameHub(ScreenCapture capture)
{
    readonly List<Frame> _sent = [];
    readonly object _gate = new();
    readonly SemaphoreSlim _wake = new(0, 1);
    TaskCompletionSource<Frame>? _waiter;
    DateTime _lastSend = DateTime.MinValue;
    Rectangle? _zoom;
    int _pinned;
    string? _lastDevice;
    volatile bool _expectSwitch;

    /// <summary>The Live API accepts at most one image per second; faster frames are dropped by the server.</summary>
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromMilliseconds(1000);
    public Func<Frame, CancellationToken, Task>? Send { get; set; }
    public ScreenCapture Capture => capture;

    public Frame? Latest { get { lock (_gate) return _sent.LastOrDefault(); } }
    public Frame? Previous { get { lock (_gate) return _sent.Count > 1 ? _sent[^2] : null; } }
    public Frame? Get(int id) { lock (_gate) return _sent.FirstOrDefault(f => f.Id == id); }
    public void Clear() { lock (_gate) _sent.Clear(); _zoom = null; }

    /// <summary>0 follows the active window.</summary>
    public void Pin(int monitor) { _pinned = monitor; _zoom = null; _expectSwitch = true; }
    public int Pinned => _pinned;
    public void Zoom(Rectangle? r) { _zoom = r; _expectSwitch = true; }
    public bool Zoomed => _zoom != null;
    /// <summary>Glide itself is about to change the active window, so a monitor switch is expected.</summary>
    public void ExpectSwitch() => _expectSwitch = true;

    MonitorInfo Target(List<MonitorInfo> all)
    {
        if (all.Count == 0) throw new InvalidOperationException("Windows meldt geen actief scherm.");
        if (_pinned > 0 && all.FirstOrDefault(m => m.Number == _pinned) is { } p) return p;
        var fg = Native.GetForegroundWindow();
        // Glide's own windows never move the view.
        if (fg != 0 && Native.Pid(fg) != Environment.ProcessId && MonitorInfo.ForWindow(fg, all) is { } m2) return m2;
        return all.FirstOrDefault(m => m.Device == _lastDevice) ?? all[0];
    }

    Frame Take()
    {
        var all = MonitorInfo.All();
        var mon = Target(all);
        bool moved = _lastDevice != null && _lastDevice != mon.Device;
        if (moved || (_zoom is { } z && !mon.Bounds.Contains(z))) _zoom = null;
        bool auto = moved && !_expectSwitch;
        _expectSwitch = false; _lastDevice = mon.Device;
        return capture.Capture(mon, _zoom, all.Count, auto);
    }

    /// <summary>Waits until an image taken after this call has been sent to the model.</summary>
    public async Task<Frame> FreshAsync(CancellationToken ct)
    {
        TaskCompletionSource<Frame> w;
        lock (_gate) w = _waiter ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { _wake.Release(); } catch (SemaphoreFullException) { }
        return await w.Task.WaitAsync(TimeSpan.FromSeconds(6), ct);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        int errors = 0;
        while (!ct.IsCancellationRequested)
        {
            var wait = _lastSend + MinInterval - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            TaskCompletionSource<Frame>? w;
            lock (_gate) { w = _waiter; _waiter = null; }
            try
            {
                var f = Take();
                _lastSend = DateTime.UtcNow;
                if (Send != null) await Send(f, ct);
                f.SentAt = DateTime.UtcNow;
                lock (_gate) { _sent.Add(f); if (_sent.Count > 14) _sent.RemoveAt(0); }
                w?.TrySetResult(f);
                errors = 0;
            }
            catch (OperationCanceledException) { w?.TrySetCanceled(ct); throw; }
            catch (Exception e)
            {
                _lastSend = DateTime.UtcNow;
                if (errors++ % 10 == 0) Log.Warn("Schermbeeld niet verzonden: " + e.Message);
                w?.TrySetException(new ActionError("no_screen", "Er kon geen actueel schermbeeld worden gemaakt: " + e.Message));
            }
            await _wake.WaitAsync(MinInterval, ct);
        }
    }
}
