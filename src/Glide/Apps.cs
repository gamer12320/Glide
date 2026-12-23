using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Glide;

internal static class Apps
{
    static readonly Dictionary<string, string> Dutch = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kladblok"] = "notepad", ["rekenmachine"] = "calc", ["verkenner"] = "explorer", ["bestandsverkenner"] = "explorer", ["file explorer"] = "explorer",
        ["taakbeheer"] = "taskmgr", ["instellingen"] = "ms-settings:", ["settings"] = "ms-settings:", ["calculator"] = "calc",
    };

    /// <summary>Web address, built-in Windows app, or any installed app (the same list as the Start menu, Store apps included).</summary>
    public static async Task<string> Launch(string name)
    {
        if (Dutch.TryGetValue(name, out var alias)) { TryStart(alias, name); return name; }
        if (Uri.TryCreate(name, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ms-settings") { TryStart(name, name); return name; }
        if (name.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) { TryStart("https://" + name, name); return name; }
        var hit = await OnSta(() => FindInstalled(name));
        if (hit is { } h)
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "shell:AppsFolder\\" + h.id }, UseShellExecute = false })?.Dispose();
            return h.name;
        }
        // "canva.com" without https:// is a web address, not a program.
        bool site = !name.Contains(' ') && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && System.Text.RegularExpressions.Regex.IsMatch(name, @"^[\w-]+(\.[\w-]+)*\.[a-z]{2,}(/\S*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) && !File.Exists(name);
        TryStart(site ? "https://" + name : name, name);
        return name;
    }

    static void TryStart(string what, string name)
    {
        try { Start(what); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            Log.Warn($"Openen van '{name}' mislukt: {e.Message}");
            throw new ActionError("app_not_found", $"'{name}' kon niet worden geopend: {e.Message} Probeer het via het Startmenu of, als het ook een website is, via het webadres.");
        }
    }

    static void Start(string s) => Process.Start(new ProcessStartInfo(s) { UseShellExecute = true })?.Dispose();

    static (string name, string id)? FindInstalled(string q)
    {
        try
        {
            if (Type.GetTypeFromProgID("Shell.Application") is not { } t || Activator.CreateInstance(t) is not { } o) return null;
            dynamic shell = o;
            dynamic? folder = shell.NameSpace("shell:AppsFolder");
            if (folder == null) return null;
            (string name, string id)? best = null; int score = 0;
            foreach (dynamic i in folder.Items())
            {
                string n = i.Name, id = i.Path;
                int s = n.Equals(q, StringComparison.CurrentCultureIgnoreCase) ? 1000
                    : n.StartsWith(q, StringComparison.CurrentCultureIgnoreCase) ? 500 - n.Length
                    : n.Contains(q, StringComparison.CurrentCultureIgnoreCase) ? 300 - n.Length
                    : q.Length > 4 && n.Length > 3 && q.Contains(n, StringComparison.CurrentCultureIgnoreCase) ? 100 : 0;
                if (n.Contains("uninstall", StringComparison.OrdinalIgnoreCase) || n.Contains("verwijderen", StringComparison.OrdinalIgnoreCase)) s = 0;
                if (s > score) { score = s; best = (n, id); }
            }
            return best;
        }
        catch (Exception e)
        {
            Log.Warn("App-lijst van Windows niet beschikbaar: " + e.Message);
            return null;
        }
    }

    static Task<T> OnSta<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var th = new Thread(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } }) { IsBackground = true };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        return tcs.Task;
    }

    public static bool ToFront(nint h)
    {
        if (Native.IsIconic(h)) Native.ShowWindow(h, 9);
        for (int i = 0; i < 3; i++)
        {
            Native.SetForegroundWindow(h);
            Thread.Sleep(60);
            if (Native.GetForegroundWindow() == h) return true;
            // Windows only lets the last program that produced input change the active window.
            var nudge = new Native.INPUT[] { new() { type = 0, u = new() { mi = new() { dwFlags = 1, dwExtraInfo = InputController.Tag } } } };
            Native.SendInput(1, nudge, Marshal.SizeOf<Native.INPUT>());
        }
        return false;
    }
}
