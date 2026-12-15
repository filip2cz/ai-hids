using System.Text.Json;
using System.Text.RegularExpressions;
using AiHids.Core.Models;

namespace AiHids.Core.Snapshots;

public sealed record CaseValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    ManifestDocument? Manifest,
    CaseDocument? Document,
    ParsedCaseMarkdown? ParsedMarkdown,
    string? CaseMarkdownText,
    long CaseFileSizeBytes);

public static partial class CasePackageValidator
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}Z_[a-f0-9]{8,32}$", RegexOptions.CultureInvariant)]
    public static partial Regex ValidCaseDirNameRegex();

    public static CaseValidationResult ValidateCaseDirectory(string caseDirPath, int maxCaseMb, bool requireStandardDirName = false)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(caseDirPath) || !Directory.Exists(caseDirPath))
        {
            return new CaseValidationResult(false, [$"Case directory does not exist: '{caseDirPath}'."], null, null, null, null, 0);
        }

        var dirInfo = new DirectoryInfo(caseDirPath);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return new CaseValidationResult(false, ["Case directory cannot be a symlink or reparse point."], null, null, null, null, 0);
        }

        if (requireStandardDirName && !ValidCaseDirNameRegex().IsMatch(dirInfo.Name))
        {
            errors.Add($"Case directory name '{dirInfo.Name}' does not match expected format.");
        }

        string manifestPath = Path.Combine(caseDirPath, "manifest.json");
        string caseMdPath = Path.Combine(caseDirPath, "case.md");

        if (!File.Exists(manifestPath))
        {
            errors.Add("Missing manifest.json.");
        }

        if (!File.Exists(caseMdPath))
        {
            errors.Add("Missing case.md.");
        }

        if (errors.Count > 0)
        {
            return new CaseValidationResult(false, errors, null, null, null, null, 0);
        }

        var caseFileInfo = new FileInfo(caseMdPath);
        var manifestFileInfo = new FileInfo(manifestPath);
        if ((caseFileInfo.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (manifestFileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return new CaseValidationResult(false, ["Case files cannot be symlinks or reparse points."], null, null, null, null, 0);
        }

        long maxBytes = (long)maxCaseMb * 1024 * 1024;
        if (caseFileInfo.Length > maxBytes)
        {
            return new CaseValidationResult(false, [$"case.md size ({caseFileInfo.Length} bytes) exceeds max_case_mb ({maxCaseMb} MB)."], null, null, null, null, caseFileInfo.Length);
        }

        ManifestDocument? manifest;
        try
        {
            string manifestJson = File.ReadAllText(manifestPath, HashingHelper.Utf8NoBom);
            manifest = JsonSerializer.Deserialize<ManifestDocument>(manifestJson, AiHidsConstants.JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new CaseValidationResult(false, [$"Invalid manifest.json: {ex.Message}"], null, null, null, null, caseFileInfo.Length);
        }

        if (manifest is null)
        {
            return new CaseValidationResult(false, ["manifest.json deserialized to null."], null, null, null, null, caseFileInfo.Length);
        }

        if (manifest.Format != AiHidsConstants.CaseFormat || manifest.SchemaVersion != AiHidsConstants.ManifestSchemaVersion)
        {
            errors.Add($"Unsupported manifest format/version: '{manifest.Format}' v{manifest.SchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(manifest.CaseId))
        {
            errors.Add("manifest.case_id is empty.");
        }

        byte[] caseBytes = File.ReadAllBytes(caseMdPath);
        string actualCaseSha = HashingHelper.Sha256Hex(caseBytes);

        if (!manifest.Files.TryGetValue("case.md", out ManifestFileEntry? expectedCaseFile))
        {
            errors.Add("manifest.files does not contain 'case.md'.");
        }
        else
        {
            if (!string.Equals(expectedCaseFile.Sha256, actualCaseSha, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"case.md SHA-256 mismatch (expected {expectedCaseFile.Sha256}, actual {actualCaseSha}).");
            }

            if (expectedCaseFile.SizeBytes != caseBytes.LongLength)
            {
                errors.Add($"case.md byte size mismatch (expected {expectedCaseFile.SizeBytes}, actual {caseBytes.LongLength}).");
            }
        }

        string caseMarkdownText = HashingHelper.Utf8NoBom.GetString(caseBytes);
        ParsedCaseMarkdown? parsedMarkdown = null;
        CaseDocument? document = null;

        try
        {
            parsedMarkdown = CaseMarkdownCodec.Parse(caseMarkdownText);
        }
        catch (Exception ex)
        {
            errors.Add($"Failed to parse case.md structure: {ex.Message}");
            return new CaseValidationResult(false, errors, manifest, null, null, caseMarkdownText, caseBytes.LongLength);
        }

        ValidateFrontmatterMatch(parsedMarkdown.Frontmatter, manifest, errors);

        foreach (string requiredSection in CaseMarkdownCodec.OrderedSectionKeys)
        {
            if (!parsedMarkdown.Sections.TryGetValue(requiredSection, out ParsedCaseSection? parsedSec))
            {
                errors.Add($"case.md is missing required section '{requiredSection}'.");
                continue;
            }

            if (!manifest.Sections.TryGetValue(requiredSection, out ManifestSectionEntry? manifestSec))
            {
                errors.Add($"manifest.sections is missing '{requiredSection}'.");
                continue;
            }

            string actualSectionSha = HashingHelper.Sha256Hex(parsedSec.RawJson);
            if (!string.Equals(manifestSec.Sha256, actualSectionSha, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Section '{requiredSection}' SHA-256 mismatch.");
            }

            if (parsedSec.RecordCount != manifestSec.RecordCount)
            {
                errors.Add($"Section '{requiredSection}' record_count mismatch ({parsedSec.RecordCount} vs manifest {manifestSec.RecordCount}).");
            }

            if (!string.Equals(parsedSec.CollectionStatus, manifestSec.CollectionStatus, StringComparison.Ordinal))
            {
                errors.Add($"Section '{requiredSection}' status mismatch ({parsedSec.CollectionStatus} vs manifest {manifestSec.CollectionStatus}).");
            }

            ValidateSectionJson(requiredSection, parsedSec, errors);
        }

        if (errors.Count == 0)
        {
            try
            {
                document = CaseMarkdownCodec.DeserializeCaseDocument(caseMarkdownText, dirInfo.Name);
            }
            catch (Exception ex)
            {
                errors.Add($"Failed to deserialize case sections: {ex.Message}");
            }
        }

        return new CaseValidationResult(
            errors.Count == 0,
            errors,
            manifest,
            document,
            parsedMarkdown,
            caseMarkdownText,
            caseBytes.LongLength);
    }

    private static void ValidateFrontmatterMatch(Dictionary<string, string> fm, ManifestDocument manifest, List<string> errors)
    {
        if (!fm.TryGetValue("format", out string? format) || format != AiHidsConstants.CaseFormat)
        {
            errors.Add("Frontmatter 'format' mismatch.");
        }

        if (!fm.TryGetValue("case_id", out string? caseId) || caseId != manifest.CaseId)
        {
            errors.Add("Frontmatter 'case_id' does not match manifest.case_id.");
        }

        if (!fm.TryGetValue("collected_at_utc", out string? collectedAt) || collectedAt != manifest.CollectedAtUtc)
        {
            errors.Add("Frontmatter 'collected_at_utc' does not match manifest.");
        }

        if (!fm.TryGetValue("host_id", out string? hostId) || hostId != manifest.HostId)
        {
            errors.Add("Frontmatter 'host_id' does not match manifest.");
        }

        if (!fm.TryGetValue("collection_status", out string? status) || status != manifest.CollectionStatus)
        {
            errors.Add("Frontmatter 'collection_status' does not match manifest.");
        }
    }

    private static void ValidateSectionJson(string sectionKey, ParsedCaseSection section, List<string> errors)
    {
        try
        {
            using JsonDocument jsonDoc = JsonDocument.Parse(section.RawJson);
            if (sectionKey == "collection")
            {
                if (jsonDoc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("Section 'collection' JSON must be an object.");
                }
                if (section.RecordCount != 1)
                {
                    errors.Add("Section 'collection' record_count must be 1.");
                }
            }
            else
            {
                if (jsonDoc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    errors.Add($"Section '{sectionKey}' JSON must be an array.");
                }
                else if (jsonDoc.RootElement.GetArrayLength() != section.RecordCount)
                {
                    errors.Add($"Section '{sectionKey}' JSON array length ({jsonDoc.RootElement.GetArrayLength()}) does not match record_count ({section.RecordCount}).");
                }
            }
        }
        catch (JsonException ex)
        {
            errors.Add($"Section '{sectionKey}' contains invalid JSON: {ex.Message}");
        }
    }
}
