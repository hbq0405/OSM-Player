using System.Text.Json;

namespace OsmDesktop;

internal sealed class AppSettings
{
    public string ServerUrl { get; set; } = "";
    public int WindowX { get; set; } = -1;
    public int WindowY { get; set; } = -1;
    public int WindowWidth { get; set; } = 1360;
    public int WindowHeight { get; set; } = 860;
    public bool WindowMaximized { get; set; }
    public double Volume { get; set; } = 100;
    public bool PinnedTopMost { get; set; }
    public int FloatingWidth { get; set; } = 460;
    public int FloatingHeight { get; set; } = 316;
    public bool AllowInsecureTls { get; set; } = true;

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OSM-Desktop", "settings.json");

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
        catch
        {
            // Fall back to default settings if unreadable.
        }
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
        catch
        {
            // Ignore persistence errors on restricted filesystems.
        }
    }

    public static string NormalizeUrl(string? raw)
    {
        var value = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(value)) return "";
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            value = "http://" + value;
        }
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return uri.ToString().TrimEnd('/');
        }
        return "";
    }
}
