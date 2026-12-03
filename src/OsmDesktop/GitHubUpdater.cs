using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OsmDesktop;

internal sealed record UpdateReleaseInfo(
    Version Version,
    string TagName,
    string ZipUrl,
    string? Sha256Url,
    string HtmlUrl);

internal sealed class GitHubUpdater : IDisposable
{
    private readonly AppSettings _settings;
    private readonly HttpClient _http;

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0);

    public string ReleasesPageUrl => $"https://github.com/{_settings.GitHubRepo}/releases";

    public GitHubUpdater(AppSettings settings)
    {
        _settings = settings;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"OSM-Player/{CurrentVersion.ToString(3)}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<UpdateReleaseInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            var apiUrl = $"https://api.github.com/repos/{_settings.GitHubRepo}/releases/latest";
            using var response = await _http.GetAsync(apiUrl, ct);
            if (!response.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            var htmlUrl = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;

            var normalized = tag.TrimStart('v', 'V').Split('-')[0];
            if (!Version.TryParse(normalized, out var remoteVersion)) return null;
            var current = new Version(CurrentVersion.Major, CurrentVersion.Minor, Math.Max(0, CurrentVersion.Build));
            var remote = new Version(remoteVersion.Major, remoteVersion.Minor, Math.Max(0, remoteVersion.Build));
            if (remote <= current) return null;

            string? zipUrl = null;
            string? shaUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    var dl = asset.GetProperty("browser_download_url").GetString() ?? "";
                    if (name.Equals("OSM-Player-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                        zipUrl = dl;
                    else if (name.Equals("OSM-Player-win-x64.zip.sha256", StringComparison.OrdinalIgnoreCase))
                        shaUrl = dl;
                }
            }

            if (string.IsNullOrWhiteSpace(zipUrl)) return null;
            return new UpdateReleaseInfo(remote, tag, ApplyMirror(zipUrl), string.IsNullOrWhiteSpace(shaUrl) ? null : ApplyMirror(shaUrl), htmlUrl);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> DownloadAndApplyUpdateAsync(UpdateReleaseInfo release, CancellationToken ct = default, bool launchSwapper = true)
    {
        var workRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OSM-Player",
            "updates",
            release.TagName);
        if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        Directory.CreateDirectory(workRoot);

        var zipPath = Path.Combine(workRoot, "OSM-Player-win-x64.zip");
        using (var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
        {
            dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"OSM-Player/{CurrentVersion.ToString(3)}");
            using (var res = await dlClient.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                res.EnsureSuccessStatusCode();
                await using var src = await res.Content.ReadAsStreamAsync(ct);
                await using var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await src.CopyToAsync(dst, ct);
                await dst.FlushAsync(ct);
            }

            if (!string.IsNullOrWhiteSpace(release.Sha256Url))
            {
                var expectedRaw = (await dlClient.GetStringAsync(release.Sha256Url, ct)).Trim();
                var expected = expectedRaw.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant();
                if (!string.IsNullOrEmpty(expected))
                {
                    await using var verifyStream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    var actual = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, ct)).ToLowerInvariant();
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("更新包 SHA-256 校验失败，已取消更新。");
                }
            }
        }

        var stageDir = Path.Combine(workRoot, "stage");
        ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);

        var appDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        var exePath = Environment.ProcessPath ?? Path.Combine(appDir, "OSM-Player.exe");
        var pid = Environment.ProcessId;
        var scriptPath = Path.Combine(workRoot, "apply-update.ps1");

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            for ($i = 0; $i -lt 60; $i++) {
              if (-not (Get-Process -Id {{pid}} -ErrorAction SilentlyContinue)) { break }
              Start-Sleep -Milliseconds 250
            }
            Start-Sleep -Milliseconds 400
            for ($attempt = 0; $attempt -lt 10; $attempt++) {
              try {
                Copy-Item -Path "{{stageDir}}\*" -Destination "{{appDir}}" -Recurse -Force
                break
              } catch {
                Start-Sleep -Milliseconds 350
              }
            }
            Start-Process -FilePath "{{exePath}}"
            """;
        // Write UTF-8 with BOM so Windows PowerShell 5.1 handles non-ASCII paths cleanly.
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);

        if (launchSwapper)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }

        return scriptPath;
    }

    private string ApplyMirror(string url)
    {
        var prefix = (_settings.UpdateMirrorPrefix ?? "").Trim();
        if (string.IsNullOrEmpty(prefix)) return url;
        return prefix.EndsWith('/') ? prefix + url : prefix + "/" + url;
    }

    public void Dispose() => _http.Dispose();
}
