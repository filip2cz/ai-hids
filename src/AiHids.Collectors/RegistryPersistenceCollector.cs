using System.Diagnostics;
using System.Security.Cryptography;
using AiHids.Core.Config;
using AiHids.Core.Models;
using AiHids.Core.Security;
using Microsoft.Win32;

namespace AiHids.Collectors;

public sealed class RegistryPersistenceCollector
{
    private const int MaxStringChars = 4096;

    private static readonly string[] WinlogonAllowedValues = ["Shell", "Userinit", "Notify"];
    private static readonly string[] ServiceConfigAllowedValues = ["Start", "Type", "ErrorControl", "ImagePath", "ObjectName"];

    public CaseSectionResult<RegistryPersistenceRecord> Collect(
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken)
    {
        var sw = Stopwatch.StartNew();
        var result = new CaseSectionResult<RegistryPersistenceRecord>();
        var records = new List<RegistryPersistenceRecord>();
        bool anyPartial = false;

        try
        {
            // 1. HKLM Run & RunOnce (64-bit and 32-bit views)
            CollectKeyValues(
                RegistryHive.LocalMachine, "HKLM", RegistryView.Registry64, "64bit",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                allowedValues: null, config, fileInspector, deadlineToken, records, result, ref anyPartial);

            CollectKeyValues(
                RegistryHive.LocalMachine, "HKLM", RegistryView.Registry32, "32bit",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                allowedValues: null, config, fileInspector, deadlineToken, records, result, ref anyPartial);

            CollectKeyValues(
                RegistryHive.LocalMachine, "HKLM", RegistryView.Registry64, "64bit",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                allowedValues: null, config, fileInspector, deadlineToken, records, result, ref anyPartial);

            CollectKeyValues(
                RegistryHive.LocalMachine, "HKLM", RegistryView.Registry32, "32bit",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                allowedValues: null, config, fileInspector, deadlineToken, records, result, ref anyPartial);

            // 2. HKCU / HKU Run & RunOnce
            CollectKeyValues(
                RegistryHive.CurrentUser, "HKCU", RegistryView.Default, "default",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                allowedValues: null, config, fileInspector, deadlineToken, records, result, ref anyPartial);

            CollectKeyValues(
                RegistryHive.CurrentUser, "HKCU", RegistryView.Default, "default",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                allowedValues: null, config, fileInspector, deadlineToken, records, result, ref anyPartial);

            if (config.CollectUserHives && config.UserHiveSids.Count > 0)
            {
                foreach (string sid in config.UserHiveSids)
                {
                    CollectKeyValues(
                        RegistryHive.Users, $"HKU\\{sid}", RegistryView.Default, "default",
                        $@"{sid}\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                        allowedValues: null, config, fileInspector, deadlineToken, records, result, ref anyPartial,
                        overrideKeyPathForDisplay: @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");

                    CollectKeyValues(
                        RegistryHive.Users, $"HKU\\{sid}", RegistryView.Default, "default",
                        $@"{sid}\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                        allowedValues: null, config, fileInspector, deadlineToken, records, result, ref anyPartial,
                        overrideKeyPathForDisplay: @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce");
                }
            }

            // 3. Winlogon (ONLY Shell, Userinit, Notify)
            CollectKeyValues(
                RegistryHive.LocalMachine, "HKLM", RegistryView.Registry64, "64bit",
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon",
                allowedValues: WinlogonAllowedValues, config, fileInspector, deadlineToken, records, result, ref anyPartial);

            CollectKeyValues(
                RegistryHive.LocalMachine, "HKLM", RegistryView.Registry32, "32bit",
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon",
                allowedValues: WinlogonAllowedValues, config, fileInspector, deadlineToken, records, result, ref anyPartial);

            // 4. Image File Execution Options (ONLY subkeys that contain Debugger)
            CollectIfeoDebuggers(RegistryView.Registry64, "64bit", config, fileInspector, deadlineToken, records, result, ref anyPartial);
            CollectIfeoDebuggers(RegistryView.Registry32, "32bit", config, fileInspector, deadlineToken, records, result, ref anyPartial);

            // 5. Services configuration fields from HKLM\SYSTEM\CurrentControlSet\Services (strict field allowlist)
            CollectServiceRegistryConfiguration(config, fileInspector, deadlineToken, records, result, ref anyPartial);

            // 6. Administrator-configured extra allowlist rules (already validated against sensitive areas)
            foreach (RegistryAllowlistRule rule in config.ExtraRegistryAllowlist)
            {
                RegistryHive hive = string.Equals(rule.Hive, "HKCU", StringComparison.OrdinalIgnoreCase)
                    ? RegistryHive.CurrentUser
                    : RegistryHive.LocalMachine;
                string hiveName = hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM";
                string[]? allowed = rule.AllowedValues.Count > 0 ? rule.AllowedValues.ToArray() : null;

                if (hive == RegistryHive.CurrentUser)
                {
                    CollectAllowlistRule(hive, hiveName, RegistryView.Default, "default", rule, allowed, config, fileInspector, deadlineToken, records, result, ref anyPartial);
                }
                else
                {
                    CollectAllowlistRule(hive, hiveName, RegistryView.Registry64, "64bit", rule, allowed, config, fileInspector, deadlineToken, records, result, ref anyPartial);
                    if (rule.Include32BitView)
                    {
                        CollectAllowlistRule(hive, hiveName, RegistryView.Registry32, "32bit", rule, allowed, config, fileInspector, deadlineToken, records, result, ref anyPartial);
                    }
                }
            }

            if (result.DroppedRecords > 0 && records.Count >= config.MaxRecordsPerSection)
            {
                result.Errors.Add($"dropped_records_limit_max_{config.MaxRecordsPerSection}");
            }

            result.Records = records;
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
            result.Errors.Add($"Registry persistence collection failed: {ex.GetType().Name}: {ex.Message}");
        }

        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    private static void CollectAllowlistRule(
        RegistryHive hive,
        string hiveName,
        RegistryView view,
        string viewLabel,
        RegistryAllowlistRule rule,
        string[]? allowedValues,
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken,
        List<RegistryPersistenceRecord> records,
        CaseSectionResult<RegistryPersistenceRecord> result,
        ref bool anyPartial)
    {
        if (!rule.EnumerateSubkeys)
        {
            CollectKeyValues(hive, hiveName, view, viewLabel, rule.KeyPath, allowedValues, config, fileInspector, deadlineToken, records, result, ref anyPartial);
            return;
        }

        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? parent = baseKey.OpenSubKey(rule.KeyPath, writable: false);
            if (parent is null) return;

            foreach (string subName in parent.GetSubKeyNames())
            {
                if (deadlineToken.IsCancellationRequested || records.Count >= config.MaxRecordsPerSection)
                {
                    result.DroppedRecords++;
                    anyPartial = true;
                    continue;
                }

                string fullSubPath = $@"{rule.KeyPath}\{subName}";
                if (!string.IsNullOrWhiteSpace(rule.RequireValueName))
                {
                    using RegistryKey? sub = parent.OpenSubKey(subName, writable: false);
                    if (sub?.GetValue(rule.RequireValueName) is null)
                    {
                        continue;
                    }
                }

                CollectKeyValues(hive, hiveName, view, viewLabel, fullSubPath, allowedValues, config, fileInspector, deadlineToken, records, result, ref anyPartial);
            }
        }
        catch (Exception ex)
        {
            anyPartial = true;
            result.Errors.Add($"registry_rule_error '{hiveName}\\{rule.KeyPath}': {ex.GetType().Name}");
        }
    }

    private static void CollectIfeoDebuggers(
        RegistryView view,
        string viewLabel,
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken,
        List<RegistryPersistenceRecord> records,
        CaseSectionResult<RegistryPersistenceRecord> result,
        ref bool anyPartial)
    {
        const string ifeoPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using RegistryKey? ifeo = baseKey.OpenSubKey(ifeoPath, writable: false);
            if (ifeo is null) return;

            foreach (string subName in ifeo.GetSubKeyNames())
            {
                if (deadlineToken.IsCancellationRequested || records.Count >= config.MaxRecordsPerSection)
                {
                    result.DroppedRecords++;
                    anyPartial = true;
                    continue;
                }

                try
                {
                    using RegistryKey? sub = ifeo.OpenSubKey(subName, writable: false);
                    if (sub is null) continue;
                    if (sub.GetValue("Debugger") is null) continue;

                    records.Add(ReadRegistryValueRecord(
                        "HKLM", viewLabel, $@"{ifeoPath}\{subName}", sub, "Debugger", config, fileInspector, deadlineToken, ref anyPartial));
                }
                catch (Exception ex)
                {
                    anyPartial = true;
                    result.Errors.Add($"ifeo_read_error '{subName}': {ex.GetType().Name}");
                }
            }
        }
        catch (Exception ex)
        {
            anyPartial = true;
            result.Errors.Add($"ifeo_enum_error ({viewLabel}): {ex.GetType().Name}");
        }
    }

    private static void CollectServiceRegistryConfiguration(
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken,
        List<RegistryPersistenceRecord> records,
        CaseSectionResult<RegistryPersistenceRecord> result,
        ref bool anyPartial)
    {
        const string servicesRoot = @"SYSTEM\CurrentControlSet\Services";
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? servicesKey = baseKey.OpenSubKey(servicesRoot, writable: false);
            if (servicesKey is null) return;

            foreach (string svcName in servicesKey.GetSubKeyNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (deadlineToken.IsCancellationRequested || records.Count >= config.MaxRecordsPerSection)
                {
                    result.DroppedRecords++;
                    anyPartial = true;
                    continue;
                }

                try
                {
                    using RegistryKey? svcKey = servicesKey.OpenSubKey(svcName, writable: false);
                    if (svcKey is null) continue;

                    string svcKeyPath = $@"{servicesRoot}\{svcName}";
                    foreach (string valueName in ServiceConfigAllowedValues)
                    {
                        if (svcKey.GetValue(valueName) is null) continue;
                        if (records.Count >= config.MaxRecordsPerSection)
                        {
                            result.DroppedRecords++;
                            anyPartial = true;
                            break;
                        }

                        records.Add(ReadRegistryValueRecord(
                            "HKLM", "64bit", svcKeyPath, svcKey, valueName, config, fileInspector, deadlineToken, ref anyPartial));
                    }

                    using RegistryKey? paramsKey = svcKey.OpenSubKey("Parameters", writable: false);
                    if (paramsKey is not null && paramsKey.GetValue("ServiceDll") is not null)
                    {
                        if (records.Count >= config.MaxRecordsPerSection)
                        {
                            result.DroppedRecords++;
                            anyPartial = true;
                        }
                        else
                        {
                            records.Add(ReadRegistryValueRecord(
                                "HKLM", "64bit", $@"{svcKeyPath}\Parameters", paramsKey, "ServiceDll", config, fileInspector, deadlineToken, ref anyPartial));
                        }
                    }
                }
                catch (Exception ex)
                {
                    anyPartial = true;
                    result.Errors.Add($"service_reg_error '{svcName}': {ex.GetType().Name}");
                }
            }
        }
        catch (Exception ex)
        {
            anyPartial = true;
            result.Errors.Add($"services_reg_enum_error: {ex.GetType().Name}");
        }
    }

    private static void CollectKeyValues(
        RegistryHive hive,
        string hiveName,
        RegistryView view,
        string viewLabel,
        string keyPath,
        string[]? allowedValues,
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken,
        List<RegistryPersistenceRecord> records,
        CaseSectionResult<RegistryPersistenceRecord> result,
        ref bool anyPartial,
        string? overrideKeyPathForDisplay = null)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? key = baseKey.OpenSubKey(keyPath, writable: false);
            if (key is null)
            {
                return;
            }

            string displayKeyPath = overrideKeyPathForDisplay ?? keyPath;
            IEnumerable<string> valueNames = allowedValues is not null
                ? allowedValues.Where(v => key.GetValue(v) is not null)
                : key.GetValueNames();

            foreach (string valueName in valueNames)
            {
                if (deadlineToken.IsCancellationRequested || records.Count >= config.MaxRecordsPerSection)
                {
                    result.DroppedRecords++;
                    anyPartial = true;
                    continue;
                }

                try
                {
                    records.Add(ReadRegistryValueRecord(
                        hiveName, viewLabel, displayKeyPath, key, valueName, config, fileInspector, deadlineToken, ref anyPartial));
                }
                catch (Exception ex)
                {
                    anyPartial = true;
                    result.Errors.Add($"registry_value_error '{hiveName}\\{displayKeyPath}\\{valueName}': {ex.GetType().Name}");
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            anyPartial = true;
            result.Errors.Add($"registry_access_denied '{hiveName}\\{keyPath}' ({viewLabel})");
        }
        catch (Exception ex)
        {
            anyPartial = true;
            result.Errors.Add($"registry_open_error '{hiveName}\\{keyPath}' ({viewLabel}): {ex.GetType().Name}");
        }
    }

    public static RegistryPersistenceRecord ReadRegistryValueRecord(
        string hiveName,
        string viewLabel,
        string keyPath,
        RegistryKey key,
        string valueName,
        AiHidsConfig config,
        FileMetadataInspector? fileInspector,
        CancellationToken deadlineToken,
        ref bool anyPartial)
    {
        RegistryValueKind kind = key.GetValueKind(valueName);
        object? rawVal = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        var redactedFields = new List<string>();
        bool recordPartial = false;

        string? valueText = null;
        bool truncated = false;
        int? binaryLength = null;
        string? binarySha256 = null;
        string? associatedFilePath = null;
        string? associatedFileSha256 = null;
        SignatureInfo? associatedFileSig = null;

        if (kind == RegistryValueKind.Binary && rawVal is byte[] bytes)
        {
            // Never dump arbitrary binary registry data; record only byte length and SHA-256.
            binaryLength = bytes.Length;
            binarySha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            valueText = $"<binary length={bytes.Length} sha256={binarySha256}>";
        }
        else if (rawVal is string[] multiSz)
        {
            string joined = string.Join("\n", multiSz);
            truncated = joined.Length > MaxStringChars;
            RedactionResult red = Redactor.RedactRegistryValue(joined, config.RedactUsernames, MaxStringChars);
            valueText = red.Value;
            if (red.WasRedacted) redactedFields.Add("value");
        }
        else if (rawVal is not null)
        {
            string rawString = Convert.ToString(rawVal) ?? string.Empty;
            truncated = rawString.Length > MaxStringChars;

            bool isPathOrCommand = kind is RegistryValueKind.String or RegistryValueKind.ExpandString;
            RedactionResult red = Redactor.RedactRegistryValue(rawString, config.RedactUsernames, MaxStringChars, applyCommandRules: isPathOrCommand);
            valueText = red.Value;
            if (red.WasRedacted) redactedFields.Add("value");

            if (isPathOrCommand && LooksLikeExecutableOrPath(valueName, rawString))
            {
                (string? exeCandidate, _) = CommandLineParser.SplitExecutableAndArguments(rawString);
                string? normalized = CommandLineParser.NormalizeWindowsPath(exeCandidate);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    associatedFilePath = normalized;
                    if (config.RedactUsernames)
                    {
                        RedactionResult fpRed = Redactor.RedactCommandText(associatedFilePath, redactUsernames: true);
                        if (fpRed.WasRedacted)
                        {
                            associatedFilePath = fpRed.Value;
                            redactedFields.Add("associated_file_path");
                        }
                    }

                    if (fileInspector is not null)
                    {
                        FileInspectionResult insp = fileInspector.Inspect(normalized, deadlineToken);
                        associatedFileSha256 = insp.Sha256;
                        associatedFileSig = insp.Signature;
                        if (!string.IsNullOrEmpty(insp.SkipOrErrorReason))
                        {
                            recordPartial = true;
                        }
                    }
                }
            }
        }

        if (recordPartial)
        {
            anyPartial = true;
        }

        return new RegistryPersistenceRecord
        {
            Hive = hiveName,
            View = viewLabel,
            KeyPath = keyPath,
            ValueName = string.IsNullOrEmpty(valueName) ? "(Default)" : valueName,
            ValueType = kind.ToString(),
            Value = valueText,
            Truncated = truncated,
            BinaryLength = binaryLength,
            BinarySha256 = binarySha256,
            AssociatedFilePath = associatedFilePath,
            AssociatedFileSha256 = associatedFileSha256,
            AssociatedFileSignature = associatedFileSig,
            RedactedFields = redactedFields.Distinct(StringComparer.Ordinal).ToList(),
            CollectionStatus = recordPartial ? CollectionStatuses.Partial : CollectionStatuses.Complete
        };
    }

    private static bool LooksLikeExecutableOrPath(string valueName, string rawValue)
    {
        if (valueName is "Start" or "Type" or "ErrorControl" or "ObjectName")
        {
            return false;
        }

        if (rawValue.Contains('\\') || rawValue.Contains('/') ||
            rawValue.Contains(".exe", StringComparison.OrdinalIgnoreCase) ||
            rawValue.Contains(".dll", StringComparison.OrdinalIgnoreCase) ||
            rawValue.Contains(".sys", StringComparison.OrdinalIgnoreCase) ||
            rawValue.Contains(".ps1", StringComparison.OrdinalIgnoreCase) ||
            rawValue.Contains(".bat", StringComparison.OrdinalIgnoreCase) ||
            rawValue.Contains(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }
}
