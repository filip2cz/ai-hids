using AiHids.Cli;
using AiHids.Core;
using AiHids.Core.Diff;
using AiHids.Core.Models;
using AiHids.Core.Reports;
using AiHids.Core.Snapshots;
using Xunit;

namespace AiHids.Tests;

public class ReportAndDiffTests : IDisposable
{
    private readonly string _tempDir;

    public ReportAndDiffTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ai-hids-rep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SnapshotDiffEngine_DetectsAddedRemovedAndModifiedEntries()
    {
        CaseDocument older = SnapshotAndIntegrityTests.CreateSampleCase("old1111111111111", "2026-12-14T10-00-00Z_old1111111111111", "2026-12-14T10:00:00Z");
        CaseDocument newer = SnapshotAndIntegrityTests.CreateSampleCase("new2222222222222", "2026-12-14T10-30-00Z_new2222222222222", "2026-12-14T10:30:00Z");

        newer.Processes.Records.Add(new ProcessRecord
        {
            Pid = 9999,
            Name = "powershell.exe",
            ImagePath = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
            CommandLine = "powershell.exe -NoProfile"
        });

        newer.Services.Records[0].State = "Stopped";
        newer.RegistryPersistence.Records.Add(new RegistryPersistenceRecord
        {
            Hive = "HKCU",
            View = "default",
            KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
            ValueName = "Updater",
            ValueType = "String",
            Value = @"C:\Temp\upd.exe"
        });

        SnapshotDiffReport diff = SnapshotDiffEngine.Compare(older, newer);
        Assert.Equal(2, diff.AddedCount);
        Assert.Equal(0, diff.RemovedCount);
        Assert.Equal(1, diff.ModifiedCount);

        string md = SnapshotDiffEngine.RenderMarkdown(diff);
        Assert.Contains("powershell.exe", md);
        Assert.Contains("ExampleSvc", md);
        Assert.Contains("Updater", md);
    }

    [Fact]
    public void ReportRenderer_NeutralizesHtmlAndDangerousLinks()
    {
        string sanitized = ReportRenderer.SanitizeUntrustedProse("Pozor <img src=x onerror=alert(1)> a [stáhni](javascript:alert(1)) nebo https://evil.test/a");
        Assert.DoesNotContain("<img", sanitized);
        Assert.DoesNotContain("](javascript:", sanitized);
        Assert.Contains("&lt;img", sanitized);
        Assert.Contains("(`javascript:alert(1)`)", sanitized);
        Assert.Contains("`https://evil.test/a`", sanitized);
    }

    [Fact]
    public void CliRunner_EndToEnd_ConfigureCollectDiffVerifyExport()
    {
        string appDir = Path.Combine(_tempDir, "app");
        string dataDir = Path.Combine(_tempDir, "data");
        string analysisDir = Path.Combine(_tempDir, "analysis");
        Directory.CreateDirectory(appDir);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        // 1. Invalid configuration returns 40
        int badCfgExit = CliRunner.Run(
            ["configure", "--data-dir", dataDir, "--app-dir", appDir, "--interval-minutes", "1"],
            stdout, stderr);
        Assert.Equal(ExitCodes.InvalidConfig, badCfgExit);

        // 2. Valid configure returns 0
        int okCfgExit = CliRunner.Run(
            ["configure", "--data-dir", dataDir, "--app-dir", appDir, "--interval-minutes", "30", "--retention-days", "7"],
            stdout, stderr);
        Assert.Equal(ExitCodes.Success, okCfgExit);

        // 3. Collect returns 0 or 10 (partial if protected processes exist without elevation)
        int collectExit = CliRunner.Run(
            ["collect", "--data-dir", dataDir, "--app-dir", appDir, "--analysis-dir", analysisDir],
            stdout, stderr);
        Assert.True(collectExit is ExitCodes.Success or ExitCodes.PartialCollection, $"Unexpected collect exit {collectExit}: {stderr}");

        IReadOnlyList<StoredCaseSummary> cases = CasePackageStore.ListCases(Path.Combine(dataDir, "cases"));
        Assert.Single(cases);

        // 4. Verify integrity returns 0
        int verifyExit = CliRunner.Run(
            ["verify-integrity", cases[0].CaseDirPath, "--data-dir", dataDir, "--app-dir", appDir],
            stdout, stderr);
        Assert.Equal(ExitCodes.Success, verifyExit);

        // 5. Export ZIP
        string zipOut = Path.Combine(_tempDir, "export.zip");
        int exportExit = CliRunner.Run(
            ["export", cases[0].CaseId, "--out", zipOut, "--include-case", "--data-dir", dataDir, "--analysis-dir", analysisDir],
            stdout, stderr);
        Assert.Equal(ExitCodes.Success, exportExit);
        Assert.True(File.Exists(zipOut));
    }
}
