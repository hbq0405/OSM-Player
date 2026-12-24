using System.Diagnostics;
using System.Text;

namespace OsmDesktop;

internal sealed record UpdateCleanupOptions(
    string UpdatesRootDir,
    string RunningBaseDir,
    Version CurrentVersion,
    DateTime? UtcNow = null,
    TimeSpan? PendingUpdateRetention = null,
    string? ActiveDownloadWorkRoot = null,
    Action<string>? Log = null,
    bool WriteCleanupLog = true);

internal sealed record UpdateCleanupResult(
    int DeletedDirectories,
    int DeletedFiles,
    int SkippedEntries,
    int FailedEntries,
    long FreedBytes,
    IReadOnlyList<string> Warnings);

internal static class UpdatePackageCleaner
{
    internal const string StagingLockFileName = ".staging.lock";
    internal const string CleanupLogFileName = "cleanup.log";
    private const int MaxCleanupLogBytes = 32 * 1024;
    internal static readonly TimeSpan DefaultPendingUpdateRetention = TimeSpan.FromHours(24);

    private static readonly string[] CleanupFileExtensions = [".zip", ".tmp", ".part"];

    public static string GetDefaultUpdatesRootDir() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OSM-Player",
            "updates");

    public static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static bool TryParseTagVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;

        var trimmed = tag.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];
        if (string.IsNullOrWhiteSpace(trimmed)) return false;

        var dash = trimmed.IndexOf('-');
        var core = dash >= 0 ? trimmed[..dash] : trimmed;
        if (string.IsNullOrWhiteSpace(core)) return false;

        // Require dotted numeric version like 0.2.25 (avoid parsing bare integers or non-version names).
        if (!core.Contains('.')) return false;
        if (!Version.TryParse(core, out var parsed)) return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string EnsureTrailingSeparator(string normalizedPath) =>
        normalizedPath.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedPath
            : normalizedPath + Path.DirectorySeparatorChar;

    public static bool IsStrictDescendant(string candidateFullPath, string rootFullPath)
    {
        var candidate = NormalizePath(candidateFullPath);
        var root = NormalizePath(rootFullPath);
        if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
            return false;
        return candidate.StartsWith(EnsureTrailingSeparator(root), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if <paramref name="candidatePath"/> is equal to, an ancestor (parent) of,
    /// or a descendant (child) of <paramref name="protectedPath"/>.
    /// </summary>
    public static bool OverlapsPath(string candidatePath, string protectedPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(protectedPath))
            return true;

        var candidate = NormalizePath(candidatePath);
        var target = NormalizePath(protectedPath);

        if (string.Equals(candidate, target, StringComparison.OrdinalIgnoreCase))
            return true;

        // Candidate is an ancestor of protectedPath (deleting candidate would wipe protectedPath).
        if (target.StartsWith(EnsureTrailingSeparator(candidate), StringComparison.OrdinalIgnoreCase))
            return true;

        // Candidate is inside protectedPath (deleting candidate would modify running installation).
        if (candidate.StartsWith(EnsureTrailingSeparator(target), StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    public static bool IsReparsePoint(string path, out string? error)
    {
        error = null;
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            // Fail closed: if attributes cannot be inspected, treat as unsafe to delete.
            return true;
        }
    }

    public static bool IsSafeUpdatesRoot(string updatesRootFullPath)
    {
        if (string.IsNullOrWhiteSpace(updatesRootFullPath)) return false;
        var root = Path.GetPathRoot(updatesRootFullPath);
        if (string.IsNullOrEmpty(root)) return false;
        // Refuse drive roots like C:\
        if (string.Equals(updatesRootFullPath, root, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    public static bool HasActiveStagingLock(string directoryPath)
    {
        var lockPath = Path.Combine(directoryPath, StagingLockFileName);
        if (!File.Exists(lockPath)) return false;
        if (IsReparsePoint(lockPath, out _)) return true;

        try
        {
            using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static UpdateCleanupResult CleanupOldUpdatePackages(UpdateCleanupOptions options)
    {
        var warnings = new List<string>();
        int deletedDirs = 0;
        int deletedFiles = 0;
        int skipped = 0;
        int failed = 0;
        long freedBytes = 0;

        void Warn(string message)
        {
            warnings.Add(message);
            LogSafe(options.Log, $"[warn] {message}");
        }

        try
        {
            if (string.IsNullOrWhiteSpace(options.UpdatesRootDir) || string.IsNullOrWhiteSpace(options.RunningBaseDir))
                return new UpdateCleanupResult(0, 0, 0, 0, 0, warnings);

            var updatesRoot = NormalizePath(options.UpdatesRootDir);
            var runningBase = NormalizePath(options.RunningBaseDir);
            if (!IsSafeUpdatesRoot(updatesRoot) || !Directory.Exists(updatesRoot))
                return new UpdateCleanupResult(0, 0, 0, 0, 0, warnings);

            if (IsReparsePoint(updatesRoot, out var rootAttrErr))
            {
                Warn($"跳过 updates 根目录（ReparsePoint 或无法读取属性: {rootAttrErr ?? "ReparsePoint"}）: {updatesRoot}");
                return new UpdateCleanupResult(0, 0, 1, 0, 0, warnings);
            }

            var currentVersion = NormalizeVersion(options.CurrentVersion);
            var utcNow = options.UtcNow ?? DateTime.UtcNow;
            var pendingRetention = options.PendingUpdateRetention ?? DefaultPendingUpdateRetention;
            var activeWorkRoot = string.IsNullOrWhiteSpace(options.ActiveDownloadWorkRoot)
                ? null
                : NormalizePath(options.ActiveDownloadWorkRoot);

            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(updatesRoot);
            }
            catch (Exception ex)
            {
                Warn($"枚举 updates 目录失败: {ex.Message}");
                return new UpdateCleanupResult(0, 0, 0, 1, 0, warnings);
            }

            foreach (var rawEntry in entries)
            {
                string entry;
                try
                {
                    entry = NormalizePath(rawEntry);
                }
                catch (Exception ex)
                {
                    failed++;
                    Warn($"规范化路径失败 ({rawEntry}): {ex.Message}");
                    continue;
                }

                if (!IsStrictDescendant(entry, updatesRoot))
                {
                    skipped++;
                    Warn($"跳过非 updates 子路径: {entry}");
                    continue;
                }

                if (IsReparsePoint(entry, out var attrErr))
                {
                    skipped++;
                    Warn($"跳过符号链接/联接点 ({attrErr ?? "ReparsePoint"}): {entry}");
                    continue;
                }

                if (OverlapsPath(entry, runningBase))
                {
                    skipped++;
                    Warn($"保护当前运行目录相关路径: {entry}");
                    continue;
                }

                if (activeWorkRoot != null && OverlapsPath(entry, activeWorkRoot))
                {
                    skipped++;
                    continue;
                }

                if (Directory.Exists(entry))
                {
                    var name = Path.GetFileName(entry);
                    if (!TryParseTagVersion(name, out var dirVersion))
                    {
                        // Never touch non-version directories inside updates/.
                        skipped++;
                        continue;
                    }

                    if (HasActiveStagingLock(entry))
                    {
                        skipped++;
                        continue;
                    }

                    if (dirVersion > currentVersion)
                    {
                        var latestWriteUtc = GetDirectoryLatestWriteTimeUtc(entry);
                        if (utcNow - latestWriteUtc < pendingRetention)
                        {
                            // Preserve recently created higher-version staging directory.
                            skipped++;
                            continue;
                        }
                    }

                    var stats = SafeDeleteDirectory(entry, updatesRoot, runningBase, activeWorkRoot, Warn);
                    deletedFiles += stats.DeletedFiles;
                    freedBytes += stats.FreedBytes;
                    failed += stats.FailedEntries;
                    if (stats.DirectoryRemoved)
                        deletedDirs++;
                    else
                        skipped++;
                }
                else if (File.Exists(entry))
                {
                    var ext = Path.GetExtension(entry);
                    if (!IsCleanupFileExtension(ext))
                    {
                        skipped++;
                        continue;
                    }

                    if (TrySafeDeleteFile(entry, updatesRoot, runningBase, activeWorkRoot, out var bytes, out var err))
                    {
                        deletedFiles++;
                        freedBytes += bytes;
                    }
                    else
                    {
                        failed++;
                        if (!string.IsNullOrEmpty(err))
                            Warn($"删除残留文件失败 ({Path.GetFileName(entry)}): {err}");
                    }
                }
            }

            if (options.WriteCleanupLog && (deletedDirs > 0 || deletedFiles > 0 || failed > 0))
            {
                AppendBoundedCleanupLog(
                    updatesRoot,
                    utcNow,
                    currentVersion,
                    deletedDirs,
                    deletedFiles,
                    skipped,
                    failed,
                    freedBytes,
                    warnings);
            }
        }
        catch (Exception ex)
        {
            failed++;
            Warn($"更新包清理异常: {ex.Message}");
        }

        return new UpdateCleanupResult(deletedDirs, deletedFiles, skipped, failed, freedBytes, warnings);
    }

    internal static bool SafeDeleteStagingDirectory(string targetDir, string updatesRootDir, string runningBaseDir, Action<string>? log = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
                return true;

            var target = NormalizePath(targetDir);
            var updatesRoot = NormalizePath(updatesRootDir);
            var runningBase = NormalizePath(runningBaseDir);

            if (!IsSafeUpdatesRoot(updatesRoot) || !IsStrictDescendant(target, updatesRoot))
                return false;
            if (OverlapsPath(target, runningBase))
                return false;
            if (IsReparsePoint(target, out _))
                return false;

            var stats = SafeDeleteDirectory(target, updatesRoot, runningBase, activeWorkRoot: null, msg => LogSafe(log, msg));
            return stats.DirectoryRemoved;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsCleanupFileExtension(string? ext)
    {
        if (string.IsNullOrEmpty(ext)) return false;
        foreach (var candidate in CleanupFileExtensions)
        {
            if (ext.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static DateTime GetDirectoryLatestWriteTimeUtc(string directoryPath)
    {
        var latest = DateTime.MinValue;
        try
        {
            var created = Directory.GetCreationTimeUtc(directoryPath);
            var written = Directory.GetLastWriteTimeUtc(directoryPath);
            if (created > latest) latest = created;
            if (written > latest) latest = written;

            foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath))
            {
                if (IsReparsePoint(entry, out _)) continue;
                try
                {
                    var ts = Directory.Exists(entry)
                        ? Directory.GetLastWriteTimeUtc(entry)
                        : File.GetLastWriteTimeUtc(entry);
                    if (ts > latest) latest = ts;
                }
                catch { }
            }
        }
        catch { }

        return latest == DateTime.MinValue ? DateTime.UtcNow : latest;
    }

    private readonly record struct DeleteTreeStats(bool DirectoryRemoved, int DeletedFiles, int FailedEntries, long FreedBytes);

    private static DeleteTreeStats SafeDeleteDirectory(
        string directoryPath,
        string updatesRoot,
        string runningBase,
        string? activeWorkRoot,
        Action<string> warn)
    {
        if (!IsStrictDescendant(directoryPath, updatesRoot))
        {
            warn($"拒绝越界删除目录: {directoryPath}");
            return new DeleteTreeStats(false, 0, 0, 0);
        }

        if (OverlapsPath(directoryPath, runningBase))
        {
            warn($"拒绝删除受保护运行目录: {directoryPath}");
            return new DeleteTreeStats(false, 0, 0, 0);
        }

        if (activeWorkRoot != null && OverlapsPath(directoryPath, activeWorkRoot))
            return new DeleteTreeStats(false, 0, 0, 0);

        if (IsReparsePoint(directoryPath, out var attrErr))
        {
            warn($"拒绝跟随/删除符号链接或联接点 ({attrErr ?? "ReparsePoint"}): {directoryPath}");
            return new DeleteTreeStats(false, 0, 0, 0);
        }

        int deletedFiles = 0;
        int failedEntries = 0;
        long freedBytes = 0;
        bool allChildrenRemoved = true;

        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(directoryPath);
        }
        catch (DirectoryNotFoundException)
        {
            return new DeleteTreeStats(true, 0, 0, 0);
        }
        catch (Exception ex)
        {
            warn($"读取目录内容失败 ({directoryPath}): {ex.Message}");
            return new DeleteTreeStats(false, 0, 1, 0);
        }

        foreach (var rawChild in children)
        {
            string child;
            try
            {
                child = NormalizePath(rawChild);
            }
            catch (Exception ex)
            {
                allChildrenRemoved = false;
                failedEntries++;
                warn($"规范化子路径失败 ({rawChild}): {ex.Message}");
                continue;
            }

            if (!IsStrictDescendant(child, directoryPath))
            {
                allChildrenRemoved = false;
                warn($"跳过越界子路径: {child}");
                continue;
            }

            if (IsReparsePoint(child, out var childAttrErr))
            {
                allChildrenRemoved = false;
                warn($"跳过嵌套符号链接/联接点 ({childAttrErr ?? "ReparsePoint"}): {child}");
                continue;
            }

            if (OverlapsPath(child, runningBase))
            {
                allChildrenRemoved = false;
                warn($"保护嵌套运行目录路径: {child}");
                continue;
            }

            if (Directory.Exists(child))
            {
                var sub = SafeDeleteDirectory(child, updatesRoot, runningBase, activeWorkRoot, warn);
                deletedFiles += sub.DeletedFiles;
                failedEntries += sub.FailedEntries;
                freedBytes += sub.FreedBytes;
                if (!sub.DirectoryRemoved)
                    allChildrenRemoved = false;
            }
            else if (File.Exists(child))
            {
                if (TrySafeDeleteFile(child, updatesRoot, runningBase, activeWorkRoot, out var bytes, out var err))
                {
                    deletedFiles++;
                    freedBytes += bytes;
                }
                else
                {
                    allChildrenRemoved = false;
                    failedEntries++;
                    if (!string.IsNullOrEmpty(err))
                        warn($"删除文件失败 ({child}): {err}");
                }
            }
        }

        if (!allChildrenRemoved)
            return new DeleteTreeStats(false, deletedFiles, failedEntries, freedBytes);

        try
        {
            // Clear read-only attribute on the directory itself before non-recursive delete.
            var attrs = File.GetAttributes(directoryPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                warn($"删除前二次校验命中 ReparsePoint，已中止: {directoryPath}");
                return new DeleteTreeStats(false, deletedFiles, failedEntries, freedBytes);
            }
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(directoryPath, attrs & ~FileAttributes.ReadOnly);

            Directory.Delete(directoryPath, recursive: false);
            return new DeleteTreeStats(true, deletedFiles, failedEntries, freedBytes);
        }
        catch (DirectoryNotFoundException)
        {
            return new DeleteTreeStats(true, deletedFiles, failedEntries, freedBytes);
        }
        catch (Exception ex)
        {
            warn($"删除目录失败 ({directoryPath}): {ex.Message}");
            return new DeleteTreeStats(false, deletedFiles, failedEntries + 1, freedBytes);
        }
    }

    private static bool TrySafeDeleteFile(
        string filePath,
        string updatesRoot,
        string runningBase,
        string? activeWorkRoot,
        out long freedBytes,
        out string? error)
    {
        freedBytes = 0;
        error = null;

        try
        {
            if (!IsStrictDescendant(filePath, updatesRoot))
            {
                error = "非 updates 子路径";
                return false;
            }
            if (OverlapsPath(filePath, runningBase))
            {
                error = "受保护运行目录路径";
                return false;
            }
            if (activeWorkRoot != null && OverlapsPath(filePath, activeWorkRoot))
            {
                error = "正在下载/解压目录";
                return false;
            }

            var attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                error = "ReparsePoint";
                return false;
            }

            var info = new FileInfo(filePath);
            var len = info.Exists ? info.Length : 0;

            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);

            File.Delete(filePath);
            freedBytes = len;
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void LogSafe(Action<string>? logger, string message)
    {
        try
        {
            logger?.Invoke(message);
            Trace.WriteLine($"[OSM-Updater] {message}");
            var logPath = Environment.GetEnvironmentVariable("OSM_DESKTOP_LOG");
            if (!string.IsNullOrEmpty(logPath))
                File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss.fff} [updater] {message}{Environment.NewLine}");
        }
        catch { }
    }

    private static void AppendBoundedCleanupLog(
        string updatesRoot,
        DateTime utcNow,
        Version currentVersion,
        int deletedDirs,
        int deletedFiles,
        int skipped,
        int failed,
        long freedBytes,
        List<string> warnings)
    {
        try
        {
            var logPath = Path.Combine(updatesRoot, CleanupLogFileName);
            if (File.Exists(logPath) && IsReparsePoint(logPath, out _))
                return;

            var sb = new StringBuilder();
            sb.Append(utcNow.ToString("O"))
              .Append($" v{currentVersion.ToString(3)} deletedDirs={deletedDirs} deletedFiles={deletedFiles} skipped={skipped} failed={failed} freedMB={freedBytes / (1024.0 * 1024.0):F2}");
            if (warnings.Count > 0)
                sb.Append(" warnings=").Append(string.Join(" | ", warnings.Take(5)));
            sb.AppendLine();

            if (File.Exists(logPath))
            {
                var info = new FileInfo(logPath);
                if (info.Length > MaxCleanupLogBytes)
                {
                    var tail = File.ReadAllLines(logPath).TakeLast(30);
                    File.WriteAllText(logPath, string.Join(Environment.NewLine, tail) + Environment.NewLine, Encoding.UTF8);
                }
            }

            File.AppendAllText(logPath, sb.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Never allow log writing to impact startup or cleanup.
        }
    }
}
