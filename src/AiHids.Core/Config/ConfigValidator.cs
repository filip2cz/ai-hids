using System.Text.RegularExpressions;

namespace AiHids.Core.Config;

public static partial class ConfigValidator
{
    private static readonly string[] BlockedRegistryPrefixes =
    [
        "SAM",
        "SECURITY",
        @"SYSTEM\CURRENTCONTROLSET\CONTROL\LSA",
        @"SYSTEM\CURRENTCONTROLSET\CONTROL\SECURITYPROVIDERS",
        @"SYSTEM\CURRENTCONTROLSET\CONTROL\SAM",
        @"SOFTWARE\MICROSOFT\CRYPTOGRAPHY",
        @"SOFTWARE\MICROSOFT\SYSTEMCERTIFICATES",
        @"SOFTWARE\POLICIES",
        @"SOFTWARE\MICROSOFT\WINDOWS\CURRENTVERSION\AUTHENTICATION"
    ];

    public static IReadOnlyList<string> Validate(AiHidsConfig? config)
    {
        var errors = new List<string>();
        if (config is null)
        {
            errors.Add("Configuration object is null.");
            return errors;
        }

        if (config.SchemaVersion != AiHidsConstants.ConfigSchemaVersion)
        {
            errors.Add($"Unsupported schema_version '{config.SchemaVersion}'. Expected {AiHidsConstants.ConfigSchemaVersion}.");
        }

        ValidateRange(config.IntervalMinutes, 15, 1440, "interval_minutes", errors);
        ValidateRange(config.RegistryAllowlistVersion, 1, 1, "registry_allowlist_version", errors);
        ValidateRange(config.MaxHashFileMb, 1, 2048, "max_hash_file_mb", errors);
        ValidateRange(config.PerFileHashTimeoutMs, 100, 30000, "per_file_hash_timeout_ms", errors);
        ValidateRange(config.MaxCollectionMinutes, 1, 60, "max_collection_minutes", errors);
        ValidateRange(config.MaxRecordsPerSection, 50, 50000, "max_records_per_section", errors);
        ValidateRange(config.MaxCaseMb, 1, 500, "max_case_mb", errors);
        ValidateRange(config.RetentionDays, 1, 365, "retention_days", errors);

        if (config.UserHiveSids is null)
        {
            errors.Add("user_hive_sids must not be null.");
        }
        else
        {
            foreach (string sid in config.UserHiveSids)
            {
                if (!SidRegex().IsMatch(sid))
                {
                    errors.Add($"Invalid SID in user_hive_sids: '{sid}'.");
                }
            }
        }

        if (config.ExtraRegistryAllowlist is null)
        {
            errors.Add("extra_registry_allowlist must not be null.");
        }
        else
        {
            foreach (RegistryAllowlistRule rule in config.ExtraRegistryAllowlist)
            {
                ValidateRegistryRule(rule, errors);
            }
        }

        if (config.Analysis is null)
        {
            errors.Add("analysis section is required.");
            return errors;
        }

        if (!string.Equals(config.Analysis.Client, "codex-cli", StringComparison.Ordinal))
        {
            errors.Add($"Unsupported analysis.client '{config.Analysis.Client}'. Only 'codex-cli' is supported.");
        }

        if (!string.Equals(config.Analysis.Sandbox, "read-only", StringComparison.Ordinal))
        {
            errors.Add($"Invalid analysis.sandbox '{config.Analysis.Sandbox}'. Only 'read-only' is permitted.");
        }

        if (config.Analysis.Enabled && !config.Analysis.UploadConsent)
        {
            errors.Add("analysis.enabled cannot be true while analysis.upload_consent is false.");
        }

        ValidateRange(config.Analysis.TimeoutSeconds, 30, 1800, "analysis.timeout_seconds", errors);
        ValidateRange(config.Analysis.MaxPayloadKb, 64, 4096, "analysis.max_payload_kb", errors);
        ValidateRange(config.Analysis.IntervalMinutes, 1, 1440, "analysis.interval_minutes", errors);

        if (!string.IsNullOrWhiteSpace(config.Analysis.Model) && !ModelRegex().IsMatch(config.Analysis.Model))
        {
            errors.Add("analysis.model contains disallowed characters.");
        }

        return errors;
    }

    private static void ValidateRegistryRule(RegistryAllowlistRule? rule, List<string> errors)
    {
        if (rule is null)
        {
            errors.Add("extra_registry_allowlist entry cannot be null.");
            return;
        }

        string hive = (rule.Hive ?? string.Empty).Trim().ToUpperInvariant();
        if (hive is not ("HKLM" or "HKCU"))
        {
            errors.Add($"Registry allowlist rule hive '{rule.Hive}' is invalid. Allowed: HKLM, HKCU.");
        }

        string path = (rule.KeyPath ?? string.Empty).Trim().TrimStart('\\');
        if (string.IsNullOrWhiteSpace(path))
        {
            errors.Add("Registry allowlist rule key_path cannot be empty.");
            return;
        }

        string upperPath = path.ToUpperInvariant();
        if (upperPath.Contains("..", StringComparison.Ordinal))
        {
            errors.Add($"Registry allowlist rule key_path '{rule.KeyPath}' contains invalid '..' segment.");
        }

        foreach (string blocked in BlockedRegistryPrefixes)
        {
            if (upperPath.Equals(blocked, StringComparison.Ordinal) ||
                upperPath.StartsWith(blocked + "\\", StringComparison.Ordinal))
            {
                errors.Add($"Registry allowlist rule key_path '{rule.KeyPath}' targets a forbidden sensitive registry area.");
            }
        }
    }

    private static void ValidateRange(int value, int min, int max, string name, List<string> errors)
    {
        if (value < min || value > max)
        {
            errors.Add($"{name} must be between {min} and {max} (actual: {value}).");
        }
    }

    [GeneratedRegex(@"^S-1-[0-9]+(-[0-9]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex SidRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9._:/-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ModelRegex();
}
