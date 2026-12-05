using System.Text.Json;
using System.Text.Json.Serialization;

namespace OsmDesktop;

internal sealed class PairedServerEntry
{
    public string ApiOrigin { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string Token { get; set; } = "";
}

internal sealed class AppSettings
{
    public int ListenPort { get; set; } = 48621;
    public double Volume { get; set; } = 100;
    public bool PinnedTopMost { get; set; } = true;
    public bool DefaultFullscreen { get; set; }
    public int FloatingWidth { get; set; } = 460;
    public int FloatingHeight { get; set; } = 316;
    public int FloatingX { get; set; } = -1;
    public int FloatingY { get; set; } = -1;
    public bool AllowInsecureTls { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public string GitHubRepo { get; set; } = "hbq0405/OSM-Player";
    public string UpdateMirrorPrefix { get; set; } = "";
    public string AccentColor { get; set; } = "#087f70";
    public bool DanmakuEnabled { get; set; }
    public bool DanmakuThemeColor { get; set; }
    public int DanmakuRows { get; set; } = 8;
    public int DanmakuDensity { get; set; } = 100;
    public int DanmakuFontSize { get; set; } = 24;
    public int DanmakuOpacity { get; set; } = 85;
    public double DanmakuSpeed { get; set; } = 1.0;
    public List<PairedServerEntry> PairedServers { get; set; } = new();

    [JsonIgnore]
    public bool ReadOnly { get; set; }

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OSM-Player", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                loaded.PairedServers ??= new List<PairedServerEntry>();
                return loaded;
            }
        }
        catch { }
        return new AppSettings();
    }

    public bool UpsertPairedServer(string apiOrigin, string clientId, string token)
    {
        var origin = (apiOrigin ?? "").Trim().TrimEnd('/');
        var cid = (clientId ?? "").Trim();
        var tok = (token ?? "").Trim();
        if (string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(cid) || string.IsNullOrEmpty(tok))
            return false;

        PairedServers ??= new List<PairedServerEntry>();
        var existing = PairedServers.FirstOrDefault(s =>
            s.ApiOrigin.Equals(origin, StringComparison.OrdinalIgnoreCase) &&
            s.ClientId.Equals(cid, StringComparison.Ordinal));
        if (existing != null)
        {
            if (existing.Token == tok) return false;
            existing.Token = tok;
        }
        else
        {
            PairedServers.Add(new PairedServerEntry { ApiOrigin = origin, ClientId = cid, Token = tok });
            if (PairedServers.Count > 8)
                PairedServers.RemoveAt(0);
        }
        Save();
        return true;
    }

    public void Save()
    {
        if (ReadOnly) return;
        try
        {
            var dir = Path.GetDirectoryName(SettingsPath)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch { }
    }
}
