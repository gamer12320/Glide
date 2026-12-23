using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Glide;

internal sealed class Settings
{
    public const string DefaultModel = "gemini-4-live";
    public const string DuplexModel = "gemini-live-duplex-1";

    public string Model { get; set; } = DefaultModel;
    public string Voice { get; set; } = "";
    public string Language { get; set; } = "nl-NL";
    public string ThinkingLevel { get; set; } = "low";
    public string? EncryptedKey { get; set; }
    public int Microphone { get; set; } = -1;
    public int Speaker { get; set; } = -1;
    public bool Headphones { get; set; }
    /// <summary>0 = follow the active window, otherwise a fixed monitor number.</summary>
    public int Monitor { get; set; }
    public bool ShowInCapture { get; set; }
    public int PointerMs { get; set; } = 140;
    public int OverlayX { get; set; } = int.MinValue;
    public int OverlayY { get; set; } = int.MinValue;

    [JsonIgnore] public bool IsDuplex => Model.Contains("duplex", StringComparison.OrdinalIgnoreCase);

    public static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Glide");
    static string FilePath => Path.Combine(Folder, "settings.json");
    static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    public static Settings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { Log.Warn("Instellingen onleesbaar, standaardwaarden gebruikt: " + e.Message); }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opt));
        File.Move(tmp, FilePath, true);
    }

    /// <summary>The key is encrypted with Windows DPAPI for this user account.</summary>
    [JsonIgnore]
    public string ApiKey
    {
        get
        {
            if (Environment.GetEnvironmentVariable("GEMINI_API_KEY") is { Length: > 0 } env) return env.Trim();
            if (string.IsNullOrEmpty(EncryptedKey)) return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(EncryptedKey), null, DataProtectionScope.CurrentUser)); }
            catch (Exception e) when (e is CryptographicException or FormatException) { Log.Warn("API-sleutel kon niet worden ontsleuteld."); return ""; }
        }
        set => EncryptedKey = value.Length == 0 ? null
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value.Trim()), null, DataProtectionScope.CurrentUser));
    }
}
