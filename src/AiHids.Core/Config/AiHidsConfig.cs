using System.Text.Json.Serialization;

namespace AiHids.Core.Config;

public sealed class AiHidsConfig
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = AiHidsConstants.ConfigSchemaVersion;

    [JsonPropertyName("interval_minutes")]
    public int IntervalMinutes { get; set; } = 30;

    [JsonPropertyName("collect_on_startup")]
    public bool CollectOnStartup { get; set; } = true;

    [JsonPropertyName("collect_command_line")]
    public bool CollectCommandLine { get; set; } = true;

    [JsonPropertyName("collect_user_hives")]
    public bool CollectUserHives { get; set; } = false;

    [JsonPropertyName("user_hive_sids")]
    public List<string> UserHiveSids { get; set; } = [];

    [JsonPropertyName("registry_allowlist_version")]
    public int RegistryAllowlistVersion { get; set; } = AiHidsConstants.RegistryAllowlistVersion;

    [JsonPropertyName("extra_registry_allowlist")]
    public List<RegistryAllowlistRule> ExtraRegistryAllowlist { get; set; } = [];

    [JsonPropertyName("hash_files")]
    public bool HashFiles { get; set; } = true;

    [JsonPropertyName("verify_signatures")]
    public bool VerifySignatures { get; set; } = true;

    [JsonPropertyName("allow_network_paths")]
    public bool AllowNetworkPaths { get; set; } = false;

    [JsonPropertyName("max_hash_file_mb")]
    public int MaxHashFileMb { get; set; } = 256;

    [JsonPropertyName("per_file_hash_timeout_ms")]
    public int PerFileHashTimeoutMs { get; set; } = 2000;

    [JsonPropertyName("max_collection_minutes")]
    public int MaxCollectionMinutes { get; set; } = 5;

    [JsonPropertyName("max_records_per_section")]
    public int MaxRecordsPerSection { get; set; } = 5000;

    [JsonPropertyName("max_case_mb")]
    public int MaxCaseMb { get; set; } = 100;

    [JsonPropertyName("retention_days")]
    public int RetentionDays { get; set; } = 14;

    [JsonPropertyName("redact_hostname")]
    public bool RedactHostname { get; set; } = true;

    [JsonPropertyName("hostname_label")]
    public string? HostnameLabel { get; set; }

    [JsonPropertyName("redact_usernames")]
    public bool RedactUsernames { get; set; } = false;

    [JsonPropertyName("analysis")]
    public AnalysisConfig Analysis { get; set; } = new();
}

public sealed class AnalysisConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = false;

    [JsonPropertyName("client")]
    public string Client { get; set; } = "codex-cli";

    [JsonPropertyName("upload_consent")]
    public bool UploadConsent { get; set; } = false;

    [JsonPropertyName("upload_consent_at_utc")]
    public string? UploadConsentAtUtc { get; set; }

    [JsonPropertyName("upload_consent_by")]
    public string? UploadConsentBy { get; set; }

    [JsonPropertyName("sandbox")]
    public string Sandbox { get; set; } = "read-only";

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("timeout_seconds")]
    public int TimeoutSeconds { get; set; } = 300;

    [JsonPropertyName("max_payload_kb")]
    public int MaxPayloadKb { get; set; } = 512;

    [JsonPropertyName("compare_previous")]
    public bool ComparePrevious { get; set; } = false;

    [JsonPropertyName("ephemeral_sessions")]
    public bool EphemeralSessions { get; set; } = true;

    [JsonPropertyName("interval_minutes")]
    public int IntervalMinutes { get; set; } = 10;
}

public sealed class RegistryAllowlistRule
{
    [JsonPropertyName("hive")]
    public string Hive { get; set; } = "HKLM";

    [JsonPropertyName("key_path")]
    public string KeyPath { get; set; } = string.Empty;

    [JsonPropertyName("allowed_values")]
    public List<string> AllowedValues { get; set; } = [];

    [JsonPropertyName("include_32bit_view")]
    public bool Include32BitView { get; set; } = true;

    [JsonPropertyName("require_value_name")]
    public string? RequireValueName { get; set; }

    [JsonPropertyName("enumerate_subkeys")]
    public bool EnumerateSubkeys { get; set; } = false;
}
