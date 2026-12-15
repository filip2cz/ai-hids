using AiHids.Core;
using AiHids.Core.Models;
using AiHids.Core.Snapshots;
using Xunit;

namespace AiHids.Tests;

public class SnapshotAndIntegrityTests : IDisposable
{
    private readonly string _tempDir;

    public SnapshotAndIntegrityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ai-hids-test-{Guid.NewGuid():N}");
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
    public void WriteAndValidateCasePackage_RoundtripSucceeds_AndDetectsTampering()
    {
        CaseDocument doc = CreateSampleCase("abcd1234ef567890", "2026-12-14T10-30-00Z_abcd1234ef567890", "2026-12-14T10:30:00Z");
        string casesRoot = Path.Combine(_tempDir, "cases");
        string writtenDir = CasePackageStore.WriteAtomicCasePackage(casesRoot, doc, maxCaseMb: 10);

        CaseValidationResult valid = CasePackageValidator.ValidateCaseDirectory(writtenDir, maxCaseMb: 10, requireStandardDirName: true);
        Assert.True(valid.IsValid, string.Join("; ", valid.Errors));
        Assert.NotNull(valid.Document);
        Assert.Equal("abcd1234ef567890", valid.Document!.CaseId);
        Assert.Single(valid.Document.Processes.Records);

        // Tamper with case.md
        string caseMdPath = Path.Combine(writtenDir, "case.md");
        string original = File.ReadAllText(caseMdPath, HashingHelper.Utf8NoBom);
        File.WriteAllText(caseMdPath, original.Replace("example.exe", "evilapp.exe"), HashingHelper.Utf8NoBom);

        CaseValidationResult tampered = CasePackageValidator.ValidateCaseDirectory(writtenDir, maxCaseMb: 10);
        Assert.False(tampered.IsValid);
        Assert.Contains(tampered.Errors, e => e.Contains("SHA-256 mismatch"));
    }

    [Fact]
    public void ApplyRetention_DeletesOnlyExpiredValidCaseDirectories()
    {
        string casesRoot = Path.Combine(_tempDir, "cases");
        Directory.CreateDirectory(casesRoot);

        // 20 days old -> should be deleted with 14-day retention
        CaseDocument oldDoc = CreateSampleCase("11111111aaaaaaaa", "2026-11-20T10-00-00Z_11111111aaaaaaaa", "2026-11-20T10:00:00Z");
        string oldDir = CasePackageStore.WriteAtomicCasePackage(casesRoot, oldDoc, 10);

        // 2 days old -> should be retained
        CaseDocument newDoc = CreateSampleCase("22222222bbbbbbbb", "2026-12-12T10-00-00Z_22222222bbbbbbbb", "2026-12-12T10:00:00Z");
        string newDir = CasePackageStore.WriteAtomicCasePackage(casesRoot, newDoc, 10);

        // Unrelated directory -> MUST NOT be deleted even if old
        string unrelatedDir = Path.Combine(casesRoot, "manual-notes");
        Directory.CreateDirectory(unrelatedDir);

        DateTime simulatedNow = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        int deleted = CasePackageStore.ApplyRetention(casesRoot, retentionDays: 14, nowUtc: simulatedNow);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(oldDir));
        Assert.True(Directory.Exists(newDir));
        Assert.True(Directory.Exists(unrelatedDir));
    }

    internal static CaseDocument CreateSampleCase(string caseId, string dirName, string collectedAtUtc)
    {
        return new CaseDocument
        {
            CaseId = caseId,
            CaseDirName = dirName,
            CollectedAtUtc = collectedAtUtc,
            HostId = "hids-test-host",
            Hostname = "[REDACTED]",
            Os = "Microsoft Windows 11 (10.0.26100, 64-bit)",
            CollectionStatus = CollectionStatuses.Complete,
            Processes = new CaseSectionResult<ProcessRecord>
            {
                Status = CollectionStatuses.Complete,
                Records =
                [
                    new ProcessRecord
                    {
                        Pid = 1234,
                        ParentPid = 1000,
                        Name = "example.exe",
                        ImagePath = @"C:\Program Files\Example\example.exe",
                        CommandLine = "\"C:\\Program Files\\Example\\example.exe\" --run",
                        StartedAtUtc = collectedAtUtc,
                        User = @"NT AUTHORITY\LOCAL SERVICE",
                        SessionId = 0,
                        Sha256 = new string('a', 64),
                        Signature = new SignatureInfo { Status = "valid", Signer = "CN=Example Corp" }
                    }
                ]
            },
            Services = new CaseSectionResult<ServiceRecord>
            {
                Status = CollectionStatuses.Complete,
                Records =
                [
                    new ServiceRecord
                    {
                        Name = "ExampleSvc",
                        DisplayName = "Example Service",
                        State = "Running",
                        StartMode = "Auto",
                        StartName = "LocalSystem",
                        ProcessId = 1234,
                        PathName = @"C:\Program Files\Example\example.exe -service",
                        ExecutablePath = @"C:\Program Files\Example\example.exe"
                    }
                ]
            },
            ScheduledTasks = new CaseSectionResult<ScheduledTaskRecord>
            {
                Status = CollectionStatuses.Complete,
                Records = []
            },
            RegistryPersistence = new CaseSectionResult<RegistryPersistenceRecord>
            {
                Status = CollectionStatuses.Complete,
                Records = []
            },
            Collection = new CollectionMetadata
            {
                StartedAtUtc = collectedAtUtc,
                FinishedAtUtc = collectedAtUtc,
                DurationMs = 150,
                OsBuild = "26100",
                Elevation = "non_admin"
            }
        };
    }
}
