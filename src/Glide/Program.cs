using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Glide;

internal static class App
{
    static Mutex? _mutex;
    public static Icon Icon { get; } = new(typeof(App).Assembly.GetManifestResourceStream("glide.ico")!);
    public static bool IsAdmin { get { using var id = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); } }

    public static bool ClaimSingleInstance() { _mutex = new Mutex(true, "Local\\Glide.App", out bool first); if (!first) { _mutex.Dispose(); _mutex = null; } return first; }
    public static void ReleaseSingleInstance() { _mutex?.ReleaseMutex(); _mutex?.Dispose(); _mutex = null; }

    [STAThread]
    static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Native.timeBeginPeriod(1);
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch (IOException) { }
        if (args is ["--testtarget", var log, ..]) { SelfTestTarget.Run(log); return 0; }
        if (args is ["--selftest", ..]) return SelfTest.Run(args.ElementAtOrDefault(1), args.Contains("apps"));

        if (!ClaimSingleInstance()) { MessageBox.Show("Glide is al gestart. Kijk naar de zwevende balk of het pictogram naast de klok.", "Glide"); return 0; }
        Log.Cleanup();
        Log.Info($"Glide 0.02 gestart op {RuntimeInformation.OSDescription}.");
        foreach (var m in MonitorInfo.All()) Log.Info($"Scherm {m.Number}: {m.Bounds} schaal {m.ScalePercent}%");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Onverwachte fout: " + e.ExceptionObject);
        Application.ThreadException += (_, e) => Log.Error("Onverwachte fout: " + e.Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Warn("Achtergrondfout: " + e.Exception.GetBaseException().Message); e.SetObserved(); };
        Application.Run(new Main_());
        return 0;
    }

    sealed class Main_ : ApplicationContext
    {
        readonly Settings _s = Settings.Load();
        readonly Agent _agent;
        readonly Overlay _overlay;
        readonly NotifyIcon _tray;
        readonly HotKeys _keys;
        SettingsForm? _settings;
        TextEntry? _text;

        public Main_()
        {
            _agent = new Agent(_s);
            _overlay = new Overlay(_s, _agent);
            _agent.Exec.Confirm = _overlay.Ask;
            _agent.Exec.Uncover = _overlay.Uncover;
            _overlay.OpenSettings += ShowSettings;
            _overlay.OpenText += () => { if (_text is { IsDisposed: false }) { _text.Activate(); return; } _text = new TextEntry(_agent, _overlay.Location); _text.Show(); _text.Activate(); };
            var menu = new ContextMenuStrip();
            menu.Items.Add("Start / stop\tCtrl+Alt+G", null, (_, _) => Toggle());
            menu.Items.Add("Instellingen", null, (_, _) => ShowSettings());
            menu.Items.Add("Diagnose", null, (_, _) => new DiagnosticsForm(false).Show());
            menu.Items.Add("Afsluiten", null, (_, _) => ExitThread());
            _tray = new NotifyIcon { Icon = App.Icon, Text = "Glide", Visible = true, ContextMenuStrip = menu };
            _tray.DoubleClick += (_, _) => Toggle();
            _keys = new HotKeys(Toggle, () => _agent.Muted = !_agent.Muted);
            _overlay.Show();
            if (Environment.GetEnvironmentVariable("GLIDE_AUTOSTART") == "1") _agent.Start();
            else if (_s.ApiKey.Length == 0) ShowSettings();
        }

        void Toggle() { if (_agent.Running) _agent.Stop(); else _agent.Start(); }
        void ShowSettings()
        {
            if (_settings is { IsDisposed: false }) { _settings.Activate(); return; }
            _settings = new SettingsForm(_s, _overlay, _agent); _settings.Show(); _settings.Activate();
        }
        protected override void ExitThreadCore() { _tray.Visible = false; _tray.Dispose(); _keys.DestroyHandle(); _agent.Dispose(); base.ExitThreadCore(); }
    }

    sealed class HotKeys : NativeWindow
    {
        [DllImport("user32")] static extern bool RegisterHotKey(nint h, int id, uint mod, uint vk);
        readonly Action _toggle, _mute;
        public HotKeys(Action toggle, Action mute)
        {
            _toggle = toggle; _mute = mute;
            CreateHandle(new CreateParams());
            if (!RegisterHotKey(Handle, 1, 0x4003, 'G')) Log.Warn("Sneltoets Ctrl+Alt+G is al in gebruik.");
            RegisterHotKey(Handle, 2, 0x4003, 'M');
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x312) { if (m.WParam == 1) _toggle(); else _mute(); return; }
            base.WndProc(ref m);
        }
    }
}
