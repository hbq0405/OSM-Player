using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OsmDesktop;

internal static class UpdateCleanupSelfTest
{
    private sealed record CaseResult(string Name, bool Passed, string Detail);

    public static int Run(string? reportPath = null)
    {
        var results = new List<CaseResult>();
        var sandbox = Path.Combine(Path.GetTempPath(), $"osm-updater-selftest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sandbox);

        void RunCase(string name, Action body)
        {
            try
            {
                body();
                results.Add(new CaseResult(name, true, "OK"));
            }
            catch (Exception ex)
            {
                results.Add(new CaseResult(name, false, ex.Message));
            }
        }

        try
        {
            RunCase("version_parser", TestVersionParser);
            RunCase("cleanup_old_current_and_temp_files", () => TestCleanupOldCurrentAndTempFiles(sandbox));
            RunCase("protect_running_directory_exact_parent_child", () => TestProtectRunningDirectory(sandbox));
            RunCase("preserve_higher_version_and_active_staging", () => TestPreserveHigherVersionAndActiveStaging(sandbox));
            RunCase("preserve_non_version_dirs_and_locked_file_tolerance", () => TestNonVersionDirsAndLockedFileTolerance(sandbox));
            RunCase("protect_reparse_points_and_junctions", () => TestProtectReparsePoints(sandbox));
            RunCase("layer1_powershell_swapper_cleanup_and_safety", () => TestLayer1PowerShellSwapper(sandbox));
        }
        finally
        {
            CleanupSandbox(sandbox);
        }

        var passed = results.All(r => r.Passed);
        var summary = new
        {
            ok = passed,
            passedCount = results.Count(r => r.Passed),
            totalCount = results.Count,
            cases = results
        };
        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });

        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(reportPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(reportPath, json, Encoding.UTF8);
        }

        try
        {
            foreach (var r in results)
                Console.WriteLine($"[{(r.Passed ? "PASS" : "FAIL")}] {r.Name}: {r.Detail}");
            Console.WriteLine($"Self-test summary: {summary.passedCount}/{summary.totalCount} passed.");
        }
        catch { }

        return passed ? 0 : 1;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void TestVersionParser()
    {
        Assert(GitHubUpdater.ExtractTagFromRedirect("https://github.com/hbq0405/OSM-Player/releases/tag/v0.2.25") == "v0.2.25",
            "ExtractTagFromRedirect failed");

        Assert(UpdatePackageCleaner.TryParseTagVersion("v0.2.25", out var v1) && v1 == new Version(0, 2, 25), "v0.2.25 parse failed");
        Assert(UpdatePackageCleaner.TryParseTagVersion("0.2.24", out var v2) && v2 == new Version(0, 2, 24), "0.2.24 parse failed");
        Assert(UpdatePackageCleaner.TryParseTagVersion("V0.2.26-rc.1", out var v3) && v3 == new Version(0, 2, 26), "V0.2.26-rc.1 parse failed");
        Assert(!UpdatePackageCleaner.TryParseTagVersion("manual-backup", out _), "manual-backup should not parse as version");
        Assert(!UpdatePackageCleaner.TryParseTagVersion("vNext", out _), "vNext should not parse as version");
        Assert(!UpdatePackageCleaner.TryParseTagVersion("123", out _), "bare integer should not parse as version");

        Assert(GitHubUpdater.TryParseNewerVersion("v0.2.26", new Version(0, 2, 25), out _), "v0.2.26 should be newer than 0.2.25");
        Assert(!GitHubUpdater.TryParseNewerVersion("v0.2.25", new Version(0, 2, 25), out _), "v0.2.25 should not be newer than 0.2.25");
        Assert(!GitHubUpdater.TryParseNewerVersion("v0.2.24", new Version(0, 2, 25), out _), "v0.2.24 should not be newer than 0.2.25");
    }

    private static void TestCleanupOldCurrentAndTempFiles(string sandbox)
    {
        var root = Path.Combine(sandbox, "case1");
        var updates = Path.Combine(root, "updates");
        var appDir = Path.Combine(root, "app");
        Directory.CreateDirectory(updates);
        Directory.CreateDirectory(appDir);

        var oldDir = Path.Combine(updates, "v0.2.10");
        CreateSampleFile(Path.Combine(oldDir, "OSM-Player-win-x64.zip"), 4096);
        CreateSampleFile(Path.Combine(oldDir, "stage", "OSM-Player.exe"), 8192);
        CreateSampleFile(Path.Combine(oldDir, "stage", "sub", "mpv-2.dll"), 2048);

        var oldNoVDir = Path.Combine(updates, "0.2.24");
        CreateSampleFile(Path.Combine(oldNoVDir, "apply-update.ps1"), 512);

        var sameVerDir = Path.Combine(updates, "v0.2.25");
        CreateSampleFile(Path.Combine(sameVerDir, "stage", "OSM-Player.exe"), 4096);

        var preVerDir = Path.Combine(updates, "v0.2.25-rc1");
        CreateSampleFile(Path.Combine(preVerDir, "stage", "OSM-Player.exe"), 1024);

        var strayZip = Path.Combine(updates, "OSM-Player-win-x64.zip");
        var strayTmp = Path.Combine(updates, "download.tmp");
        var strayPart = Path.Combine(updates, "broken.part");
        var errLog = Path.Combine(updates, "last-update-error.txt");
        var keepTxt = Path.Combine(updates, "readme.txt");
        CreateSampleFile(strayZip, 1024);
        CreateSampleFile(strayTmp, 512);
        CreateSampleFile(strayPart, 256);
        CreateSampleFile(errLog, 64);
        CreateSampleFile(keepTxt, 64);

        var res = UpdatePackageCleaner.CleanupOldUpdatePackages(new UpdateCleanupOptions(
            UpdatesRootDir: updates,
            RunningBaseDir: appDir,
            CurrentVersion: new Version(0, 2, 25),
            WriteCleanupLog: true));

        Assert(!Directory.Exists(oldDir), "v0.2.10 should be deleted");
        Assert(!Directory.Exists(oldNoVDir), "0.2.24 should be deleted");
        Assert(!Directory.Exists(sameVerDir), "v0.2.25 (current installed version residue) should be deleted");
        Assert(!Directory.Exists(preVerDir), "v0.2.25-rc1 should be deleted");
        Assert(!File.Exists(strayZip), "stray .zip should be deleted");
        Assert(!File.Exists(strayTmp), "stray .tmp should be deleted");
        Assert(!File.Exists(strayPart), "stray .part should be deleted");
        Assert(File.Exists(errLog), "last-update-error.txt must be preserved");
        Assert(File.Exists(keepTxt), "non-temp file readme.txt must be preserved");
        Assert(File.Exists(Path.Combine(updates, UpdatePackageCleaner.CleanupLogFileName)), "cleanup.log should be written");
        Assert(res.DeletedDirectories == 4, $"Expected 4 deleted directories, got {res.DeletedDirectories}");
        Assert(res.FailedEntries == 0, $"Expected 0 failed entries, got {res.FailedEntries}");
        Assert(res.FreedBytes >= 20000, $"Expected FreedBytes >= 20000, got {res.FreedBytes}");
    }

    private static void TestProtectRunningDirectory(string sandbox)
    {
        // Subcase A: RunningBaseDir equals updates/v0.2.25
        var rootA = Path.Combine(sandbox, "case2a");
        var updatesA = Path.Combine(rootA, "updates");
        var runningSame = Path.Combine(updatesA, "v0.2.25");
        var siblingOld = Path.Combine(updatesA, "v0.2.10");
        CreateSampleFile(Path.Combine(runningSame, "OSM-Player.exe"), 1024);
        CreateSampleFile(Path.Combine(siblingOld, "OSM-Player.exe"), 1024);

        UpdatePackageCleaner.CleanupOldUpdatePackages(new UpdateCleanupOptions(
            UpdatesRootDir: updatesA,
            RunningBaseDir: runningSame,
            CurrentVersion: new Version(0, 2, 25),
            WriteCleanupLog: false));

        Assert(Directory.Exists(runningSame) && File.Exists(Path.Combine(runningSame, "OSM-Player.exe")),
            "Exact running directory must never be deleted");
        Assert(!Directory.Exists(siblingOld), "Sibling old directory should still be cleaned");

        // Subcase B: RunningBaseDir is a CHILD inside updates/v0.2.25/stage (v0.2.25 is ancestor/parent)
        var rootB = Path.Combine(sandbox, "case2b");
        var updatesB = Path.Combine(rootB, "updates");
        var parentVer = Path.Combine(updatesB, "v0.2.25");
        var runningChild = Path.Combine(parentVer, "stage");
        CreateSampleFile(Path.Combine(runningChild, "OSM-Player.exe"), 1024);
        CreateSampleFile(Path.Combine(parentVer, "extra.zip"), 512);

        UpdatePackageCleaner.CleanupOldUpdatePackages(new UpdateCleanupOptions(
            UpdatesRootDir: updatesB,
            RunningBaseDir: runningChild,
            CurrentVersion: new Version(0, 2, 25),
            WriteCleanupLog: false));

        Assert(Directory.Exists(parentVer) && File.Exists(Path.Combine(runningChild, "OSM-Player.exe")),
            "Ancestor directory of running directory must never be deleted");

        // Subcase C: RunningBaseDir is a PARENT of updates/v0.2.25 (v0.2.25 is descendant/child)
        var rootC = Path.Combine(sandbox, "case2c");
        var updatesC = Path.Combine(rootC, "updates");
        var childVer = Path.Combine(updatesC, "v0.2.25");
        CreateSampleFile(Path.Combine(childVer, "OSM-Player.exe"), 1024);

        UpdatePackageCleaner.CleanupOldUpdatePackages(new UpdateCleanupOptions(
            UpdatesRootDir: updatesC,
            RunningBaseDir: rootC,
            CurrentVersion: new Version(0, 2, 25),
            WriteCleanupLog: false));

        Assert(Directory.Exists(childVer) && File.Exists(Path.Combine(childVer, "OSM-Player.exe")),
            "Descendant directory inside running directory must never be deleted");
    }

    private static void TestPreserveHigherVersionAndActiveStaging(string sandbox)
    {
        var root = Path.Combine(sandbox, "case3");
        var updates = Path.Combine(root, "updates");
        var appDir = Path.Combine(root, "app");
        Directory.CreateDirectory(updates);
        Directory.CreateDirectory(appDir);

        var now = DateTime.UtcNow;

        // Fresh higher version -> MUST preserve
        var freshHigher = Path.Combine(updates, "v0.2.26");
        CreateSampleFile(Path.Combine(freshHigher, "stage", "OSM-Player.exe"), 1024);

        // Stale higher version (older than 24h) -> cleaned
        var staleHigher = Path.Combine(updates, "v0.2.27");
        var staleFile = Path.Combine(staleHigher, "OSM-Player-win-x64.zip");
        CreateSampleFile(staleFile, 1024);
        var oldTime = now.AddHours(-48);
        File.SetCreationTimeUtc(staleFile, oldTime);
        File.SetLastWriteTimeUtc(staleFile, oldTime);
        Directory.SetCreationTimeUtc(staleHigher, oldTime);
        Directory.SetLastWriteTimeUtc(staleHigher, oldTime);

        // Active in-process work root -> MUST preserve even if version <= current
        var activeWorkRoot = Path.Combine(updates, "v0.2.20");
        CreateSampleFile(Path.Combine(activeWorkRoot, "OSM-Player-win-x64.zip.tmp"), 1024);

        // Active cross-process .staging.lock -> MUST preserve even if version <= current
        var lockedStaging = Path.Combine(updates, "v0.2.21");
        Directory.CreateDirectory(lockedStaging);
        CreateSampleFile(Path.Combine(lockedStaging, "partial.bin"), 1024);
        var lockFile = Path.Combine(lockedStaging, UpdatePackageCleaner.StagingLockFileName);

        using (var _ = new FileStream(lockFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            UpdatePackageCleaner.CleanupOldUpdatePackages(new UpdateCleanupOptions(
                UpdatesRootDir: updates,
                RunningBaseDir: appDir,
                CurrentVersion: new Version(0, 2, 25),
                UtcNow: now,
                PendingUpdateRetention: TimeSpan.FromHours(24),
                ActiveDownloadWorkRoot: activeWorkRoot,
                WriteCleanupLog: false));

            Assert(Directory.Exists(freshHigher), "Recent higher-version pending directory must be preserved");
            Assert(!Directory.Exists(staleHigher), "Stale abandoned higher-version directory (>24h) should be cleaned");
            Assert(Directory.Exists(activeWorkRoot), "ActiveDownloadWorkRoot must be preserved");
            Assert(Directory.Exists(lockedStaging), "Directory with active .staging.lock must be preserved");
        }
    }

    private static void TestNonVersionDirsAndLockedFileTolerance(string sandbox)
    {
        var root = Path.Combine(sandbox, "case4");
        var updates = Path.Combine(root, "updates");
        var appDir = Path.Combine(root, "app");
        Directory.CreateDirectory(updates);
        Directory.CreateDirectory(appDir);

        var nonVerDir = Path.Combine(updates, "manual-backup");
        CreateSampleFile(Path.Combine(nonVerDir, "data.bin"), 512);

        var lockedVerDir = Path.Combine(updates, "v0.2.18");
        var lockedFile = Path.Combine(lockedVerDir, "locked.dll");
        var unlockedFile = Path.Combine(lockedVerDir, "unlocked.bin");
        CreateSampleFile(lockedFile, 512);
        CreateSampleFile(unlockedFile, 1024);

        var siblingOldDir = Path.Combine(updates, "v0.2.17");
        CreateSampleFile(Path.Combine(siblingOldDir, "old.bin"), 1024);

        using (var _ = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var res = UpdatePackageCleaner.CleanupOldUpdatePackages(new UpdateCleanupOptions(
                UpdatesRootDir: updates,
                RunningBaseDir: appDir,
                CurrentVersion: new Version(0, 2, 25),
                WriteCleanupLog: false));

            Assert(Directory.Exists(nonVerDir) && File.Exists(Path.Combine(nonVerDir, "data.bin")),
                "Non-version directory must be preserved");
            Assert(!File.Exists(unlockedFile), "Unlocked file inside partially-locked dir should still be cleaned");
            Assert(File.Exists(lockedFile), "Locked file should remain without crashing");
            Assert(!Directory.Exists(siblingOldDir), "Sibling old directory must still be cleaned despite locked file elsewhere");
            Assert(res.FailedEntries >= 1, "FailedEntries should record locked file");
            Assert(res.Warnings.Count >= 1, "Warnings should record locked file tolerance");
        }
    }

    private static void TestProtectReparsePoints(string sandbox)
    {
        var root = Path.Combine(sandbox, "case5");
        var updates = Path.Combine(root, "updates");
        var appDir = Path.Combine(root, "app");
        var victimDir = Path.Combine(root, "victim");
        Directory.CreateDirectory(updates);
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(victimDir);

        var victimFile = Path.Combine(victimDir, "important.txt");
        CreateSampleFile(victimFile, 256);

        // Top-level junction disguised as an old version directory
        var topJunction = Path.Combine(updates, "v0.2.11");
        CreateDirectoryJunction(topJunction, victimDir);

        // Nested junction inside a normal old version directory
        var parentOld = Path.Combine(updates, "v0.2.12");
        Directory.CreateDirectory(parentOld);
        var normalFile = Path.Combine(parentOld, "normal.txt");
        CreateSampleFile(normalFile, 512);
        var nestedJunction = Path.Combine(parentOld, "linked_sub");
        CreateDirectoryJunction(nestedJunction, victimDir);

        // UpdatesRoot itself as a junction
        var rootJunction = Path.Combine(root, "updates_link");
        CreateDirectoryJunction(rootJunction, updates);

        try
        {
            // 1) Root is a junction -> must skip entirely
            var resRoot = UpdatePackageCleaner.CleanupOldUpdatePackages(new UpdateCleanupOptions(
                UpdatesRootDir: rootJunction,
                RunningBaseDir: appDir,
                CurrentVersion: new Version(0, 2, 25),
                WriteCleanupLog: false));
            Assert(File.Exists(normalFile), "Cleanup through root junction must be skipped");
            Assert(resRoot.Warnings.Count >= 1, "Root junction should emit warning");

            // 2) Normal root with top-level & nested junctions
            var res = UpdatePackageCleaner.CleanupOldUpdatePackages(new UpdateCleanupOptions(
                UpdatesRootDir: updates,
                RunningBaseDir: appDir,
                CurrentVersion: new Version(0, 2, 25),
                WriteCleanupLog: false));

            Assert(Directory.Exists(topJunction), "Top-level junction must NOT be deleted");
            Assert(Directory.Exists(nestedJunction), "Nested junction must NOT be deleted");
            Assert(!File.Exists(normalFile), "Normal file next to nested junction should be cleaned");
            Assert(File.Exists(victimFile), "Target file behind junction must NEVER be deleted");
            Assert(res.Warnings.Count >= 2, "Junction protections should emit warnings");
        }
        finally
        {
            RemoveJunctionOnly(rootJunction);
            RemoveJunctionOnly(nestedJunction);
            RemoveJunctionOnly(topJunction);
        }
    }

    private static void TestLayer1PowerShellSwapper(string sandbox)
    {
        var root = Path.Combine(sandbox, "case6");
        var updates = Path.Combine(root, "updates");
        var workRoot = Path.Combine(updates, "v0.2.26");
        var stageDir = Path.Combine(workRoot, "stage");
        var appDir = Path.Combine(root, "app");
        Directory.CreateDirectory(stageDir);
        Directory.CreateDirectory(appDir);

        var zipPath = Path.Combine(workRoot, "OSM-Player-win-x64.zip");
        var errorLogPath = Path.Combine(updates, "last-update-error.txt");
        var exePath = Path.Combine(appDir, "OSM-Player.exe");

        File.WriteAllText(exePath, "old-version", Encoding.UTF8);
        File.WriteAllText(Path.Combine(stageDir, "OSM-Player.exe"), "new-version-0.2.26", Encoding.UTF8);
        CreateSampleFile(Path.Combine(stageDir, "sub", "payload.dll"), 1024);
        CreateSampleFile(zipPath, 1024);
        File.WriteAllText(errorLogPath, "previous error", Encoding.UTF8);

        var scriptPath = Path.Combine(workRoot, "apply-update.ps1");
        var script = GitHubUpdater.BuildApplyUpdateScript(
            waitPid: 0,
            updatesRoot: updates,
            workRoot: workRoot,
            stageDir: stageDir,
            zipPath: zipPath,
            appDir: appDir,
            exePath: exePath,
            errorLogPath: errorLogPath,
            needsElevation: false,
            skipRelaunch: true);
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        RunPowerShellScript(scriptPath);

        Assert(File.ReadAllText(exePath, Encoding.UTF8) == "new-version-0.2.26", "Swapper script did not copy updated exe");
        Assert(File.Exists(Path.Combine(appDir, "sub", "payload.dll")), "Swapper script did not copy nested files");
        Assert(!File.Exists(errorLogPath), "Swapper script should clear last-update-error.txt on success");
        Assert(!Directory.Exists(stageDir), "Swapper script should delete stage directory after copy");
        Assert(!File.Exists(zipPath), "Swapper script should delete zip file after copy");
        Assert(!Directory.Exists(workRoot), "Swapper script should delete workRoot directory after copy");

        // Second swapper check: nested junction inside workRoot must NOT be followed or deleted
        var workRoot2 = Path.Combine(updates, "v0.2.27");
        var stageDir2 = Path.Combine(workRoot2, "stage");
        var victimDir = Path.Combine(root, "ps-victim");
        Directory.CreateDirectory(stageDir2);
        Directory.CreateDirectory(victimDir);
        var victimFile = Path.Combine(victimDir, "keep.txt");
        CreateSampleFile(victimFile, 128);
        File.WriteAllText(Path.Combine(stageDir2, "OSM-Player.exe"), "new-version-0.2.27", Encoding.UTF8);
        var junction2 = Path.Combine(workRoot2, "extra-link");
        CreateDirectoryJunction(junction2, victimDir);

        try
        {
            var scriptPath2 = Path.Combine(workRoot2, "apply-update.ps1");
            var script2 = GitHubUpdater.BuildApplyUpdateScript(
                waitPid: 0,
                updatesRoot: updates,
                workRoot: workRoot2,
                stageDir: stageDir2,
                zipPath: Path.Combine(workRoot2, "OSM-Player-win-x64.zip"),
                appDir: appDir,
                exePath: exePath,
                errorLogPath: errorLogPath,
                needsElevation: false,
                skipRelaunch: true);
            File.WriteAllText(scriptPath2, script2, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            RunPowerShellScript(scriptPath2);

            Assert(File.ReadAllText(exePath, Encoding.UTF8) == "new-version-0.2.27", "Second swapper did not copy updated exe");
            Assert(!Directory.Exists(stageDir2), "Second swapper should still remove stage directory");
            Assert(Directory.Exists(junction2), "Swapper must NOT delete junction inside workRoot");
            Assert(File.Exists(victimFile), "Swapper must NEVER touch target behind junction");
        }
        finally
        {
            RemoveJunctionOnly(junction2);
        }
    }

    private static void RunPowerShellScript(string scriptPath)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Failed to launch powershell.exe");

        var stderr = proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(30_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("PowerShell swapper self-test timed out");
        }
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"PowerShell swapper exited with code {proc.ExitCode}: {stderr}");
    }

    private static void CreateSampleFile(string path, int sizeBytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, new byte[sizeBytes]);
    }

    private static void CreateDirectoryJunction(string linkPath, string targetPath)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Failed to launch cmd.exe for mklink /J");

        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0 || !Directory.Exists(linkPath))
            throw new InvalidOperationException($"mklink /J failed ({proc.ExitCode}): {stderr}");
    }

    private static void RemoveJunctionOnly(string linkPath)
    {
        try
        {
            if (Directory.Exists(linkPath))
                Directory.Delete(linkPath, recursive: false);
        }
        catch { }
    }

    private static void CleanupSandbox(string sandbox)
    {
        try
        {
            if (Directory.Exists(sandbox))
                Directory.Delete(sandbox, recursive: true);
        }
        catch { }
    }
}
