using System.Diagnostics;
using System.IO.Compression;
using System.Net;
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
    private const string AssetZipName = "OSM-Player-win-x64.zip";
    private const string AssetShaName = "OSM-Player-win-x64.zip.sha256";

    private readonly AppSettings _settings;
    private readonly HttpClient _http;
    private readonly HttpClient _noRedirectHttp;
    private volatile string? _activeWorkRoot;

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0);

    public string ReleasesPageUrl => $"https://github.com/{_settings.GitHubRepo}/releases";
    public bool LastCheckSucceeded { get; private set; }
    public DateTime LastCheckUtc { get; private set; } = DateTime.MinValue;
    public string? LastError { get; private set; }
    internal string? ActiveWorkRoot => _activeWorkRoot;

    public GitHubUpdater(AppSettings settings)
    {
        _settings = settings;
        var ua = $"OSM-Player/{CurrentVersion.ToString(3)}";

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        _http.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };

        var noRedirectHandler = new HttpClientHandler { AllowAutoRedirect = false };
        _noRedirectHttp = new HttpClient(noRedirectHandler) { Timeout = TimeSpan.FromSeconds(15) };
        _noRedirectHttp.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
        _noRedirectHttp.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
    }

    public async Task<UpdateReleaseInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        LastCheckSucceeded = false;
        LastError = null;
        LastCheckUtc = DateTime.UtcNow;

        // 1) Prefer github.com/releases/latest redirect first: immune to 60/hr unauthenticated API rate limits
        //    so frequent background checks (every 5 min) never hit 403.
        var (redirectOk, redirectRelease, redirectError) = await CheckViaRedirectAsync(ct);
        if (redirectOk)
        {
            LastCheckSucceeded = true;
            return redirectRelease;
        }

        // 2) Fallback to GitHub Releases JSON API.
        var (apiOk, apiRelease, apiError) = await CheckViaApiAsync(ct);
        if (apiOk)
        {
            LastCheckSucceeded = true;
            return apiRelease;
        }

        LastError = apiError ?? redirectError ?? "无法连接 GitHub";
        return null;
    }

    private async Task<(bool Ok, UpdateReleaseInfo? Release, string? Error)> CheckViaApiAsync(CancellationToken ct)
    {
        try
        {
            var apiUrl = $"https://api.github.com/repos/{_settings.GitHubRepo}/releases/latest";
            using var response = await _http.GetAsync(apiUrl, ct);
            if (!response.IsSuccessStatusCode)
                return (false, null, $"GitHub API 返回 {(int)response.StatusCode}");

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            var htmlUrl = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;

            if (!TryParseNewerVersion(tag, CurrentVersion, out var remote))
                return (true, null, null);

            string? zipUrl = null;
            string? shaUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    var dl = asset.GetProperty("browser_download_url").GetString() ?? "";
                    if (name.Equals(AssetZipName, StringComparison.OrdinalIgnoreCase))
                        zipUrl = dl;
                    else if (name.Equals(AssetShaName, StringComparison.OrdinalIgnoreCase))
                        shaUrl = dl;
                }
            }

            if (string.IsNullOrWhiteSpace(zipUrl))
                return (true, null, null);

            return (true, new UpdateReleaseInfo(
                remote,
                tag,
                ApplyMirror(zipUrl),
                string.IsNullOrWhiteSpace(shaUrl) ? null : ApplyMirror(shaUrl),
                htmlUrl), null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    private async Task<(bool Ok, UpdateReleaseInfo? Release, string? Error)> CheckViaRedirectAsync(CancellationToken ct)
    {
        try
        {
            var latestUrl = $"https://github.com/{_settings.GitHubRepo}/releases/latest";
            using var req = new HttpRequestMessage(HttpMethod.Head, latestUrl);
            using var res = await _noRedirectHttp.SendAsync(req, ct);

            var location = res.Headers.Location?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(location))
            {
                // Some proxies disallow HEAD on github.com; retry with GET headers-only.
                using var getReq = new HttpRequestMessage(HttpMethod.Get, latestUrl);
                using var getRes = await _noRedirectHttp.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, ct);
                location = getRes.Headers.Location?.ToString() ?? "";
            }

            var tag = ExtractTagFromRedirect(location);
            if (string.IsNullOrWhiteSpace(tag))
                return (false, null, $"无法解析最新版本重定向 ({(int)res.StatusCode})");

            if (!TryParseNewerVersion(tag, CurrentVersion, out var remote))
                return (true, null, null);

            var rawZipUrl = $"https://github.com/{_settings.GitHubRepo}/releases/download/{tag}/{AssetZipName}";
            var rawShaUrl = $"https://github.com/{_settings.GitHubRepo}/releases/download/{tag}/{AssetShaName}";
            var htmlUrl = $"https://github.com/{_settings.GitHubRepo}/releases/tag/{tag}";

            // Confirm the zip asset is already published before prompting.
            using var headAsset = new HttpRequestMessage(HttpMethod.Head, ApplyMirror(rawZipUrl));
            using var assetRes = await _noRedirectHttp.SendAsync(headAsset, ct);
            var assetReady = assetRes.IsSuccessStatusCode ||
                             assetRes.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently or HttpStatusCode.RedirectKeepVerb or HttpStatusCode.TemporaryRedirect;
            if (!assetReady)
                return (true, null, null);

            return (true, new UpdateReleaseInfo(
                remote,
                tag,
                ApplyMirror(rawZipUrl),
                ApplyMirror(rawShaUrl),
                htmlUrl), null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    internal static string? ExtractTagFromRedirect(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        const string marker = "/releases/tag/";
        var idx = location.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var tag = location[(idx + marker.Length)..].Trim();
        var q = tag.IndexOfAny(['?', '#', '/']);
        if (q >= 0) tag = tag[..q];
        return Uri.UnescapeDataString(tag);
    }

    internal static bool TryParseNewerVersion(string tag, Version currentVersion, out Version remote)
    {
        if (!UpdatePackageCleaner.TryParseTagVersion(tag, out remote))
            return false;
        var current = UpdatePackageCleaner.NormalizeVersion(currentVersion);
        return remote > current;
    }

    public UpdateCleanupResult CleanupOldUpdatePackages() =>
        UpdatePackageCleaner.CleanupOldUpdatePackages(new UpdateCleanupOptions(
            UpdatesRootDir: UpdatePackageCleaner.GetDefaultUpdatesRootDir(),
            RunningBaseDir: AppContext.BaseDirectory,
            CurrentVersion: CurrentVersion,
            ActiveDownloadWorkRoot: _activeWorkRoot));

    public async Task<string> DownloadAndApplyUpdateAsync(UpdateReleaseInfo release, CancellationToken ct = default, bool launchSwapper = true)
    {
        if (string.IsNullOrWhiteSpace(release.TagName) ||
            release.TagName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            release.TagName is "." or "..")
        {
            throw new InvalidOperationException($"非法的更新版本标签：{release.TagName}");
        }

        var updatesRoot = UpdatePackageCleaner.NormalizePath(UpdatePackageCleaner.GetDefaultUpdatesRootDir());
        var appDir = UpdatePackageCleaner.NormalizePath(AppContext.BaseDirectory);
        var workRoot = UpdatePackageCleaner.NormalizePath(Path.Combine(updatesRoot, release.TagName));

        if (!UpdatePackageCleaner.IsStrictDescendant(workRoot, updatesRoot) ||
            UpdatePackageCleaner.OverlapsPath(workRoot, appDir))
        {
            throw new InvalidOperationException($"更新暂存目录路径不安全：{workRoot}");
        }

        _activeWorkRoot = workRoot;
        FileStream? stagingLock = null;
        var handoffReady = false;
        try
        {
            Directory.CreateDirectory(updatesRoot);
            if (Directory.Exists(workRoot))
            {
                if (!UpdatePackageCleaner.SafeDeleteStagingDirectory(workRoot, updatesRoot, appDir))
                    throw new IOException($"无法安全清理旧暂存目录：{workRoot}");
            }
            Directory.CreateDirectory(workRoot);

            var lockPath = Path.Combine(workRoot, UpdatePackageCleaner.StagingLockFileName);
            stagingLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

            var zipPath = Path.Combine(workRoot, AssetZipName);
            var zipTmpPath = zipPath + ".tmp";
            using (var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
            {
                dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"OSM-Player/{CurrentVersion.ToString(3)}");
                using (var res = await dlClient.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    res.EnsureSuccessStatusCode();
                    await using var src = await res.Content.ReadAsStreamAsync(ct);
                    await using var dst = new FileStream(zipTmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await src.CopyToAsync(dst, ct);
                    await dst.FlushAsync(ct);
                }

                if (!string.IsNullOrWhiteSpace(release.Sha256Url))
                {
                    var expectedRaw = (await dlClient.GetStringAsync(release.Sha256Url, ct)).Trim();
                    var expected = expectedRaw.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant();
                    if (!string.IsNullOrEmpty(expected))
                    {
                        await using var verifyStream = new FileStream(zipTmpPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                        var actual = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, ct)).ToLowerInvariant();
                        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("更新包 SHA-256 校验失败，已取消更新。");
                    }
                }
            }

            File.Move(zipTmpPath, zipPath, overwrite: true);

            var stageDir = Path.Combine(workRoot, "stage");
            ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);

            // Free the compressed archive immediately once extraction completes; swapper only reads stageDir.
            try { File.Delete(zipPath); } catch { }

            var exePath = Environment.ProcessPath ?? Path.Combine(appDir, "OSM-Player.exe");
            var pid = Environment.ProcessId;
            var scriptPath = Path.Combine(workRoot, "apply-update.ps1");
            var errorLogPath = Path.Combine(updatesRoot, "last-update-error.txt");
            var needsElevation = !CanWriteDirectory(appDir);

            var script = BuildApplyUpdateScript(
                waitPid: pid,
                updatesRoot: updatesRoot,
                workRoot: workRoot,
                stageDir: stageDir,
                zipPath: zipPath,
                appDir: appDir,
                exePath: exePath,
                errorLogPath: errorLogPath,
                needsElevation: needsElevation);

            // Write UTF-8 with BOM so Windows PowerShell 5.1 handles non-ASCII paths cleanly.
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);

            // Release staging lock before handing off to the swapper script so swapper can clean workRoot cleanly.
            stagingLock.Dispose();
            stagingLock = null;
            try { File.Delete(lockPath); } catch { }

            if (launchSwapper)
            {
                var args = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"";
                var psi = needsElevation
                    ? new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = args,
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden
                    }
                    : new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = args,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                try
                {
                    Process.Start(psi);
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    throw new InvalidOperationException("已取消管理员权限授权，无法写入当前受保护目录（建议放到非 Program Files 目录以实现无弹窗静默更新）。");
                }
            }

            handoffReady = true;
            return scriptPath;
        }
        finally
        {
            if (stagingLock != null)
            {
                try { stagingLock.Dispose(); } catch { }
            }
            if (!handoffReady)
            {
                // Clean up failed/cancelled staging directory immediately so broken downloads do not accumulate.
                UpdatePackageCleaner.SafeDeleteStagingDirectory(workRoot, updatesRoot, appDir);
            }
            _activeWorkRoot = null;
        }
    }

    internal static string BuildApplyUpdateScript(
        int waitPid,
        string updatesRoot,
        string workRoot,
        string stageDir,
        string zipPath,
        string appDir,
        string exePath,
        string errorLogPath,
        bool needsElevation,
        bool skipRelaunch = false)
    {
        var psUpdatesRoot = EscapePsSingleQuoted(UpdatePackageCleaner.NormalizePath(updatesRoot));
        var psWorkRoot = EscapePsSingleQuoted(UpdatePackageCleaner.NormalizePath(workRoot));
        var psStageDir = EscapePsSingleQuoted(UpdatePackageCleaner.NormalizePath(stageDir));
        var psZipPath = EscapePsSingleQuoted(UpdatePackageCleaner.NormalizePath(zipPath));
        var psAppDir = EscapePsSingleQuoted(UpdatePackageCleaner.NormalizePath(appDir));
        var psExePath = EscapePsSingleQuoted(exePath);
        var psErrorLogPath = EscapePsSingleQuoted(UpdatePackageCleaner.NormalizePath(errorLogPath));

        // When elevated via UAC, relaunch via explorer.exe so the restarted player runs at normal user integrity.
        var relaunchCmd = skipRelaunch
            ? "# relaunch skipped (self-test)"
            : needsElevation
                ? "Start-Process -FilePath 'explorer.exe' -ArgumentList ('\"' + $exePath + '\"')"
                : "Start-Process -FilePath $exePath";

        var waitSection = waitPid > 0
            ? $$"""
                for ($i = 0; $i -lt 60; $i++) {
                  if (-not (Get-Process -Id {{waitPid}} -ErrorAction SilentlyContinue)) { break }
                  Start-Sleep -Milliseconds 250
                }
                Start-Sleep -Milliseconds 400
                """
            : "# no parent pid wait";

        return $$"""
            $ErrorActionPreference = 'Stop'
            $updatesRoot = '{{psUpdatesRoot}}'
            $workRoot = '{{psWorkRoot}}'
            $stageDir = '{{psStageDir}}'
            $zipPath = '{{psZipPath}}'
            $appDir = '{{psAppDir}}'
            $exePath = '{{psExePath}}'
            $errorLogPath = '{{psErrorLogPath}}'

            {{waitSection}}
            $copied = $false
            $lastErr = ''
            for ($attempt = 0; $attempt -lt 12; $attempt++) {
              try {
                Copy-Item -Path (Join-Path $stageDir '*') -Destination $appDir -Recurse -Force
                $copied = $true
                break
              } catch {
                $lastErr = $_.Exception.Message
                Start-Sleep -Milliseconds 350
              }
            }
            if (-not $copied) {
              Set-Content -Path $errorLogPath -Value $lastErr -Encoding UTF8
            } elseif (Test-Path -LiteralPath $errorLogPath) {
              Remove-Item -LiteralPath $errorLogPath -Force -ErrorAction SilentlyContinue
            }
            {{relaunchCmd}}

            if ($copied) {
              function Test-SafeCleanupTarget([string]$target, [string]$rootDir, [string]$runningDir) {
                try {
                  if ([string]::IsNullOrWhiteSpace($target) -or -not (Test-Path -LiteralPath $target)) { return $false }
                  $fullTarget = [System.IO.Path]::GetFullPath($target).TrimEnd('\', '/')
                  $fullRoot = [System.IO.Path]::GetFullPath($rootDir).TrimEnd('\', '/')
                  $fullRun = [System.IO.Path]::GetFullPath($runningDir).TrimEnd('\', '/')
                  if (-not $fullTarget.StartsWith($fullRoot + '\', [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
                  if ($fullTarget.Equals($fullRun, [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
                  if ($fullRun.StartsWith($fullTarget + '\', [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
                  if ($fullTarget.StartsWith($fullRun + '\', [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
                  $item = Get-Item -LiteralPath $fullTarget -Force -ErrorAction Stop
                  if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { return $false }
                  return $true
                } catch {
                  return $false
                }
              }

              function Remove-SafeTree([string]$target, [string]$rootDir, [string]$runningDir) {
                if (-not (Test-SafeCleanupTarget $target $rootDir $runningDir)) { return $false }
                $item = Get-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
                if ($null -eq $item) { return $true }
                if (-not $item.PSIsContainer) {
                  try { Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue } catch {}
                  return -not (Test-Path -LiteralPath $target)
                }
                $allRemoved = $true
                Get-ChildItem -LiteralPath $target -Force -ErrorAction SilentlyContinue | ForEach-Object {
                  if (-not (Remove-SafeTree $_.FullName $rootDir $runningDir)) {
                    $allRemoved = $false
                  }
                }
                if ($allRemoved) {
                  try { Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue } catch {}
                }
                return -not (Test-Path -LiteralPath $target)
              }

              try {
                Start-Sleep -Milliseconds 300
                if (Test-SafeCleanupTarget $zipPath $updatesRoot $appDir) {
                  Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
                }
                $null = Remove-SafeTree $stageDir $updatesRoot $appDir
                $null = Remove-SafeTree $workRoot $updatesRoot $appDir
              } catch {
                # Swapper cleanup is best-effort; startup cleanup in the relaunched process is the second safety layer.
              }
            }
            """;
    }

    private static string EscapePsSingleQuoted(string value) => value.Replace("'", "''");

    internal static bool CanWriteDirectory(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".osm-write-test-{Environment.ProcessId}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private string ApplyMirror(string url)
    {
        var prefix = (_settings.UpdateMirrorPrefix ?? "").Trim();
        if (string.IsNullOrEmpty(prefix)) return url;
        return prefix.EndsWith('/') ? prefix + url : prefix + "/" + url;
    }

    public void Dispose()
    {
        _http.Dispose();
        _noRedirectHttp.Dispose();
    }
}
