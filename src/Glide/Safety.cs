using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Glide;

/// <summary>
/// Reads the name of the control under a point, only to recognise risky buttons ("Verwijderen", "Betalen").
/// It has a hard time limit and is never needed to click: no answer simply means "nothing known".
/// </summary>
internal static class UiaProbe
{
    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomation
    {
        void _1(); void _2(); void _3(); void _4();
        [PreserveSig] int ElementFromPoint(Native.POINT pt, out IUIAutomationElement? el);
        [PreserveSig] int GetFocusedElement(out IUIAutomationElement? el);
    }
    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElement
    {
        void _1(); void _2(); void _3(); void _4(); void _5(); void _6(); void _7();
        [PreserveSig] int GetCurrentPropertyValue(int id, [MarshalAs(UnmanagedType.Struct)] out object? v);
    }

    static int _busy;

    static T? Bounded<T>(Func<IUIAutomation, T?> f, int ms)
    {
        // One call at a time: a hung app can block a single worker, never the click.
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return default;
        var t = Task.Run(() =>
        {
            try
            {
                var type = Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"));
                return type != null && Activator.CreateInstance(type) is IUIAutomation a ? f(a) : default;
            }
            catch (Exception e) { Log.Warn("Knopnaam niet leesbaar: " + e.GetType().Name); return default; } // other apps can fail in any way; never let that stop a click
            finally { Volatile.Write(ref _busy, 0); }
        });
        return t.Wait(ms) ? t.Result : default;
    }

    public static string? NameAt(Point p, int ms = 180) => Bounded(a =>
        a.ElementFromPoint(new() { X = p.X, Y = p.Y }, out var el) == 0 && el != null && el.GetCurrentPropertyValue(30005, out var v) == 0 ? v as string : null, ms);

    public static bool FocusIsPassword(int ms = 180) => Bounded(a =>
        a.GetFocusedElement(out var el) == 0 && el != null && el.GetCurrentPropertyValue(30019, out var v) == 0 && v is true, ms);
}

/// <summary>Decides locally which actions need a click on "Toestaan". The model can ask for more caution, never for less.</summary>
internal static partial class Safety
{
    [GeneratedRegex(@"^\W*(verwijder\w*|definitief verwijderen|wissen|alles wissen|delete\w*|remove|erase|format\w*|leegmaken|empty recycle bin|prullenbak leegmaken|kopen|koop\w*|nu kopen|buy( now)?|bestel\w*|bestelling plaatsen|afrekenen|betaal\w*|betalen|pay( now)?|checkout|place( your)? order|purchase|subscribe|abonneren|overmaken|transfer|verzend(en)?|verstuur|versturen|send|publiceer|publiceren|publish|plaatsen|post|installeren|installeer|install|uninstall|account (verwijderen|sluiten)|close account|factory reset|fabrieksinstellingen)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RiskyButton();

    [GeneratedRegex(@"\b(del|erase|rd|rmdir|rm|remove-item|format|diskpart|bcdedit|cipher|shutdown|restart-computer|stop-computer|reg(\.exe)?\s+(add|delete|import)|set-executionpolicy|invoke-expression|iex|invoke-webrequest|iwr|curl|wget|start-bitstransfer|certutil|mshta|net\s+user|netsh|schtasks|takeown|icacls|sudo|dd|mkfs)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RiskyCommand();

    [GeneratedRegex(@"\b(\d[ -]?){13,19}\b")]
    private static partial Regex CardNumber();

    static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "cmd.exe", "powershell.exe", "pwsh.exe", "windowsterminal.exe", "conhost.exe", "openconsole.exe", "bash.exe", "wsl.exe", "mintty.exe" };

    public static bool IsShell(string process) => Shells.Contains(process);

    public static string? RiskyControl(string? name) =>
        name is { Length: > 0 and <= 60 } && RiskyButton().IsMatch(name) ? $"De knop heet '{name.Trim()}'" : null;

    public static string? RiskyText(string text, string process)
    {
        if (CardNumber().IsMatch(text)) return "De tekst lijkt een betaalkaartnummer te bevatten";
        if (IsShell(process) && RiskyCommand().IsMatch(text)) return "Dit is een ingrijpende opdracht in een opdrachtvenster";
        return null;
    }

    public static string? RiskyKeys(string combo)
    {
        var k = combo.Replace(" ", "").ToLowerInvariant();
        if (k is "shift+delete" or "shift+del") return "Definitief verwijderen (Shift+Delete)";
        if (k is "ctrl+shift+delete" or "ctrl+shift+del") return "Browsergegevens wissen (Ctrl+Shift+Delete)";
        return null;
    }

    public static string? RiskyLaunch(string name)
    {
        if (Uri.TryCreate(name, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ms-settings") return null;
        if (Path.GetExtension(name).ToLowerInvariant() is ".bat" or ".cmd" or ".ps1" or ".vbs" or ".js" or ".msi" or ".reg" or ".scr" or ".hta") return "Een script of installatiebestand starten";
        if (name.Contains('\\') || name.Contains('/') || name.Contains(':')) return "Een bestand of speciale koppeling openen";
        return null;
    }
}
