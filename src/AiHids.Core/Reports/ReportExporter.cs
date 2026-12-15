using System.IO.Compression;
using System.Text;
using AiHids.Core.Snapshots;

namespace AiHids.Core.Reports;

public static class ReportExporter
{
    public static string ExportCaseBundle(
        string outputPath,
        string? caseDirPath,
        string? analysisDirPath,
        bool includeCase = false,
        bool includeAnalysis = true,
        bool includeDiff = true)
    {
        string fullOut = Path.GetFullPath(outputPath);
        string? outParent = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(outParent))
        {
            Directory.CreateDirectory(outParent);
        }

        if (fullOut.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            string tempZip = $"{fullOut}.{Guid.NewGuid():N}.tmp";
            using (ZipArchive archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                if (includeAnalysis && !string.IsNullOrEmpty(analysisDirPath) && Directory.Exists(analysisDirPath))
                {
                    AddFileIfExists(archive, Path.Combine(analysisDirPath, "analysis.md"), "analysis.md");
                    AddFileIfExists(archive, Path.Combine(analysisDirPath, "analysis.json"), "analysis.json");
                    AddFileIfExists(archive, Path.Combine(analysisDirPath, "analysis-status.json"), "analysis-status.json");
                }

                if (includeDiff && !string.IsNullOrEmpty(analysisDirPath) && Directory.Exists(analysisDirPath))
                {
                    AddFileIfExists(archive, Path.Combine(analysisDirPath, "diff.md"), "diff.md");
                    AddFileIfExists(archive, Path.Combine(analysisDirPath, "diff.json"), "diff.json");
                }

                if (includeCase && !string.IsNullOrEmpty(caseDirPath) && Directory.Exists(caseDirPath))
                {
                    AddFileIfExists(archive, Path.Combine(caseDirPath, "case.md"), "case.md");
                    AddFileIfExists(archive, Path.Combine(caseDirPath, "manifest.json"), "manifest.json");
                }
            }

            File.Move(tempZip, fullOut, overwrite: true);
            return fullOut;
        }

        var sb = new StringBuilder();
        if (includeAnalysis && !string.IsNullOrEmpty(analysisDirPath))
        {
            string md = Path.Combine(analysisDirPath, "analysis.md");
            if (File.Exists(md))
            {
                sb.AppendLine(File.ReadAllText(md, HashingHelper.Utf8NoBom));
                sb.AppendLine();
            }
        }

        if (includeDiff && !string.IsNullOrEmpty(analysisDirPath))
        {
            string diffMd = Path.Combine(analysisDirPath, "diff.md");
            if (File.Exists(diffMd))
            {
                sb.AppendLine("---");
                sb.AppendLine();
                sb.AppendLine(File.ReadAllText(diffMd, HashingHelper.Utf8NoBom));
                sb.AppendLine();
            }
        }

        if (includeCase && !string.IsNullOrEmpty(caseDirPath))
        {
            string caseMd = Path.Combine(caseDirPath, "case.md");
            if (File.Exists(caseMd))
            {
                sb.AppendLine("---");
                sb.AppendLine();
                sb.AppendLine(File.ReadAllText(caseMd, HashingHelper.Utf8NoBom));
            }
        }

        File.WriteAllText(fullOut, sb.ToString(), HashingHelper.Utf8NoBom);
        return fullOut;
    }

    private static void AddFileIfExists(ZipArchive archive, string filePath, string entryName)
    {
        if (File.Exists(filePath))
        {
            archive.CreateEntryFromFile(filePath, entryName, CompressionLevel.Optimal);
        }
    }
}
