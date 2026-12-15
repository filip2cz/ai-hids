using System.Diagnostics;
using System.Management;
using AiHids.Core.Config;
using AiHids.Core.Models;
using AiHids.Core.Security;
using Microsoft.Win32;

namespace AiHids.Collectors;

public sealed class ServiceCollector
{
    public CaseSectionResult<ServiceRecord> Collect(
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken)
    {
        var sw = Stopwatch.StartNew();
        var result = new CaseSectionResult<ServiceRecord>();
        var records = new List<ServiceRecord>();
        bool anyPartial = false;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\CIMV2",
                "SELECT Name, DisplayName, State, StartMode, StartName, ProcessId, PathName, ServiceType, Description FROM Win32_Service");

            using ManagementObjectCollection objects = searcher.Get();
            foreach (ManagementBaseObject obj in objects)
            {
                if (deadlineToken.IsCancellationRequested)
                {
                    result.DroppedRecords++;
                    if (!result.Errors.Contains("service_collection_timeout"))
                    {
                        result.Errors.Add("service_collection_timeout");
                    }
                    anyPartial = true;
                    continue;
                }

                if (records.Count >= config.MaxRecordsPerSection)
                {
                    result.DroppedRecords++;
                    anyPartial = true;
                    continue;
                }

                try
                {
                    ServiceRecord rec = CollectSingleService(obj, config, fileInspector, deadlineToken, ref anyPartial);
                    records.Add(rec);
                }
                catch (Exception ex)
                {
                    anyPartial = true;
                    result.Errors.Add($"service_record_error: {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    obj.Dispose();
                }
            }

            if (result.DroppedRecords > 0 && records.Count >= config.MaxRecordsPerSection)
            {
                result.Errors.Add($"dropped_records_limit_max_{config.MaxRecordsPerSection}");
            }

            result.Records = records.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
            result.Status = records.Count == 0 && result.Errors.Count > 0
                ? CollectionStatuses.Failed
                : anyPartial || result.Errors.Count > 0
                    ? CollectionStatuses.Partial
                    : CollectionStatuses.Complete;
        }
        catch (Exception ex)
        {
            result.Status = records.Count > 0 ? CollectionStatuses.Partial : CollectionStatuses.Failed;
            result.Records = records;
            result.Errors.Add($"Win32_Service query failed: {ex.GetType().Name}: {ex.Message}");
        }

        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    private static ServiceRecord CollectSingleService(
        ManagementBaseObject obj,
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken,
        ref bool anyPartial)
    {
        string name = obj["Name"] as string ?? string.Empty;
        string? displayName = obj["DisplayName"] as string;
        string? state = obj["State"] as string;
        string? startMode = obj["StartMode"] as string;
        string? rawStartName = obj["StartName"] as string;
        int? processId = obj["ProcessId"] is null ? null : Convert.ToInt32(obj["ProcessId"]);
        string? rawPathName = obj["PathName"] as string;
        string? serviceType = obj["ServiceType"] as string;
        string? description = obj["Description"] as string;

        var redactedFields = new List<string>();
        bool recordPartial = false;

        string? startName = rawStartName;
        if (rawStartName is not null)
        {
            RedactionResult userRed = Redactor.RedactUsername(rawStartName, config.RedactUsernames);
            startName = userRed.Value;
            if (userRed.WasRedacted)
            {
                redactedFields.Add("start_name");
            }
        }

        string? pathName = null;
        if (rawPathName is not null)
        {
            RedactionResult pathRed = Redactor.RedactCommandText(rawPathName, config.RedactUsernames);
            pathName = pathRed.Value;
            if (pathRed.WasRedacted)
            {
                redactedFields.Add("path_name");
            }
        }

        (string? rawExe, _) = CommandLineParser.SplitExecutableAndArguments(rawPathName);
        string? normalizedExe = CommandLineParser.NormalizeWindowsPath(rawExe);
        string? displayExe = normalizedExe;
        if (config.RedactUsernames && displayExe is not null)
        {
            RedactionResult exeRed = Redactor.RedactCommandText(displayExe, redactUsernames: true);
            if (exeRed.WasRedacted)
            {
                displayExe = exeRed.Value;
                redactedFields.Add("executable_path");
            }
        }

        (bool? delayedAutoStart, string? serviceDll) = ReadServiceRegistryDetails(name);
        string? targetToInspect = !string.IsNullOrWhiteSpace(normalizedExe) ? normalizedExe : null;

        string? sha256 = null;
        SignatureInfo? sig = null;
        if (targetToInspect is not null)
        {
            FileInspectionResult inspection = fileInspector.Inspect(targetToInspect, deadlineToken);
            sha256 = inspection.Sha256;
            sig = inspection.Signature;
            if (!string.IsNullOrEmpty(inspection.SkipOrErrorReason))
            {
                recordPartial = true;
            }
        }

        if (recordPartial)
        {
            anyPartial = true;
        }

        return new ServiceRecord
        {
            Name = name,
            DisplayName = displayName,
            State = state,
            StartMode = startMode,
            StartName = startName,
            ProcessId = processId,
            PathName = pathName,
            ExecutablePath = displayExe,
            ServiceType = serviceType,
            Description = description,
            DelayedAutoStart = delayedAutoStart,
            RegistryServiceDll = serviceDll,
            Sha256 = sha256,
            Signature = sig,
            RedactedFields = redactedFields.Distinct(StringComparer.Ordinal).ToList(),
            CollectionStatus = recordPartial ? CollectionStatuses.Partial : CollectionStatuses.Complete
        };
    }

    private static (bool? DelayedAutoStart, string? ServiceDll) ReadServiceRegistryDetails(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return (null, null);
        }

        try
        {
            using RegistryKey? svcKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: false);
            if (svcKey is null)
            {
                return (null, null);
            }

            bool? delayed = svcKey.GetValue("DelayedAutoStart") is int d ? d != 0 : null;
            string? serviceDll = null;
            using RegistryKey? paramsKey = svcKey.OpenSubKey("Parameters", writable: false);
            if (paramsKey?.GetValue("ServiceDll") is string dllVal && !string.IsNullOrWhiteSpace(dllVal))
            {
                serviceDll = CommandLineParser.NormalizeWindowsPath(dllVal) ?? dllVal;
            }

            return (delayed, serviceDll);
        }
        catch
        {
            return (null, null);
        }
    }
}
