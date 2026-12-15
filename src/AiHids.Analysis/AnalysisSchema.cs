using System.Text.Json;
using AiHids.Core;
using AiHids.Core.Models;

namespace AiHids.Analysis;

public static class AnalysisSchema
{
    public static readonly HashSet<string> AllowedAssessments = new(StringComparer.Ordinal)
    {
        "suspicious",
        "likely_compromised",
        "no_obvious_indicators",
        "insufficient_data"
    };

    public static readonly HashSet<string> AllowedSeverities = new(StringComparer.Ordinal)
    {
        "critical",
        "high",
        "medium",
        "low",
        "info"
    };

    public static readonly HashSet<string> AllowedCategories = new(StringComparer.Ordinal)
    {
        "persistence",
        "process",
        "service",
        "scheduled_task",
        "registry",
        "other"
    };

    public const string JsonSchemaText = """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "type": "object",
  "additionalProperties": false,
  "required": [
    "schema_version",
    "case_id",
    "overall_assessment",
    "summary",
    "findings",
    "coverage_gaps",
    "limitations"
  ],
  "properties": {
    "schema_version": {
      "type": "integer",
      "const": 1
    },
    "case_id": {
      "type": "string",
      "minLength": 1
    },
    "overall_assessment": {
      "type": "string",
      "enum": [
        "suspicious",
        "likely_compromised",
        "no_obvious_indicators",
        "insufficient_data"
      ]
    },
    "summary": {
      "type": "string",
      "minLength": 1
    },
    "findings": {
      "type": "array",
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": [
          "id",
          "severity",
          "confidence",
          "category",
          "evidence",
          "reasoning",
          "benign_explanation",
          "human_verification",
          "missing_data"
        ],
        "properties": {
          "id": {
            "type": "string",
            "minLength": 1
          },
          "severity": {
            "type": "string",
            "enum": ["critical", "high", "medium", "low", "info"]
          },
          "confidence": {
            "type": "number",
            "minimum": 0,
            "maximum": 1
          },
          "category": {
            "type": "string",
            "enum": [
              "persistence",
              "process",
              "service",
              "scheduled_task",
              "registry",
              "other"
            ]
          },
          "evidence": {
            "type": "array",
            "items": {
              "type": "object",
              "additionalProperties": false,
              "required": ["section", "record_id", "field", "value"],
              "properties": {
                "section": { "type": "string" },
                "record_id": { "type": "string" },
                "field": { "type": "string" },
                "value": { "type": "string" }
              }
            }
          },
          "reasoning": { "type": "string", "minLength": 1 },
          "benign_explanation": { "type": "string" },
          "human_verification": {
            "type": "array",
            "items": { "type": "string" }
          },
          "missing_data": {
            "type": "array",
            "items": { "type": "string" }
          }
        }
      }
    },
    "coverage_gaps": {
      "type": "array",
      "items": { "type": "string" }
    },
    "limitations": {
      "type": "array",
      "items": { "type": "string" }
    }
  }
}
""";
}

public sealed record AnalysisValidationResult(
    bool IsValid,
    AnalysisReport? Report,
    IReadOnlyList<string> Errors);

public static class AnalysisReportValidator
{
    public static AnalysisValidationResult Validate(string rawJson, string expectedCaseId)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new AnalysisValidationResult(false, null, ["Analysis output is empty."]);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new AnalysisValidationResult(false, null, ["Root JSON value must be an object."]);
            }

            JsonElement root = doc.RootElement;
            RequireExactProperties(root, [
                "schema_version", "case_id", "overall_assessment", "summary", "findings", "coverage_gaps", "limitations"
            ], "root", errors);
        }
        catch (JsonException ex)
        {
            return new AnalysisValidationResult(false, null, [$"Invalid JSON: {ex.Message}"]);
        }

        AnalysisReport? report;
        try
        {
            report = JsonSerializer.Deserialize<AnalysisReport>(rawJson, AiHidsConstants.JsonOptions);
        }
        catch (JsonException ex)
        {
            return new AnalysisValidationResult(false, null, [$"JSON deserialization error: {ex.Message}"]);
        }

        if (report is null)
        {
            return new AnalysisValidationResult(false, null, ["Deserialized report is null."]);
        }

        if (report.SchemaVersion != AiHidsConstants.AnalysisSchemaVersion)
        {
            errors.Add($"schema_version must be {AiHidsConstants.AnalysisSchemaVersion} (actual: {report.SchemaVersion}).");
        }

        if (!string.Equals(report.CaseId, expectedCaseId, StringComparison.Ordinal))
        {
            errors.Add($"case_id mismatch (expected '{expectedCaseId}', actual '{report.CaseId}').");
        }

        if (!AnalysisSchema.AllowedAssessments.Contains(report.OverallAssessment))
        {
            errors.Add($"Invalid overall_assessment '{report.OverallAssessment}'.");
        }

        if (string.IsNullOrWhiteSpace(report.Summary))
        {
            errors.Add("summary must not be empty.");
        }

        if (report.Findings is null)
        {
            errors.Add("findings must not be null.");
        }
        else
        {
            for (int i = 0; i < report.Findings.Count; i++)
            {
                AnalysisFinding f = report.Findings[i];
                string prefix = $"findings[{i}]";
                if (string.IsNullOrWhiteSpace(f.Id)) errors.Add($"{prefix}.id is required.");
                if (!AnalysisSchema.AllowedSeverities.Contains(f.Severity)) errors.Add($"{prefix}.severity '{f.Severity}' is invalid.");
                if (double.IsNaN(f.Confidence) || f.Confidence < 0.0 || f.Confidence > 1.0) errors.Add($"{prefix}.confidence ({f.Confidence}) must be in [0, 1].");
                if (!AnalysisSchema.AllowedCategories.Contains(f.Category)) errors.Add($"{prefix}.category '{f.Category}' is invalid.");
                if (string.IsNullOrWhiteSpace(f.Reasoning)) errors.Add($"{prefix}.reasoning is required.");
                if (f.Evidence is null) errors.Add($"{prefix}.evidence must not be null.");
                if (f.HumanVerification is null) errors.Add($"{prefix}.human_verification must not be null.");
                if (f.MissingData is null) errors.Add($"{prefix}.missing_data must not be null.");
            }
        }

        if (report.CoverageGaps is null) errors.Add("coverage_gaps must not be null.");
        if (report.Limitations is null) errors.Add("limitations must not be null.");

        return new AnalysisValidationResult(errors.Count == 0, errors.Count == 0 ? report : null, errors);
    }

    private static void RequireExactProperties(JsonElement obj, string[] required, string path, List<string> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            seen.Add(prop.Name);
            if (!required.Contains(prop.Name, StringComparer.Ordinal))
            {
                errors.Add($"{path} contains unexpected property '{prop.Name}'.");
            }
        }

        foreach (string req in required)
        {
            if (!seen.Contains(req))
            {
                errors.Add($"{path} is missing required property '{req}'.");
            }
        }
    }
}
