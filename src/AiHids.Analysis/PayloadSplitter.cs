using System.Text;
using System.Text.Json;
using AiHids.Core;
using AiHids.Core.Models;
using AiHids.Core.Snapshots;

namespace AiHids.Analysis;

public sealed record PayloadPart(
    int PartNumber,
    int TotalParts,
    string Content,
    int ByteCount);

public static class PayloadSplitter
{
    public static IReadOnlyList<PayloadPart> BuildPayloadParts(
        CaseDocument doc,
        string rawCaseMarkdown,
        int maxPayloadKb,
        string? previousDiffMarkdown = null)
    {
        int maxBytes = Math.Max(16 * 1024, maxPayloadKb * 1024);

        string singleContent = rawCaseMarkdown;
        if (!string.IsNullOrWhiteSpace(previousDiffMarkdown))
        {
            singleContent = $"{rawCaseMarkdown.TrimEnd()}\n\n---\n\n{previousDiffMarkdown.Trim()}\n";
        }

        int singleBytes = HashingHelper.Utf8NoBom.GetByteCount(singleContent);
        if (singleBytes <= maxBytes)
        {
            return [new PayloadPart(1, 1, singleContent, singleBytes)];
        }

        // Partition records across bounded parts without silent truncation.
        var items = new List<(string Section, string JsonItem)>();
        foreach (ProcessRecord p in doc.Processes.Records)
            items.Add(("processes", JsonSerializer.Serialize(p, AiHidsConstants.CompactJsonOptions)));
        foreach (ServiceRecord s in doc.Services.Records)
            items.Add(("services", JsonSerializer.Serialize(s, AiHidsConstants.CompactJsonOptions)));
        foreach (ScheduledTaskRecord t in doc.ScheduledTasks.Records)
            items.Add(("scheduled_tasks", JsonSerializer.Serialize(t, AiHidsConstants.CompactJsonOptions)));
        foreach (RegistryPersistenceRecord r in doc.RegistryPersistence.Records)
            items.Add(("registry_persistence", JsonSerializer.Serialize(r, AiHidsConstants.CompactJsonOptions)));

        string collectionJson = JsonSerializer.Serialize(doc.Collection, AiHidsConstants.JsonOptions);
        int overheadReserve = Math.Min(maxBytes / 3, 16 * 1024);
        int recordBudget = Math.Max(4096, maxBytes - overheadReserve);

        var buckets = new List<List<(string Section, string JsonItem)>>();
        var currentBucket = new List<(string Section, string JsonItem)>();
        int currentBytes = 0;

        foreach ((string section, string jsonItem) item in items)
        {
            int itemBytes = HashingHelper.Utf8NoBom.GetByteCount(item.jsonItem) + item.section.Length + 8;
            if (currentBucket.Count > 0 && currentBytes + itemBytes > recordBudget)
            {
                buckets.Add(currentBucket);
                currentBucket = [];
                currentBytes = 0;
            }

            currentBucket.Add(item);
            currentBytes += itemBytes;
        }

        if (currentBucket.Count > 0 || buckets.Count == 0)
        {
            buckets.Add(currentBucket);
        }

        int totalParts = buckets.Count;
        var parts = new List<PayloadPart>(totalParts);

        for (int i = 0; i < totalParts; i++)
        {
            int partNum = i + 1;
            string partText = RenderPart(doc, buckets[i], partNum, totalParts, collectionJson, partNum == 1 ? previousDiffMarkdown : null);
            parts.Add(new PayloadPart(partNum, totalParts, partText, HashingHelper.Utf8NoBom.GetByteCount(partText)));
        }

        return parts;
    }

    private static string RenderPart(
        CaseDocument doc,
        List<(string Section, string JsonItem)> bucket,
        int partNumber,
        int totalParts,
        string collectionJson,
        string? diffMarkdown)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"format: {doc.Format}");
        sb.AppendLine($"schema_version: {doc.SchemaVersion}");
        sb.AppendLine($"case_id: \"{doc.CaseId}\"");
        sb.AppendLine($"part_number: {partNumber}");
        sb.AppendLine($"total_parts: {totalParts}");
        sb.AppendLine($"collected_at_utc: \"{doc.CollectedAtUtc}\"");
        sb.AppendLine($"host_id: \"{doc.HostId}\"");
        sb.AppendLine($"hostname: \"{doc.Hostname}\"");
        sb.AppendLine($"os: \"{doc.Os}\"");
        sb.AppendLine($"collector_version: \"{doc.CollectorVersion}\"");
        sb.AppendLine($"collection_status: \"{doc.CollectionStatus}\"");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine($"# AI-HIDS Snapshot Case (Část {partNumber} z {totalParts})");
        sb.AppendLine();
        sb.AppendLine($"Tento vstup představuje **část {partNumber} z {totalParts}** kompletního snímku `{doc.CaseId}` (rozděleno kvůli velikostnímu limitu bez tichého ořezání).");
        sb.AppendLine();

        AppendBucketSection(sb, "processes", doc.Processes.Status, bucket);
        AppendBucketSection(sb, "services", doc.Services.Status, bucket);
        AppendBucketSection(sb, "scheduled_tasks", doc.ScheduledTasks.Status, bucket);
        AppendBucketSection(sb, "registry_persistence", doc.RegistryPersistence.Status, bucket);

        sb.AppendLine("## collection");
        sb.AppendLine($"collection_status: {doc.CollectionStatus}");
        sb.AppendLine("```json");
        sb.AppendLine(collectionJson);
        sb.AppendLine("```");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(diffMarkdown))
        {
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine(diffMarkdown.Trim());
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void AppendBucketSection(
        StringBuilder sb,
        string sectionName,
        string sectionStatus,
        List<(string Section, string JsonItem)> bucket)
    {
        List<string> items = bucket.Where(x => x.Section == sectionName).Select(x => x.JsonItem).ToList();
        sb.AppendLine($"## {sectionName}");
        sb.AppendLine($"collection_status: {sectionStatus}");
        sb.AppendLine($"part_record_count: {items.Count}");
        sb.AppendLine("```json");
        sb.AppendLine("[");
        for (int i = 0; i < items.Count; i++)
        {
            sb.Append("  ").Append(items[i]);
            if (i + 1 < items.Count) sb.Append(',');
            sb.AppendLine();
        }
        sb.AppendLine("]");
        sb.AppendLine("```");
        sb.AppendLine();
    }
}
