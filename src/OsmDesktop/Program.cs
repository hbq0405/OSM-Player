using Microsoft.Win32;
using System.Text;
using System.Text.Json;

namespace OsmDesktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Self-test runs completely isolated before UI, registry, settings, or single-instance mutex initialization.
        if (args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            string? selfTestReport = null;
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (args[i].Equals("--self-test-report", StringComparison.OrdinalIgnoreCase))
                    selfTestReport = args[i + 1];
            }
            Environment.ExitCode = UpdateCleanupSelfTest.Run(selfTestReport);
            return;
        }

        ApplicationConfiguration.Initialize();

        var settings = AppSettings.Load();
        string? smokeMedia = null;
        string? smokeReport = null;
        string? protocolUri = null;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out var port) && port is >= 1024 and <= 65535)
                settings.ListenPort = port;
            else if (args[i] == "--smoke-media" && i + 1 < args.Length)
                smokeMedia = args[++i];
            else if (args[i] == "--smoke-report" && i + 1 < args.Length)
                smokeReport = args[++i];
            else if (args[i].StartsWith("osm-player://", StringComparison.OrdinalIgnoreCase))
                protocolUri = args[i];
        }

        if (!string.IsNullOrWhiteSpace(smokeMedia))
        {
            settings.ReadOnly = true;
            settings.DefaultFullscreen = Environment.GetEnvironmentVariable("OSM_SMOKE_DEFAULT_FULLSCREEN") == "1";
        }
        else
            RegisterProtocolHandler();

        var initialCommand = TryDecodeProtocolPlay(protocolUri);

        // Keep single tray instance per port; forward protocol play to existing instance if already running.
        using var mutex = new Mutex(true, $"Local\\OSM-Player-{settings.ListenPort}", out var createdNew);
        if (!createdNew)
        {
            if (initialCommand != null)
                ForwardToRunningInstance(settings.ListenPort, initialCommand);
            return;
        }

        Application.Run(new TrayApplicationContext(settings, smokeMedia, smokeReport, initialCommand));
    }

    private static void RegisterProtocolHandler()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            using var root = Registry.CurrentUser.CreateSubKey(@"Software\Classes\osm-player");
            root.SetValue("", "URL:OSM Player Protocol");
            root.SetValue("URL Protocol", "");
            using var cmd = root.CreateSubKey(@"shell\open\command");
            cmd.SetValue("", $"\"{exe}\" \"%1\"");
        }
        catch { }
    }

    private static BridgeMessage? TryDecodeProtocolPlay(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri) || !Uri.TryCreate(rawUri, UriKind.Absolute, out var uri))
            return null;
        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var key = Uri.UnescapeDataString(pair[..eq]);
            if (!key.Equals("data", StringComparison.OrdinalIgnoreCase)) continue;
            var b64 = Uri.UnescapeDataString(pair[(eq + 1)..]).Replace('-', '+').Replace('_', '/');
            var pad = (4 - b64.Length % 4) % 4;
            if (pad > 0) b64 += new string('=', pad);
            try
            {
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                var msg = JsonSerializer.Deserialize<BridgeMessage>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (msg != null && string.IsNullOrWhiteSpace(msg.Type) && uri.Host.Equals("pair", StringComparison.OrdinalIgnoreCase))
                    msg.Type = "pair";
                return msg;
            }
            catch { return null; }
        }
        return null;
    }

    internal static HttpClient CreateLoopbackHttpClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            Proxy = null
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout
        };
    }

    internal static bool ForwardToRunningInstance(int port, BridgeMessage command)
    {
        var json = JsonSerializer.Serialize(command);
        var endpoint = command.Type.Equals("pair", StringComparison.OrdinalIgnoreCase) ? "/pair" : "/play";
        var url = $"http://127.0.0.1:{port}{endpoint}";

        using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(4));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = http.PostAsync(url, content).GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode)
                    return true;
            }
            catch
            {
                // Retry once briefly in case the primary instance is still starting LocalApiServer.
            }

            if (attempt == 0)
                Thread.Sleep(250);
        }
        return false;
    }
}
