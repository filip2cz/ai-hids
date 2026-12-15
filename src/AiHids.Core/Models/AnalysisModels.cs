using System.Text.Json.Serialization;

namespace AiHids.Core.Models;

public sealed class EvidenceItem
{
    [JsonPropertyName("section")]
    public string Section { get; set; } = string.Empty;

    [JsonPropertyName("record_id")]
    public string RecordId { get; set; } = string.Empty;

    [JsonPropertyName("field")]
    public string Field { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}

public sealed class AnalysisFinding
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("severity")]
    public string Severity { get; set; } = "info";

    [JsonPropertyName("confidence")]
    public double Confidence { get; set; }

    [JsonPropertyName("category")]
    public string Category { get; set; } = "other";

    [JsonPropertyName("evidence")]
    public List<EvidenceItem> Evidence { get; set; } = [];

    [JsonPropertyName("reasoning")]
    public string Reasoning { get; set; } = string.Empty;

    [JsonPropertyName("benign_explanation")]
    public string BenignExplanation { get; set; } = string.Empty;

    [JsonPropertyName("human_verification")]
    public List<string> HumanVerification { get; set; } = [];

    [JsonPropertyName("missing_data")]
    public List<string> MissingData { get; set; } = [];
}

public sealed class AnalysisReport
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = AiHidsConstants.AnalysisSchemaVersion;

    [JsonPropertyName("case_id")]
    public string CaseId { get; set; } = string.Empty;

    [JsonPropertyName("overall_assessment")]
    public string OverallAssessment { get; set; } = "insufficient_data";

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = string.Empty;

    [JsonPropertyName("findings")]
    public List<AnalysisFinding> Findings { get; set; } = [];

    [JsonPropertyName("coverage_gaps")]
    public List<string> CoverageGaps { get; set; } = [];

    [JsonPropertyName("limitations")]
    public List<string> Limitations { get; set; } = [];
}

public sealed class AnalysisStatusRecord
{
    [JsonPropertyName("case_id")]
    public string CaseId { get; set; } = string.Empty;

    [JsonPropertyName("case_dir_name")]
    public string CaseDirName { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = "analysis_pending";

    [JsonPropertyName("updated_at_utc")]
    public string UpdatedAtUtc { get; set; } = string.Empty;

    [JsonPropertyName("attempt_count")]
    public int AttemptCount { get; set; }

    [JsonPropertyName("last_error")]
    public string? LastError { get; set; }

    [JsonPropertyName("codex_version")]
    public string? CodexVersion { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("part_count")]
    public int PartCount { get; set; }

    [JsonPropertyName("duration_ms")]
    public long DurationMs { get; set; }

    [JsonPropertyName("overall_assessment")]
    public string? OverallAssessment { get; set; }

    [JsonPropertyName("findings_count")]
    public int FindingsCount { get; set; }
}

public sealed class CollectorHealthRecord
{
    [JsonPropertyName("last_collection_at_utc")]
    public string? LastCollectionAtUtc { get; set; }

    [JsonPropertyName("last_success_at_utc")]
    public string? LastSuccessAtUtc { get; set; }

    [JsonPropertyName("last_case_id")]
    public string? LastCaseId { get; set; }

    [JsonPropertyName("last_case_dir")]
    public string? LastCaseDir { get; set; }

    [JsonPropertyName("last_status")]
    public string? LastStatus { get; set; }

    [JsonPropertyName("last_exit_code")]
    public int? LastExitCode { get; set; }

    [JsonPropertyName("last_duration_ms")]
    public long? LastDurationMs { get; set; }

    [JsonPropertyName("retained_cases_count")]
    public int RetainedCasesCount { get; set; }

    [JsonPropertyName("retention_deleted_count")]
    public int RetentionDeletedCount { get; set; }

    [JsonPropertyName("last_error")]
    public string? LastError { get; set; }
}
