using System.Runtime.InteropServices;
using System.Diagnostics;

namespace Glide;

internal sealed class TextEntry : Form
{
    public TextEntry(Agent agent, Point above)
    {
        Text = "Typ een opdracht voor Glide"; FormBorderStyle = FormBorderStyle.FixedToolWindow; TopMost = true; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi; AutoScaleDimensions = new(96, 96); ClientSize = new(384, 44); KeyPreview = true;
        var box = new TextBox { Left = 8, Top = 9, Width = 368, Font = new("Segoe UI", 11f) };
        Controls.Add(box);
        Load += (_, _) => { var wa = Screen.FromPoint(above).WorkingArea; Location = new(Math.Clamp(above.X, wa.Left, wa.Right - Width), Math.Max(wa.Top, above.Y - Height - 6)); };
        box.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || box.Text.Trim().Length == 0) return;
            e.SuppressKeyPress = true; var t = box.Text.Trim(); Close(); await agent.SendText(t);
        };
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }
}

internal sealed class SettingsForm : Form
{
    public SettingsForm(Settings s, Overlay overlay, Agent agent)
    {
        Text = "Glide 0.02 – Instellingen"; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi; AutoScaleDimensions = new(96, 96); Font = new("Segoe UI", 9.5f); BackColor = Color.White;
        ClientSize = new(560, 560); Icon = App.Icon;
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new(16), AutoScroll = true };
        t.ColumnStyles.Add(new(SizeType.Absolute, 170)); t.ColumnStyles.Add(new(SizeType.Percent, 100));
        Controls.Add(t);
        T Row<T>(string label, T c) where T : Control
        {
            c.Dock = DockStyle.Fill; c.Margin = new(3, 4, 3, 4);
            t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new(3, 8, 3, 4) }); t.Controls.Add(c); return c;
        }
        ComboBox Pick(string label, IEnumerable<string> items, int sel) { var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }; c.Items.AddRange(items.Cast<object>().ToArray()); c.SelectedIndex = Math.Clamp(sel, 0, c.Items.Count - 1); return Row(label, c); }
        CheckBox Check(string text, bool v) { var c = new CheckBox { Text = text, Checked = v, AutoSize = true }; return Row("", c); }

        bool hasKey = s.EncryptedKey != null;
        var key = Row("Gemini API-sleutel", new TextBox { UseSystemPasswordChar = true, PlaceholderText = hasKey ? "Opgeslagen – laat leeg om te behouden" : "Plak hier je sleutel" });
        var link = new LinkLabel { Text = "Sleutel aanmaken in Google AI Studio", AutoSize = true }; Row("", link);
        link.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo("https://aistudio.google.com/apikey") { UseShellExecute = true })?.Dispose();
        string[] models = [Settings.DefaultModel, Settings.DuplexModel];
        var model = Pick("Model", ["Gemini 4 Live (standaard)", "Gemini Live Duplex 1 (hoort en spreekt tegelijk)"], Math.Max(0, Array.IndexOf(models, s.Model)));
        string[] levels = ["minimal", "low", "medium", "high"];
        var think = Pick("Denkniveau", ["Minimaal (snelst)", "Laag", "Gemiddeld", "Hoog (nauwkeurigst)"], Array.IndexOf(levels, s.ThinkingLevel));
        var voice = Row("Stem", new TextBox { Text = s.Voice, PlaceholderText = "Leeg = standaardstem van het model" });
        List<string> mics = [], spk = [];
        try { mics = AudioIo.Mics(); spk = AudioIo.Speakers(); } catch (Exception e) when (e is NAudio.MmException or DllNotFoundException) { Log.Warn("Audioapparaten: " + e.Message); }
        var mic = Pick("Microfoon", mics.Prepend("Windows-standaard"), s.Microphone + 1);
        var speaker = Pick("Luidspreker", spk.Prepend("Windows-standaard"), s.Speaker + 1);
        var mons = MonitorInfo.All();
        var monitor = Pick("Scherm", mons.Select(m => $"Scherm {m.Number}: {m.Bounds.Width}×{m.Bounds.Height}, {m.ScalePercent}%").Prepend("Volg het actieve venster"), s.Monitor);
        var speed = Row("Snelheid muis", new TrackBar { Minimum = 0, Maximum = 400, TickFrequency = 100, Value = 400 - Math.Clamp(s.PointerMs, 0, 400), Height = 36 });
        var head = Check("Ik gebruik een koptelefoon (aanbevolen)", s.Headphones);
        var obs = Check("Toon de Glide-balk in OBS en andere schermopnames", s.ShowInCapture);

        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 92, Padding = new(12, 6, 12, 6) };
        Button B(string text, EventHandler h) { var b = new Button { Text = text, AutoSize = true, Padding = new(6, 3, 6, 3) }; b.Click += h; bar.Controls.Add(b); return b; }
        B("Opslaan", (_, _) =>
        {
            if (key.Text.Trim().Length > 0) s.ApiKey = key.Text;
            s.Model = models[model.SelectedIndex]; s.ThinkingLevel = levels[think.SelectedIndex]; s.Voice = voice.Text.Trim();
            s.Microphone = mic.SelectedIndex - 1; s.Speaker = speaker.SelectedIndex - 1; s.Monitor = monitor.SelectedIndex; s.PointerMs = 400 - speed.Value; s.Headphones = head.Checked;
            bool cap = s.ShowInCapture != obs.Checked; s.ShowInCapture = obs.Checked;
            try { s.Save(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(this, "Opslaan mislukt: " + e.Message, "Glide"); return; }
            if (cap) overlay.CaptureSettingChanged();
            if (agent.Running) MessageBox.Show(this, "Opgeslagen. Stop en start Glide om model en geluid te wijzigen.", "Glide");
            Close();
        });
        B("Test bediening", (_, _) => { if (agent.Running) agent.Stop(); new DiagnosticsForm(true).Show(); });
        B("Diagnose", (_, _) => new DiagnosticsForm(false).Show());
        if (!App.IsAdmin) B("Start als administrator", (_, _) =>
        {
            try { App.ReleaseSingleInstance(); Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" })?.Dispose(); Application.Exit(); }
            catch (System.ComponentModel.Win32Exception) { App.ClaimSingleInstance(); } // the user cancelled the UAC prompt
        });
        B("Annuleren", (_, _) => Close());
        Controls.Add(bar);
    }
}

internal sealed class DiagnosticsForm : Form
{
    readonly TextBox _box = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new("Consolas", 9.5f), BackColor = Color.White };

    public DiagnosticsForm(bool runTest)
    {
        Text = "Glide – Diagnose"; ClientSize = new(920, 520); Icon = App.Icon; StartPosition = FormStartPosition.CenterScreen; AutoScaleMode = AutoScaleMode.Dpi; AutoScaleDimensions = new(96, 96);
        Controls.Add(_box);
        var copy = new Button { Text = "Alles kopiëren", Dock = DockStyle.Bottom, Height = 34 };
        copy.Click += (_, _) => { try { Clipboard.SetText(_box.Text); copy.Text = "Gekopieerd"; } catch (ExternalException) { copy.Text = "Klembord bezet, probeer opnieuw"; } };
        Controls.Add(copy);
        void Add(string l) { if (IsHandleCreated && !IsDisposed) try { BeginInvoke(() => _box.AppendText(l + Environment.NewLine)); } catch (InvalidOperationException) { } }
        Load += async (_, _) =>
        {
            _box.AppendText($"Glide 0.02 – {Environment.OSVersion} – administrator: {(App.IsAdmin ? "ja" : "nee")}{Environment.NewLine}Logbestand: {Log.FilePath}{Environment.NewLine}");
            foreach (var m in MonitorInfo.All()) _box.AppendText($"Scherm {m.Number}: {m.Bounds.Width}×{m.Bounds.Height} op {m.Bounds.Left},{m.Bounds.Top}, schaal {m.ScalePercent}%{(m.Primary ? " (hoofdscherm)" : "")}{Environment.NewLine}");
            _box.AppendText(Environment.NewLine);
            if (!runTest) { foreach (var l in Log.Snapshot()) _box.AppendText(l + Environment.NewLine); Log.Line += Add; FormClosed += (_, _) => Log.Line -= Add; return; }
            _box.AppendText("Echte muis- en toetsenbordtest. Raak muis en toetsenbord even niet aan…" + Environment.NewLine);
            // Test away from this window, in a separate process, exactly like normal use.
            WindowState = FormWindowState.Minimized;
            var report = Path.Combine(Log.Folder, "zelftest.txt");
            try
            {
                if (File.Exists(report)) File.Delete(report);
                using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--selftest", report }, UseShellExecute = false })!;
                await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
                _box.AppendText(File.Exists(report) ? File.ReadAllText(report) : "De test gaf geen rapport.");
            }
            catch (Exception e) when (e is TimeoutException or IOException or System.ComponentModel.Win32Exception) { _box.AppendText("De test kon niet worden afgerond: " + e.Message); }
            WindowState = FormWindowState.Normal; Activate();
        };
    }
}
