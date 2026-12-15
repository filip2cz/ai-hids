using System.Text.Json.Serialization;

namespace AiHids.Core.Models;

public static class CollectionStatuses
{
    public const string Complete = "complete";
    public const string Partial = "partial";
    public const string Failed = "failed";

    public static string Combine(IEnumerable<string> statuses)
    {
        bool anyComplete = false;
        bool anyPartial = false;
        bool anyFailed = false;

        foreach (string s in statuses)
        {
            if (s == Complete) anyComplete = true;
            else if (s == Partial) anyPartial = true;
            else if (s == Failed) anyFailed = true;
        }

        if (anyFailed && !anyComplete && !anyPartial) return Failed;
        if (anyPartial || (anyFailed && anyComplete)) return Partial;
        if (anyComplete) return Complete;
        return Failed;
    }
}

public sealed class SignatureInfo
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = "not_checked";

    [JsonPropertyName("signer")]
    public string? Signer { get; set; }

    [JsonPropertyName("timestamp")]
    public string? Timestamp { get; set; }

    [JsonPropertyName("thumbprint")]
    public string? Thumbprint { get; set; }
}

public sealed class ProcessRecord
{
    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("parent_pid")]
    public int? ParentPid { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("image_path")]
    public string? ImagePath { get; set; }

    [JsonPropertyName("command_line")]
    public string? CommandLine { get; set; }

    [JsonPropertyName("started_at_utc")]
    public string? StartedAtUtc { get; set; }

    [JsonPropertyName("user")]
    public string? User { get; set; }

    [JsonPropertyName("session_id")]
    public int? SessionId { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("signature")]
    public SignatureInfo? Signature { get; set; }

    [JsonPropertyName("file_size")]
    public long? FileSize { get; set; }

    [JsonPropertyName("file_modified_at_utc")]
    public string? FileModifiedAtUtc { get; set; }

    [JsonPropertyName("redacted_fields")]
    public List<string> RedactedFields { get; set; } = [];

    [JsonPropertyName("collection_status")]
    public string CollectionStatus { get; set; } = CollectionStatuses.Complete;
}

public sealed class ServiceRecord
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("start_mode")]
    public string? StartMode { get; set; }

    [JsonPropertyName("start_name")]
    public string? StartName { get; set; }

    [JsonPropertyName("process_id")]
    public int? ProcessId { get; set; }

    [JsonPropertyName("path_name")]
    public string? PathName { get; set; }

    [JsonPropertyName("executable_path")]
    public string? ExecutablePath { get; set; }

    [JsonPropertyName("service_type")]
    public string? ServiceType { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("delayed_auto_start")]
    public bool? DelayedAutoStart { get; set; }

    [JsonPropertyName("registry_service_dll")]
    public string? RegistryServiceDll { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("signature")]
    public SignatureInfo? Signature { get; set; }

    [JsonPropertyName("redacted_fields")]
    public List<string> RedactedFields { get; set; } = [];

    [JsonPropertyName("collection_status")]
    public string CollectionStatus { get; set; } = CollectionStatuses.Complete;
}

public sealed class TaskTriggerRecord
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [JsonPropertyName("start_boundary")]
    public string? StartBoundary { get; set; }

    [JsonPropertyName("repetition_interval")]
    public string? RepetitionInterval { get; set; }

    [JsonPropertyName("details")]
    public string? Details { get; set; }
}

public sealed class TaskActionRecord
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("program")]
    public string? Program { get; set; }

    [JsonPropertyName("arguments")]
    public string? Arguments { get; set; }

    [JsonPropertyName("working_directory")]
    public string? WorkingDirectory { get; set; }

    [JsonPropertyName("class_id")]
    public string? ClassId { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("signature")]
    public SignatureInfo? Signature { get; set; }

    [JsonPropertyName("redacted_fields")]
    public List<string> RedactedFields { get; set; } = [];
}

public sealed class ScheduledTaskRecord
{
    [JsonPropertyName("task_path")]
    public string TaskPath { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("principal")]
    public string? Principal { get; set; }

    [JsonPropertyName("run_level")]
    public string? RunLevel { get; set; }

    [JsonPropertyName("triggers")]
    public List<TaskTriggerRecord> Triggers { get; set; } = [];

    [JsonPropertyName("actions")]
    public List<TaskActionRecord> Actions { get; set; } = [];

    [JsonPropertyName("last_run_at_utc")]
    public string? LastRunAtUtc { get; set; }

    [JsonPropertyName("next_run_at_utc")]
    public string? NextRunAtUtc { get; set; }

    [JsonPropertyName("last_result")]
    public int? LastResult { get; set; }

    [JsonPropertyName("author")]
    public string? Author { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("redacted_fields")]
    public List<string> RedactedFields { get; set; } = [];

    [JsonPropertyName("collection_status")]
    public string CollectionStatus { get; set; } = CollectionStatuses.Complete;
}

public sealed class RegistryPersistenceRecord
{
    [JsonPropertyName("hive")]
    public string Hive { get; set; } = string.Empty;

    [JsonPropertyName("view")]
    public string View { get; set; } = "default";

    [JsonPropertyName("key_path")]
    public string KeyPath { get; set; } = string.Empty;

    [JsonPropertyName("value_name")]
    public string ValueName { get; set; } = string.Empty;

    [JsonPropertyName("value_type")]
    public string ValueType { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    [JsonPropertyName("binary_length")]
    public int? BinaryLength { get; set; }

    [JsonPropertyName("binary_sha256")]
    public string? BinarySha256 { get; set; }

    [JsonPropertyName("associated_file_path")]
    public string? AssociatedFilePath { get; set; }

    [JsonPropertyName("associated_file_sha256")]
    public string? AssociatedFileSha256 { get; set; }

    [JsonPropertyName("associated_file_signature")]
    public SignatureInfo? AssociatedFileSignature { get; set; }

    [JsonPropertyName("redacted_fields")]
    public List<string> RedactedFields { get; set; } = [];

    [JsonPropertyName("collection_status")]
    public string CollectionStatus { get; set; } = CollectionStatuses.Complete;
}

public sealed class CollectionModuleSummary
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("collection_status")]
    public string CollectionStatus { get; set; } = CollectionStatuses.Complete;

    [JsonPropertyName("record_count")]
    public int RecordCount { get; set; }

    [JsonPropertyName("dropped_records")]
    public int DroppedRecords { get; set; }

    [JsonPropertyName("duration_ms")]
    public long DurationMs { get; set; }

    [JsonPropertyName("errors")]
    public List<string> Errors { get; set; } = [];
}

public sealed class CollectionLimitsApplied
{
    [JsonPropertyName("max_records_per_section")]
    public int MaxRecordsPerSection { get; set; }

    [JsonPropertyName("max_hash_file_mb")]
    public int MaxHashFileMb { get; set; }

    [JsonPropertyName("per_file_hash_timeout_ms")]
    public int PerFileHashTimeoutMs { get; set; }

    [JsonPropertyName("max_collection_minutes")]
    public int MaxCollectionMinutes { get; set; }

    [JsonPropertyName("max_case_mb")]
    public int MaxCaseMb { get; set; }

    [JsonPropertyName("collect_command_line")]
    public bool CollectCommandLine { get; set; }

    [JsonPropertyName("collect_user_hives")]
    public bool CollectUserHives { get; set; }

    [JsonPropertyName("hash_files")]
    public bool HashFiles { get; set; }

    [JsonPropertyName("verify_signatures")]
    public bool VerifySignatures { get; set; }

    [JsonPropertyName("allow_network_paths")]
    public bool AllowNetworkPaths { get; set; }
}

public sealed class CollectionMetadata
{
    [JsonPropertyName("started_at_utc")]
    public string StartedAtUtc { get; set; } = string.Empty;

    [JsonPropertyName("finished_at_utc")]
    public string FinishedAtUtc { get; set; } = string.Empty;

    [JsonPropertyName("duration_ms")]
    public long DurationMs { get; set; }

    [JsonPropertyName("collector_version")]
    public string CollectorVersion { get; set; } = AiHidsConstants.CollectorVersion;

    [JsonPropertyName("os_build")]
    public string OsBuild { get; set; } = string.Empty;

    [JsonPropertyName("elevation")]
    public string Elevation { get; set; } = string.Empty;

    [JsonPropertyName("modules")]
    public List<CollectionModuleSummary> Modules { get; set; } = [];

    [JsonPropertyName("errors")]
    public List<string> Errors { get; set; } = [];

    [JsonPropertyName("dropped_records")]
    public int DroppedRecords { get; set; }

    [JsonPropertyName("redaction_rules_version")]
    public int RedactionRulesVersion { get; set; } = AiHidsConstants.RedactionRulesVersion;

    [JsonPropertyName("limits_applied")]
    public CollectionLimitsApplied LimitsApplied { get; set; } = new();
}

public sealed class CaseSectionResult<T>
{
    public string Status { get; set; } = CollectionStatuses.Complete;
    public List<string> Errors { get; set; } = [];
    public int DroppedRecords { get; set; }
    public long DurationMs { get; set; }
    public List<T> Records { get; set; } = [];
}

public sealed class CaseDocument
{
    public string Format { get; set; } = AiHidsConstants.CaseFormat;
    public int SchemaVersion { get; set; } = AiHidsConstants.CaseSchemaVersion;
    public string CaseId { get; set; } = string.Empty;
    public string CaseDirName { get; set; } = string.Empty;
    public string CollectedAtUtc { get; set; } = string.Empty;
    public string HostId { get; set; } = string.Empty;
    public string Hostname { get; set; } = "REDACTED";
    public string Os { get; set; } = string.Empty;
    public string CollectorVersion { get; set; } = AiHidsConstants.CollectorVersion;
    public string CollectionStatus { get; set; } = CollectionStatuses.Complete;

    public CaseSectionResult<ProcessRecord> Processes { get; set; } = new();
    public CaseSectionResult<ServiceRecord> Services { get; set; } = new();
    public CaseSectionResult<ScheduledTaskRecord> ScheduledTasks { get; set; } = new();
    public CaseSectionResult<RegistryPersistenceRecord> RegistryPersistence { get; set; } = new();
    public CollectionMetadata Collection { get; set; } = new();
}

public sealed class ManifestFileEntry
{
    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }
}

public sealed class ManifestSectionEntry
{
    [JsonPropertyName("collection_status")]
    public string CollectionStatus { get; set; } = CollectionStatuses.Complete;

    [JsonPropertyName("record_count")]
    public int RecordCount { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("errors")]
    public List<string> Errors { get; set; } = [];
}

public sealed class ManifestDocument
{
    [JsonPropertyName("format")]
    public string Format { get; set; } = AiHidsConstants.CaseFormat;

    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = AiHidsConstants.ManifestSchemaVersion;

    [JsonPropertyName("case_id")]
    public string CaseId { get; set; } = string.Empty;

    [JsonPropertyName("case_dir_name")]
    public string CaseDirName { get; set; } = string.Empty;

    [JsonPropertyName("collected_at_utc")]
    public string CollectedAtUtc { get; set; } = string.Empty;

    [JsonPropertyName("host_id")]
    public string HostId { get; set; } = string.Empty;

    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [JsonPropertyName("os")]
    public string Os { get; set; } = string.Empty;

    [JsonPropertyName("collector_version")]
    public string CollectorVersion { get; set; } = AiHidsConstants.CollectorVersion;

    [JsonPropertyName("collection_status")]
    public string CollectionStatus { get; set; } = CollectionStatuses.Complete;

    [JsonPropertyName("files")]
    public Dictionary<string, ManifestFileEntry> Files { get; set; } = new();

    [JsonPropertyName("sections")]
    public Dictionary<string, ManifestSectionEntry> Sections { get; set; } = new();
}
