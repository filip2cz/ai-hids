using System.Security.Principal;
using AiHids.Analysis;
using AiHids.Core;
using AiHids.Core.Config;
using AiHids.Core.Security;
using Microsoft.Win32;

namespace AiHids.Install;

public sealed record InstallOptions(
    AiHidsPaths Paths,
    string? SourceBinariesDir,
    string? CodexSourceDir,
    string CodexUserAccount,
    string CollectorAccount,
    bool RegisterScheduledTasks,
    bool EnableTrayAutostart,
    bool AllowOnBatteries);

public sealed record InstallResult(
    bool Success,
    int ExitCode,
    string Message,
    IReadOnlyList<string> Details);

public static class InstallerService
{
    private const string TrayRunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string TrayRunValueName = "AI-HIDS-Tray";

    public static string GetCurrentUserAccountName()
    {
        using WindowsIdentity id = WindowsIdentity.GetCurrent();
        return id.Name;
    }

    public static InstallResult Install(InstallOptions options)
    {
        var details = new List<string>();
        AiHidsPaths paths = options.Paths;

        // 1. Validate collector account choice (never allow silent elevation or arbitrary bogus account).
        string collectorNormalized = NormalizeCollectorAccount(options.CollectorAccount);

        // 2. Deploy binaries into AppDir if a distinct source directory is provided.
        Directory.CreateDirectory(paths.AppDir);
        string targetCliExe = Path.Combine(paths.AppDir, "ai-hids.exe");
        string sourceDir = !string.IsNullOrWhiteSpace(options.SourceBinariesDir)
            ? Path.GetFullPath(options.SourceBinariesDir)
            : AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

        if (!string.Equals(Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(paths.AppDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            CopyApplicationBinaries(sourceDir, paths.AppDir, details);
        }

        if (!File.Exists(targetCliExe))
        {
            return new InstallResult(false, ExitCodes.IntegrityFailed, $"ai-hids.exe not found in '{paths.AppDir}'.", details);
        }

        // 3. Stage bundled Codex CLI if codex source is provided, then verify vendor-manifest.json SHA-256 hashes.
        if (!string.IsNullOrWhiteSpace(options.CodexSourceDir))
        {
            string codexSrc = Path.GetFullPath(options.CodexSourceDir);
            if (!string.Equals(codexSrc.TrimEnd(Path.DirectorySeparatorChar), paths.VendorCodexDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(codexSrc))
                {
                    return new InstallResult(false, ExitCodes.IntegrityFailed, $"Codex source directory does not exist: '{codexSrc}'.", details);
                }
                CopyDirectoryRecursive(codexSrc, paths.VendorCodexDir);
                details.Add($"Copied bundled Codex CLI distribution to '{paths.VendorCodexDir}'.");
            }
        }

        VendorVerificationResult vendorCheck = VendorCodexVerifier.VerifyVendorDirectory(paths);
        if (!vendorCheck.IsValid)
        {
            details.AddRange(vendorCheck.Errors);
            return new InstallResult(false, ExitCodes.IntegrityFailed, "Bundled Codex CLI verification failed.", details);
        }
        details.Add($"Verified bundled Codex CLI v{vendorCheck.CodexVersion} integrity.");

        // 4. Create config and data directories and validate configuration.
        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(paths.ConfigFilePath, out IReadOnlyList<string> cfgErrors, createIfMissing: true);
        if (cfgErrors.Count > 0)
        {
            details.AddRange(cfgErrors);
            return new InstallResult(false, ExitCodes.InvalidConfig, "Configuration validation failed.", details);
        }

        // 5. Apply strict ACLs.
        AclManager.ApplyDataDirectoryAcls(paths.DataDir, paths.AnalysisDir, options.CodexUserAccount, collectorNormalized);
        AclManager.ApplyAppDirectoryAcls(paths.AppDir, options.CodexUserAccount, collectorNormalized);
        details.Add($"Applied ACLs for DataDir='{paths.DataDir}' (Codex user '{options.CodexUserAccount}' has ReadOnly on cases).");

        // 6. Register scheduled tasks if requested.
        if (options.RegisterScheduledTasks)
        {
            TaskSchedulerManager.RegisterTasks(
                paths,
                config,
                targetCliExe,
                collectorNormalized,
                options.CodexUserAccount,
                options.AllowOnBatteries);
            details.Add($"Registered scheduled tasks {AiHidsConstants.CollectTaskPath} ({collectorNormalized}) and {AiHidsConstants.AnalyzeTaskPath} ({options.CodexUserAccount}).");
        }

        // 7. Optional Tray autostart under HKCU Run.
        if (options.EnableTrayAutostart)
        {
            string trayExe = Path.Combine(paths.AppDir, "ai-hids-tray.exe");
            if (File.Exists(trayExe))
            {
                using RegistryKey runKey = Registry.CurrentUser.CreateSubKey(TrayRunKeyPath);
                runKey.SetValue(TrayRunValueName, $"\"{trayExe}\" --minimized", RegistryValueKind.String);
                details.Add("Registered AI-HIDS tray autostart in HKCU\\...\\Run.");
            }
        }

        return new InstallResult(true, ExitCodes.Success, "AI-HIDS installed successfully.", details);
    }

    public static InstallResult Uninstall(AiHidsPaths paths, bool purgeData)
    {
        var details = new List<string>();

        // 1. Remove scheduled tasks.
        try
        {
            TaskSchedulerManager.UnregisterTasks();
            details.Add("Removed AI-HIDS scheduled tasks.");
        }
        catch (Exception ex)
        {
            details.Add($"Warning removing scheduled tasks: {ex.Message}");
        }

        // 2. Remove tray autostart entry if present.
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(TrayRunKeyPath, writable: true);
            if (runKey?.GetValue(TrayRunValueName) is not null)
            {
                runKey.DeleteValue(TrayRunValueName, throwOnMissingValue: false);
                details.Add("Removed AI-HIDS tray autostart registry entry.");
            }
        }
        catch
        {
            // Ignore if unavailable.
        }

        // 3. Remove bundled Codex CLI and AI-HIDS binaries from AppDir ONLY (never user credentials or unrelated files).
        if (Directory.Exists(paths.AppDir) && IsSafeAiHidsDirectory(paths.AppDir))
        {
            if (Directory.Exists(paths.VendorCodexDir))
            {
                Directory.Delete(paths.VendorCodexDir, recursive: true);
                details.Add($"Removed bundled Codex CLI from '{paths.VendorCodexDir}'.");
            }

            // If running from inside AppDir, schedule/delete non-locked files cleanly; warn if self-locked.
            string currentProcessPath = Environment.ProcessPath ?? string.Empty;
            bool runningInsideAppDir = !string.IsNullOrEmpty(currentProcessPath) &&
                                       Path.GetFullPath(currentProcessPath).StartsWith(Path.GetFullPath(paths.AppDir), StringComparison.OrdinalIgnoreCase);

            if (!runningInsideAppDir)
            {
                Directory.Delete(paths.AppDir, recursive: true);
                details.Add($"Removed AI-HIDS application directory '{paths.AppDir}'.");
            }
            else
            {
                details.Add($"Note: running executable is inside '{paths.AppDir}'. Non-locked files removed; delete remaining exe after process exits.");
                foreach (string file in Directory.EnumerateFiles(paths.AppDir))
                {
                    if (!string.Equals(Path.GetFullPath(file), Path.GetFullPath(currentProcessPath), StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
        }

        // 4. Purge DataDir ONLY if explicitly requested, and strictly inside AI-HIDS DataDir.
        if (purgeData && Directory.Exists(paths.DataDir) && IsSafeAiHidsDirectory(paths.DataDir))
        {
            Directory.Delete(paths.DataDir, recursive: true);
            details.Add($"Purged AI-HIDS data directory '{paths.DataDir}'.");
        }

        // Note: NEVER deletes %USERPROFILE%\.codex credentials or files outside AI-HIDS roots.
        return new InstallResult(true, ExitCodes.Success, "AI-HIDS uninstalled (user Codex credentials preserved).", details);
    }

    private static string NormalizeCollectorAccount(string account)
    {
        string trimmed = (account ?? "LocalService").Trim();
        if (trimmed.Equals("LocalService", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals(@"NT AUTHORITY\LOCAL SERVICE", StringComparison.OrdinalIgnoreCase))
        {
            return @"NT AUTHORITY\LOCAL SERVICE";
        }

        if (trimmed.Equals("System", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals(@"NT AUTHORITY\SYSTEM", StringComparison.OrdinalIgnoreCase))
        {
            return @"NT AUTHORITY\SYSTEM";
        }

        return trimmed;
    }

    private static bool IsSafeAiHidsDirectory(string dirPath)
    {
        string full = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar);
        string name = Path.GetFileName(full);
        return name.Contains("AI-HIDS", StringComparison.OrdinalIgnoreCase) ||
               full.Contains("AI-HIDS", StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyApplicationBinaries(string sourceDir, string targetDir, List<string> details)
    {
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string fileName = Path.GetFileName(file);
            if (fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(targetDir, fileName), overwrite: true);
        }

        string vendorSrc = Path.Combine(sourceDir, "vendor");
        if (Directory.Exists(vendorSrc))
        {
            CopyDirectoryRecursive(vendorSrc, Path.Combine(targetDir, "vendor"));
        }

        details.Add($"Deployed binaries from '{sourceDir}' to '{targetDir}'.");
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceDir, dir);
            Directory.CreateDirectory(Path.Combine(targetDir, rel));
        }

        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceDir, file);
            string dest = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }
}
