using System.Text.Json;

namespace OsmDesktop;

internal sealed class AppSettings
{
    public int ListenPort { get; set; } = 48621;
    public double Volume { get; set; } = 100;
    public bool PinnedTopMost { get; set; } = true;
    public int FloatingWidth { get; set; } = 460;
    public int FloatingHeight { get; set; } = 316;
    public int FloatingX { get; set; } = -1;
    public int FloatingY { get; set; } = -1;
    public bool AllowInsecureTls { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public string GitHubRepo { get; set; } = "hbq0405/OSM-Player";
    public string UpdateMirrorPrefix { get; set; } = "";

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OSM-Player", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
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
