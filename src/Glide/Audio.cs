using NAudio.Wave;

namespace Glide;

/// <summary>Microphone at 16 kHz and speaker at the model's sample rate, both 16-bit mono.</summary>
internal sealed class AudioIo : IDisposable
{
    readonly Settings _s;
    WaveInEvent? _in;
    WaveOutEvent? _out;
    BufferedWaveProvider? _buf;
    int _rate;
    readonly object _gate = new();
    double _echo = 300;
    DateTime _lastPlayed;

    public event Action<byte[]>? Chunk;
    public bool Muted { get; set; }
    public float Level { get; private set; }
    public float OutLevel { get; private set; }
    public bool HasMic { get; private set; }
    public bool Playing { get { lock (_gate) return _buf is { BufferedBytes: > 0 }; } }

    public AudioIo(Settings s) => _s = s;

    public static List<string> Mics() => Enumerable.Range(0, WaveInEvent.DeviceCount).Select(i => WaveInEvent.GetCapabilities(i).ProductName).ToList();
    public static List<string> Speakers()
    {
        int n; try { n = WaveInterop.waveOutGetNumDevs(); } catch (DllNotFoundException) { n = 0; }
        var l = new List<string>();
        for (int i = 0; i < n; i++)
            l.Add(WaveInterop.waveOutGetDevCaps(i, out var c, System.Runtime.InteropServices.Marshal.SizeOf<WaveOutCapabilities>()) == NAudio.MmResult.NoError ? c.ProductName : $"Apparaat {i + 1}");
        return l;
    }

    public void Start()
    {
        try
        {
            if (WaveInEvent.DeviceCount == 0) throw new InvalidOperationException("Er is geen microfoon gevonden.");
            _in = new WaveInEvent { DeviceNumber = _s.Microphone < WaveInEvent.DeviceCount ? _s.Microphone : -1, WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 40, NumberOfBuffers = 4 };
            _in.DataAvailable += (_, e) => OnMic(e.Buffer, e.BytesRecorded);
            _in.RecordingStopped += (_, e) => { if (e.Exception != null) { HasMic = false; Log.Warn("Microfoon gestopt: " + e.Exception.Message); } };
            _in.StartRecording();
            HasMic = true;
        }
        catch (Exception e) when (e is NAudio.MmException or InvalidOperationException) { _in?.Dispose(); _in = null; HasMic = false; Log.Warn("Microfoon niet beschikbaar: " + e.Message); }
    }

    static double Rms(byte[] b, int n)
    {
        double sum = 0; int c = n / 2;
        for (int i = 0; i + 1 < n; i += 2) { short v = (short)(b[i] | b[i + 1] << 8); sum += (double)v * v; }
        return c == 0 ? 0 : Math.Sqrt(sum / c);
    }

    void OnMic(byte[] b, int n)
    {
        var d = b.AsSpan(0, n).ToArray();
        double rms = Rms(d, n);
        Level = (float)Math.Min(1, rms / 5000);
        bool silent = Muted;
        if (!_s.Headphones)
        {
            // Through loudspeakers the microphone also hears Glide. Learn that level and only let clearly louder speech through.
            bool speaking = Playing || DateTime.UtcNow - _lastPlayed < TimeSpan.FromMilliseconds(250);
            if (speaking) { if (rms < _echo * 2.2) { _echo = _echo * 0.95 + Math.Max(rms, 60) * 0.05; silent = true; } }
        }
        // Silence is still sent: the full-duplex model needs a continuous stream.
        if (silent) Array.Clear(d);
        Chunk?.Invoke(d);
    }

    public void Play(byte[] pcm, int rate)
    {
        lock (_gate)
        {
            try
            {
                if (_out == null || rate != _rate)
                {
                    _out?.Dispose();
                    _rate = rate;
                    _buf = new BufferedWaveProvider(new WaveFormat(rate, 16, 1)) { BufferDuration = TimeSpan.FromMinutes(3), DiscardOnBufferOverflow = true };
                    _out = new WaveOutEvent { DeviceNumber = _s.Speaker, DesiredLatency = 120 };
                    _out.Init(_buf);
                    _out.Play();
                }
                _buf!.AddSamples(pcm, 0, pcm.Length);
                _lastPlayed = DateTime.UtcNow + _buf.BufferedDuration;
                OutLevel = (float)Math.Min(1, Rms(pcm, pcm.Length) / 7000);
            }
            catch (NAudio.MmException e) { Log.Warn("Geluid afspelen mislukt: " + e.Message); _out?.Dispose(); _out = null; }
        }
    }

    public void StopPlayback() { lock (_gate) { _buf?.ClearBuffer(); _lastPlayed = DateTime.MinValue; OutLevel = 0; } }

    public void Dispose()
    {
        try { _in?.StopRecording(); } catch (NAudio.MmException) { }
        _in?.Dispose();
        lock (_gate) { _out?.Dispose(); _out = null; _buf = null; }
    }
}
