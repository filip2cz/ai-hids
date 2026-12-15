using AiHids.Collectors;
using AiHids.Core;
using AiHids.Core.Config;
using AiHids.Core.Models;
using Xunit;

namespace AiHids.Tests;

public class CollectorsTests : IDisposable
{
    private readonly string _tempDir;

    public CollectorsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ai-hids-col-{Guid.NewGuid():N}");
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
    public void CommandLineParser_HandlesQuotedAndSystemPaths()
    {
        (string? exe1, string? args1) = CommandLineParser.SplitExecutableAndArguments("\"C:\\Program Files\\My App\\app.exe\" --flag 1");
        Assert.Equal(@"C:\Program Files\My App\app.exe", exe1);
        Assert.Equal("--flag 1", args1);

        string? normSys = CommandLineParser.NormalizeWindowsPath(@"\SystemRoot\System32\svchost.exe");
        Assert.NotNull(normSys);
        Assert.EndsWith(@"\System32\svchost.exe", normSys, StringComparison.OrdinalIgnoreCase);

        string? normNt = CommandLineParser.NormalizeWindowsPath(@"\??\C:\Windows\System32\drivers\null.sys");
        Assert.Equal(@"C:\Windows\System32\drivers\null.sys", normNt);
    }

    [Fact]
    public void FileMetadataInspector_BlocksDeviceAndNetworkPathsByDefault()
    {
        Assert.False(FileMetadataInspector.IsSafePathToInspect(@"\\.\PhysicalDrive0", allowNetworkPaths: false, out _));
        Assert.False(FileMetadataInspector.IsSafePathToInspect(@"\Device\HarddiskVolume1\foo.exe", allowNetworkPaths: false, out _));
        Assert.False(FileMetadataInspector.IsSafePathToInspect(@"\\fileserver\share\tool.exe", allowNetworkPaths: false, out _));
        Assert.True(FileMetadataInspector.IsSafePathToInspect(@"\\fileserver\share\tool.exe", allowNetworkPaths: true, out _));
    }

    [Fact]
    public void ScheduledTaskXmlParser_ExtractsActionsTriggersAndRedactsSecrets()
    {
        const string sampleXml = """
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>Contoso</Author>
    <Description>Sync Task</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>CORP\svc_sync</UserId>
      <LogonType>Password</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Actions Context="Author">
    <Exec>
      <Command>C:\Tools\sync.exe</Command>
      <Arguments>--token mySuperSecretToken123 --mode fast</Arguments>
      <WorkingDirectory>C:\Tools</WorkingDirectory>
    </Exec>
    <ComHandler>
      <ClassId>{12345678-1234-1234-1234-1234567890AB}</ClassId>
    </ComHandler>
  </Actions>
</Task>
""";

        var cfg = new AiHidsConfig { RedactUsernames = false, CollectCommandLine = true };
        ScheduledTaskRecord rec = ScheduledTaskCollector.ParseTaskXml(
            @"\Contoso\Sync", "Sync", true, "Ready", null, null, 0, sampleXml, cfg);

        Assert.Equal("Contoso", rec.Author);
        Assert.Equal(@"CORP\svc_sync", rec.Principal);
        Assert.Equal("HighestAvailable", rec.RunLevel);
        Assert.Single(rec.Triggers);
        Assert.Equal(2, rec.Actions.Count);
        Assert.Equal("Exec", rec.Actions[0].Type);
        Assert.DoesNotContain("mySuperSecretToken123", rec.Actions[0].Arguments);
        Assert.Contains("[REDACTED]", rec.Actions[0].Arguments);
        Assert.Equal("ComHandler", rec.Actions[1].Type);
        Assert.Equal("{12345678-1234-1234-1234-1234567890AB}", rec.Actions[1].ClassId);
    }

    [Fact]
    public void LiveWindowsCollection_CollectsAllSectionsAndHonorsCommandLineDisable()
    {
        var paths = AiHidsPaths.Resolve(
            appDirOverride: _tempDir,
            dataDirOverride: Path.Combine(_tempDir, "data"),
            analysisDirOverride: Path.Combine(_tempDir, "analysis"));

        var cfg = new AiHidsConfig
        {
            CollectCommandLine = false,
            MaxRecordsPerSection = 100,
            MaxCollectionMinutes = 2,
            HashFiles = true,
            VerifySignatures = true
        };

        var orchestrator = new SystemCollectorOrchestrator();
        CaseDocument doc = orchestrator.Collect(cfg, paths);

        Assert.NotEmpty(doc.CaseId);
        Assert.NotEmpty(doc.Processes.Records);
        Assert.NotEmpty(doc.Services.Records);
        Assert.NotEmpty(doc.ScheduledTasks.Records);
        Assert.NotEmpty(doc.RegistryPersistence.Records);

        // When collect_command_line is false, NO process may leak a command_line.
        Assert.All(doc.Processes.Records, p => Assert.Null(p.CommandLine));
    }
}
