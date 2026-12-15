using System.Globalization;
using System.Text.Json;
using AiHids.Core.Models;

namespace AiHids.Core.Snapshots;

public sealed record StoredCaseSummary(
    string CaseId,
    string CaseDirName,
    string CaseDirPath,
    string CollectedAtUtc,
    string CollectionStatus);

public static class CasePackageStore
{
    public static string WriteAtomicCasePackage(string casesDir, CaseDocument document, int maxCaseMb)
    {
        Directory.CreateDirectory(casesDir);

        string stagingDir = Path.Combine(casesDir, $".staging_{Guid.NewGuid():N}");
        string finalDir = Path.Combine(casesDir, document.CaseDirName);

        if (!CasePackageValidator.ValidCaseDirNameRegex().IsMatch(document.CaseDirName))
        {
            throw new InvalidOperationException($"Invalid case directory name '{document.CaseDirName}'.");
        }

        try
        {
            Directory.CreateDirectory(stagingDir);

            SerializedCaseBundle bundle = CaseMarkdownCodec.Serialize(document);
            string caseMdPath = Path.Combine(stagingDir, "case.md");
            string manifestPath = Path.Combine(stagingDir, "manifest.json");

            File.WriteAllText(caseMdPath, bundle.CaseMarkdown, HashingHelper.Utf8NoBom);
            string manifestJson = JsonSerializer.Serialize(bundle.Manifest, AiHidsConstants.JsonOptions) + Environment.NewLine;
            File.WriteAllText(manifestPath, manifestJson, HashingHelper.Utf8NoBom);

            CaseValidationResult validation = CasePackageValidator.ValidateCaseDirectory(stagingDir, maxCaseMb, requireStandardDirName: false);
            if (!validation.IsValid)
            {
                throw new InvalidOperationException($"Staging case validation failed: {string.Join("; ", validation.Errors)}");
            }

            if (Directory.Exists(finalDir))
            {
                throw new IOException($"Target case directory already exists: '{finalDir}'.");
            }

            Directory.Move(stagingDir, finalDir);
            return finalDir;
        }
        catch
        {
            try
            {
                if (Directory.Exists(stagingDir))
                {
                    Directory.Delete(stagingDir, recursive: true);
                }
            }
            catch
            {
                // Ignore cleanup error on failed staging write.
            }

            throw;
        }
    }

    public static IReadOnlyList<StoredCaseSummary> ListCases(string casesDir)
    {
        if (!Directory.Exists(casesDir))
        {
            return [];
        }

        var list = new List<StoredCaseSummary>();
        foreach (string dir in Directory.EnumerateDirectories(casesDir))
        {
            var info = new DirectoryInfo(dir);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            if (!CasePackageValidator.ValidCaseDirNameRegex().IsMatch(info.Name))
            {
                continue;
            }

            string manifestPath = Path.Combine(dir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                ManifestDocument? manifest = JsonSerializer.Deserialize<ManifestDocument>(
                    File.ReadAllText(manifestPath, HashingHelper.Utf8NoBom),
                    AiHidsConstants.JsonOptions);
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.CaseId))
                {
                    continue;
                }

                list.Add(new StoredCaseSummary(
                    manifest.CaseId,
                    info.Name,
                    dir,
                    manifest.CollectedAtUtc,
                    manifest.CollectionStatus));
            }
            catch
            {
                // Skip unreadable/corrupted manifest in listing.
            }
        }

        return list
            .OrderByDescending(c => c.CollectedAtUtc, StringComparer.Ordinal)
            .ThenByDescending(c => c.CaseDirName, StringComparer.Ordinal)
            .ToList();
    }

    public static int ApplyRetention(string casesDir, int retentionDays, DateTime? nowUtc = null)
    {
        if (!Directory.Exists(casesDir))
        {
            return 0;
        }

        DateTime cutoff = (nowUtc ?? DateTime.UtcNow).AddDays(-retentionDays);
        int deleted = 0;

        string fullCasesRoot = Path.GetFullPath(casesDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (string dir in Directory.EnumerateDirectories(casesDir))
        {
            var info = new DirectoryInfo(dir);

            // Safety guard: never follow symlinks or delete outside validated case directory names.
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            string fullDir = Path.GetFullPath(dir);
            if (!fullDir.StartsWith(fullCasesRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!CasePackageValidator.ValidCaseDirNameRegex().IsMatch(info.Name))
            {
                continue;
            }

            string timestampPart = info.Name[..20];
            if (!DateTime.TryParseExact(
                timestampPart,
                "yyyy-MM-dd'T'HH-mm-ss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTime caseTimestampUtc))
            {
                continue;
            }

            if (caseTimestampUtc < cutoff)
            {
                Directory.Delete(fullDir, recursive: true);
                deleted++;
            }
        }

        return deleted;
    }
}
