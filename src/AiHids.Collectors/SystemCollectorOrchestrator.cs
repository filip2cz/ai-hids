using System.Diagnostics;
using System.Management;
using System.Security.Principal;
using AiHids.Core;
using AiHids.Core.Config;
using AiHids.Core.Models;
using AiHids.Core.Security;

namespace AiHids.Collectors;

public sealed class SystemCollectorOrchestrator
{
    public CaseDocument Collect(AiHidsConfig config, AiHidsPaths paths)
    {
        DateTime startedUtc = DateTime.UtcNow;
        var totalSw = Stopwatch.StartNew();

        using var deadlineCts = new CancellationTokenSource(TimeSpan.FromMinutes(config.MaxCollectionMinutes));
        CancellationToken token = deadlineCts.Token;

        string caseId = Guid.NewGuid().ToString("N")[..16];
        string timestampPrefix = startedUtc.ToString("yyyy-MM-dd'T'HH-mm-ss'Z'");
        string caseDirName = $"{timestampPrefix}_{caseId}";
        string hostId = HostIdentityProvider.GetOrCreateHostId(paths.HostIdentityPath);
        string hostname = Redactor.ResolveHostname(config);
        (string osDisplay, string osBuild) = GetOsMetadata();
        string elevation = GetElevationLabel();

        var fileInspector = new FileMetadataInspector(config);

        var procCollector = new ProcessCollector();
        var svcCollector = new ServiceCollector();
        var taskCollector = new ScheduledTaskCollector();
        var regCollector = new RegistryPersistenceCollector();

        CaseSectionResult<ProcessRecord> processes = procCollector.Collect(config, fileInspector, token);
        CaseSectionResult<ServiceRecord> services = svcCollector.Collect(config, fileInspector, token);
        CaseSectionResult<ScheduledTaskRecord> tasks = taskCollector.Collect(config, fileInspector, token);
        CaseSectionResult<RegistryPersistenceRecord> registry = regCollector.Collect(config, fileInspector, token);

        totalSw.Stop();
        DateTime finishedUtc = DateTime.UtcNow;

        string overallStatus = CollectionStatuses.Combine([
            processes.Status,
            services.Status,
            tasks.Status,
            registry.Status
        ]);

        var modules = new List<CollectionModuleSummary>
        {
            new()
            {
                Name = "processes",
                CollectionStatus = processes.Status,
                RecordCount = processes.Records.Count,
                DroppedRecords = processes.DroppedRecords,
                DurationMs = processes.DurationMs,
                Errors = [.. processes.Errors]
            },
            new()
            {
                Name = "services",
                CollectionStatus = services.Status,
                RecordCount = services.Records.Count,
                DroppedRecords = services.DroppedRecords,
                DurationMs = services.DurationMs,
                Errors = [.. services.Errors]
            },
            new()
            {
                Name = "scheduled_tasks",
                CollectionStatus = tasks.Status,
                RecordCount = tasks.Records.Count,
                DroppedRecords = tasks.DroppedRecords,
                DurationMs = tasks.DurationMs,
                Errors = [.. tasks.Errors]
            },
            new()
            {
                Name = "registry_persistence",
                CollectionStatus = registry.Status,
                RecordCount = registry.Records.Count,
                DroppedRecords = registry.DroppedRecords,
                DurationMs = registry.DurationMs,
                Errors = [.. registry.Errors]
            }
        };

        var allErrors = new List<string>();
        allErrors.AddRange(processes.Errors.Select(e => $"[processes] {e}"));
        allErrors.AddRange(services.Errors.Select(e => $"[services] {e}"));
        allErrors.AddRange(tasks.Errors.Select(e => $"[scheduled_tasks] {e}"));
        allErrors.AddRange(registry.Errors.Select(e => $"[registry_persistence] {e}"));

        int totalDropped = processes.DroppedRecords + services.DroppedRecords + tasks.DroppedRecords + registry.DroppedRecords;

        var metadata = new CollectionMetadata
        {
            StartedAtUtc = startedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            FinishedAtUtc = finishedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            DurationMs = totalSw.ElapsedMilliseconds,
            CollectorVersion = AiHidsConstants.CollectorVersion,
            OsBuild = osBuild,
            Elevation = elevation,
            Modules = modules,
            Errors = allErrors,
            DroppedRecords = totalDropped,
            RedactionRulesVersion = AiHidsConstants.RedactionRulesVersion,
            LimitsApplied = new CollectionLimitsApplied
            {
                MaxRecordsPerSection = config.MaxRecordsPerSection,
                MaxHashFileMb = config.MaxHashFileMb,
                PerFileHashTimeoutMs = config.PerFileHashTimeoutMs,
                MaxCollectionMinutes = config.MaxCollectionMinutes,
                MaxCaseMb = config.MaxCaseMb,
                CollectCommandLine = config.CollectCommandLine,
                CollectUserHives = config.CollectUserHives,
                HashFiles = config.HashFiles,
                VerifySignatures = config.VerifySignatures,
                AllowNetworkPaths = config.AllowNetworkPaths
            }
        };

        return new CaseDocument
        {
            Format = AiHidsConstants.CaseFormat,
            SchemaVersion = AiHidsConstants.CaseSchemaVersion,
            CaseId = caseId,
            CaseDirName = caseDirName,
            CollectedAtUtc = startedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            HostId = hostId,
            Hostname = hostname,
            Os = osDisplay,
            CollectorVersion = AiHidsConstants.CollectorVersion,
            CollectionStatus = overallStatus,
            Processes = processes,
            Services = services,
            ScheduledTasks = tasks,
            RegistryPersistence = registry,
            Collection = metadata
        };
    }

    private static (string OsDisplay, string OsBuild) GetOsMetadata()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\CIMV2", "SELECT Caption, Version, BuildNumber, OSArchitecture FROM Win32_OperatingSystem");
            foreach (ManagementBaseObject obj in searcher.Get())
            {
                using (obj)
                {
                    string caption = obj["Caption"] as string ?? "Windows";
                    string version = obj["Version"] as string ?? Environment.OSVersion.Version.ToString();
                    string build = obj["BuildNumber"] as string ?? Environment.OSVersion.Version.Build.ToString();
                    string arch = obj["OSArchitecture"] as string ?? (Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit");
                    return ($"{caption} ({version}, {arch})", build);
                }
            }
        }
        catch
        {
            // Fall back to Environment.OSVersion below.
        }

        return (Environment.OSVersion.VersionString, Environment.OSVersion.Version.Build.ToString());
    }

    private static string GetElevationLabel()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true)
            {
                return "system";
            }

            if (identity.User?.IsWellKnown(WellKnownSidType.LocalServiceSid) == true)
            {
                return "local_service";
            }

            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator) ? "admin" : "non_admin";
        }
        catch
        {
            return "unknown";
        }
    }
}
