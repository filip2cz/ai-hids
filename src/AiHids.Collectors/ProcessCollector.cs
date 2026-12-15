using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using AiHids.Core.Config;
using AiHids.Core.Models;
using AiHids.Core.Security;

namespace AiHids.Collectors;

public sealed class ProcessCollector
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenUser = 1;

    private readonly ConcurrentDictionary<string, string> _sidCache = new(StringComparer.Ordinal);

    public CaseSectionResult<ProcessRecord> Collect(
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken)
    {
        var sw = Stopwatch.StartNew();
        var result = new CaseSectionResult<ProcessRecord>();
        var records = new List<ProcessRecord>();
        bool anyPartial = false;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\CIMV2",
                "SELECT ProcessId, ParentProcessId, Name, ExecutablePath, CommandLine, CreationDate, SessionId FROM Win32_Process");

            using ManagementObjectCollection objects = searcher.Get();
            foreach (ManagementBaseObject obj in objects)
            {
                if (deadlineToken.IsCancellationRequested)
                {
                    result.DroppedRecords++;
                    if (!result.Errors.Contains("process_collection_timeout"))
                    {
                        result.Errors.Add("process_collection_timeout");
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
                    ProcessRecord record = CollectSingleProcess(obj, config, fileInspector, deadlineToken, ref anyPartial);
                    records.Add(record);
                }
                catch (Exception ex)
                {
                    anyPartial = true;
                    result.Errors.Add($"process_record_error: {ex.GetType().Name}: {ex.Message}");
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

            result.Records = records.OrderBy(r => r.Pid).ToList();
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
            result.Errors.Add($"Win32_Process query failed: {ex.GetType().Name}: {ex.Message}");
        }

        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    private ProcessRecord CollectSingleProcess(
        ManagementBaseObject obj,
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken,
        ref bool anyPartial)
    {
        int pid = Convert.ToInt32(obj["ProcessId"] ?? 0);
        int? parentPid = obj["ParentProcessId"] is null ? null : Convert.ToInt32(obj["ParentProcessId"]);
        int? sessionId = obj["SessionId"] is null ? null : Convert.ToInt32(obj["SessionId"]);
        string? name = obj["Name"] as string;
        string? exePath = obj["ExecutablePath"] as string;
        string? rawCmd = obj["CommandLine"] as string;
        string? startedAt = ParseWmiDateUtc(obj["CreationDate"] as string);

        var redactedFields = new List<string>();
        bool recordPartial = false;

        string? cmdLine = null;
        if (config.CollectCommandLine && rawCmd is not null)
        {
            RedactionResult cmdRedacted = Redactor.RedactCommandText(rawCmd, config.RedactUsernames);
            cmdLine = cmdRedacted.Value;
            if (cmdRedacted.WasRedacted)
            {
                redactedFields.Add("command_line");
            }
        }

        string? rawUser = TryGetProcessOwner(pid);
        string? user = null;
        if (rawUser is not null)
        {
            RedactionResult userRedacted = Redactor.RedactUsername(rawUser, config.RedactUsernames);
            user = userRedacted.Value;
            if (userRedacted.WasRedacted)
            {
                redactedFields.Add("user");
            }
        }
        else if (pid > 4)
        {
            // Protected/system processes may deny token read when running without SYSTEM/SeDebugPrivilege.
            recordPartial = true;
        }

        string? inspectedImagePath = exePath;
        if (config.RedactUsernames && inspectedImagePath is not null)
        {
            RedactionResult pathRedacted = Redactor.RedactCommandText(inspectedImagePath, redactUsernames: true);
            if (pathRedacted.WasRedacted)
            {
                inspectedImagePath = pathRedacted.Value;
                redactedFields.Add("image_path");
            }
        }

        string? sha256 = null;
        SignatureInfo? signature = null;
        long? fileSize = null;
        string? fileModifiedUtc = null;

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            FileInspectionResult fileMeta = fileInspector.Inspect(exePath, deadlineToken);
            sha256 = fileMeta.Sha256;
            signature = fileMeta.Signature;
            fileSize = fileMeta.FileSize;
            fileModifiedUtc = fileMeta.FileModifiedAtUtc;
            if (!string.IsNullOrEmpty(fileMeta.SkipOrErrorReason))
            {
                recordPartial = true;
            }
        }
        else if (pid > 4)
        {
            recordPartial = true;
        }

        if (recordPartial)
        {
            anyPartial = true;
        }

        return new ProcessRecord
        {
            Pid = pid,
            ParentPid = parentPid,
            Name = name,
            ImagePath = inspectedImagePath,
            CommandLine = cmdLine,
            StartedAtUtc = startedAt,
            User = user,
            SessionId = sessionId,
            Sha256 = sha256,
            Signature = signature,
            FileSize = fileSize,
            FileModifiedAtUtc = fileModifiedUtc,
            RedactedFields = redactedFields.Distinct(StringComparer.Ordinal).ToList(),
            CollectionStatus = recordPartial ? CollectionStatuses.Partial : CollectionStatuses.Complete
        };
    }

    private string? TryGetProcessOwner(int pid)
    {
        if (pid <= 4)
        {
            return null;
        }

        IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (hProcess == IntPtr.Zero)
        {
            return null;
        }

        IntPtr hToken = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(hProcess, TOKEN_QUERY, out hToken) || hToken == IntPtr.Zero)
            {
                return null;
            }

            uint needed = 0;
            GetTokenInformation(hToken, TokenUser, IntPtr.Zero, 0, out needed);
            if (needed == 0)
            {
                return null;
            }

            buffer = Marshal.AllocHGlobal((int)needed);
            if (!GetTokenInformation(hToken, TokenUser, buffer, needed, out _))
            {
                return null;
            }

            TOKEN_USER tokenUser = Marshal.PtrToStructure<TOKEN_USER>(buffer);
            if (tokenUser.User.Sid == IntPtr.Zero)
            {
                return null;
            }

            var sid = new SecurityIdentifier(tokenUser.User.Sid);
            string sidKey = sid.Value;
            if (_sidCache.TryGetValue(sidKey, out string? cachedAccount))
            {
                return cachedAccount;
            }

            string resolved;
            try
            {
                resolved = sid.Translate(typeof(NTAccount)).Value;
            }
            catch
            {
                resolved = sidKey;
            }

            _sidCache.TryAdd(sidKey, resolved);
            return resolved;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (hToken != IntPtr.Zero) CloseHandle(hToken);
            CloseHandle(hProcess);
        }
    }

    private static string? ParseWmiDateUtc(string? dmtf)
    {
        if (string.IsNullOrWhiteSpace(dmtf))
        {
            return null;
        }

        try
        {
            return ManagementDateTimeConverter.ToDateTime(dmtf).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr TokenHandle,
        int TokenInformationClass,
        IntPtr TokenInformation,
        uint TokenInformationLength,
        out uint ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_USER
    {
        public SID_AND_ATTRIBUTES User;
    }
}
