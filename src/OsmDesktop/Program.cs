namespace OsmDesktop;

internal static class Program
{
    internal static void Trace(string msg)
    {
        var path = Environment.GetEnvironmentVariable("OSM_DESKTOP_LOG");
        if (string.IsNullOrEmpty(path)) return;
        try { File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}"); } catch { }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        Trace("Main start");
        ApplicationConfiguration.Initialize();
        Trace("AppConfig ok");

        string? overrideUrl = null;
        string? smokeMedia = null;
        string? smokeReport = null;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--url" && i + 1 < args.Length)
                overrideUrl = args[++i];
            else if (args[i] == "--smoke-media" && i + 1 < args.Length)
                smokeMedia = args[++i];
            else if (args[i] == "--smoke-report" && i + 1 < args.Length)
                smokeReport = args[++i];
        }

        var settings = AppSettings.Load();
        Application.Run(new MainForm(settings, overrideUrl, smokeMedia, smokeReport));
    }
}
