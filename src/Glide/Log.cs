using System.Collections.Concurrent;

namespace Glide;

/// <summary>Plain-text diagnostics. Never writes audio, images, typed text or the API key.</summary>
internal static class Log
{
    static readonly object Gate = new();
    static readonly ConcurrentQueue<string> Recent = new();
    public static event Action<string>? Line;
    public static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glide", "logs");
    public static string FilePath => Path.Combine(Folder, $"glide-{DateTime.Now:yyyyMMdd}.log");

    public static void Info(string s) => Write("INFO", s);
    public static void Warn(string s) => Write("WARN", s);
    public static void Error(string s) => Write("FOUT", s);

    static void Write(string lvl, string s)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {lvl} {s.ReplaceLineEndings(" ")}";
        Recent.Enqueue(line);
        while (Recent.Count > 500) Recent.TryDequeue(out _);
        try
        {
            lock (Gate) { Directory.CreateDirectory(Folder); File.AppendAllText(FilePath, line + Environment.NewLine); }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        Line?.Invoke(line);
    }

    public static string[] Snapshot() => Recent.ToArray();

    public static void Cleanup()
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            foreach (var f in Directory.GetFiles(Folder, "glide-*.log"))
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-14)) File.Delete(f);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
