using System.Text;
using AiHids.Core.Models;

namespace AiHids.Core.Diff;

public sealed class DiffChangeItem
{
    public string Section { get; set; } = string.Empty;
    public string ChangeType { get; set; } = string.Empty; // added | removed | modified
    public string Key { get; set; } = string.Empty;
    public string? Before { get; set; }
    public string? After { get; set; }
}

public sealed class SnapshotDiffReport
{
    public string OlderCaseId { get; set; } = string.Empty;
    public string OlderCollectedAtUtc { get; set; } = string.Empty;
    public string NewerCaseId { get; set; } = string.Empty;
    public string NewerCollectedAtUtc { get; set; } = string.Empty;
    public int AddedCount { get; set; }
    public int RemovedCount { get; set; }
    public int ModifiedCount { get; set; }
    public List<DiffChangeItem> Changes { get; set; } = [];
}

public static class SnapshotDiffEngine
{
    public static SnapshotDiffReport Compare(CaseDocument older, CaseDocument newer)
    {
        var changes = new List<DiffChangeItem>();

        CompareProcesses(older.Processes.Records, newer.Processes.Records, changes);
        CompareServices(older.Services.Records, newer.Services.Records, changes);
        CompareScheduledTasks(older.ScheduledTasks.Records, newer.ScheduledTasks.Records, changes);
        CompareRegistry(older.RegistryPersistence.Records, newer.RegistryPersistence.Records, changes);

        return new SnapshotDiffReport
        {
            OlderCaseId = older.CaseId,
            OlderCollectedAtUtc = older.CollectedAtUtc,
            NewerCaseId = newer.CaseId,
            NewerCollectedAtUtc = newer.CollectedAtUtc,
            AddedCount = changes.Count(c => c.ChangeType == "added"),
            RemovedCount = changes.Count(c => c.ChangeType == "removed"),
            ModifiedCount = changes.Count(c => c.ChangeType == "modified"),
            Changes = changes
        };
    }

    public static string RenderMarkdown(SnapshotDiffReport diff)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# AI-HIDS Porovnání snímků (Diff)");
        sb.AppendLine();
        sb.AppendLine($"- **Starší snímek:** `{diff.OlderCaseId}` ({diff.OlderCollectedAtUtc})");
        sb.AppendLine($"- **Novější snímek:** `{diff.NewerCaseId}` ({diff.NewerCollectedAtUtc})");
        sb.AppendLine($"- **Přidané:** {diff.AddedCount} | **Odebrané:** {diff.RemovedCount} | **Změněné:** {diff.ModifiedCount}");
        sb.AppendLine();

        if (diff.Changes.Count == 0)
        {
            sb.AppendLine("Mezi oběma snímky nebyly zjištěny žádné sledované rozdíly.");
            return sb.ToString();
        }

        foreach (IGrouping<string, DiffChangeItem> group in diff.Changes.GroupBy(c => c.Section))
        {
            sb.AppendLine($"## {group.Key}");
            sb.AppendLine();
            foreach (DiffChangeItem item in group)
            {
                string safeKey = EscapeInline(item.Key);
                if (item.ChangeType == "added")
                {
                    sb.AppendLine($"- **[ADDED]** `{safeKey}`: `{EscapeInline(item.After)}`");
                }
                else if (item.ChangeType == "removed")
                {
                    sb.AppendLine($"- **[REMOVED]** `{safeKey}`: `{EscapeInline(item.Before)}`");
                }
                else
                {
                    sb.AppendLine($"- **[MODIFIED]** `{safeKey}`: `{EscapeInline(item.Before)}` -> `{EscapeInline(item.After)}`");
                }
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void CompareProcesses(List<ProcessRecord> older, List<ProcessRecord> newer, List<DiffChangeItem> changes)
    {
        // Aggregate processes by normalized executable signature (name + image_path + command_line) to avoid noisy PID churn.
        static string ProcKey(ProcessRecord p) =>
            $"{p.Name ?? "(null)"} | {p.ImagePath ?? "(null)"} | {p.CommandLine ?? "(null)"}";

        static string ProcSummary(IEnumerable<ProcessRecord> items)
        {
            List<ProcessRecord> list = items.ToList();
            string sha = list.Select(x => x.Sha256).FirstOrDefault(x => x is not null) ?? "null";
            string sig = list.Select(x => x.Signature?.Status).FirstOrDefault(x => x is not null) ?? "null";
            return $"count={list.Count}, sha256={sha}, sig={sig}";
        }

        Dictionary<string, List<ProcessRecord>> oldMap = older.GroupBy(ProcKey, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<ProcessRecord>> newMap = newer.GroupBy(ProcKey, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        CompareKeyedMaps("processes", oldMap, newMap, ProcSummary, changes, ignoreCountOnlyChanges: true);
    }

    private static void CompareServices(List<ServiceRecord> older, List<ServiceRecord> newer, List<DiffChangeItem> changes)
    {
        static string SvcSummary(ServiceRecord s) =>
            $"state={s.State}, start_mode={s.StartMode}, start_name={s.StartName}, path={s.PathName}, sha256={s.Sha256 ?? "null"}, sig={s.Signature?.Status ?? "null"}";

        Dictionary<string, ServiceRecord> oldMap = older.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ServiceRecord> newMap = newer.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        CompareDictionaries("services", oldMap, newMap, SvcSummary, changes);
    }

    private static void CompareScheduledTasks(List<ScheduledTaskRecord> older, List<ScheduledTaskRecord> newer, List<DiffChangeItem> changes)
    {
        static string TaskSummary(ScheduledTaskRecord t)
        {
            string actions = string.Join("; ", t.Actions.Select(a => $"{a.Type}:{a.Program ?? a.ClassId} {a.Arguments}"));
            return $"enabled={t.Enabled}, principal={t.Principal}, run_level={t.RunLevel}, actions=[{actions}]";
        }

        Dictionary<string, ScheduledTaskRecord> oldMap = older.GroupBy(t => t.TaskPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ScheduledTaskRecord> newMap = newer.GroupBy(t => t.TaskPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        CompareDictionaries("scheduled_tasks", oldMap, newMap, TaskSummary, changes);
    }

    private static void CompareRegistry(List<RegistryPersistenceRecord> older, List<RegistryPersistenceRecord> newer, List<DiffChangeItem> changes)
    {
        static string RegKey(RegistryPersistenceRecord r) => $"{r.Hive}\\{r.View}\\{r.KeyPath}\\{r.ValueName}";
        static string RegSummary(RegistryPersistenceRecord r) =>
            $"type={r.ValueType}, value={r.Value ?? "null"}, bin_sha256={r.BinarySha256 ?? "null"}, file_sha256={r.AssociatedFileSha256 ?? "null"}";

        Dictionary<string, RegistryPersistenceRecord> oldMap = older.GroupBy(RegKey, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, RegistryPersistenceRecord> newMap = newer.GroupBy(RegKey, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        CompareDictionaries("registry_persistence", oldMap, newMap, RegSummary, changes);
    }

    private static void CompareDictionaries<T>(
        string section,
        Dictionary<string, T> oldMap,
        Dictionary<string, T> newMap,
        Func<T, string> summarize,
        List<DiffChangeItem> changes)
    {
        foreach (string key in newMap.Keys.Except(oldMap.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            changes.Add(new DiffChangeItem
            {
                Section = section,
                ChangeType = "added",
                Key = key,
                After = summarize(newMap[key])
            });
        }

        foreach (string key in oldMap.Keys.Except(newMap.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            changes.Add(new DiffChangeItem
            {
                Section = section,
                ChangeType = "removed",
                Key = key,
                Before = summarize(oldMap[key])
            });
        }

        foreach (string key in oldMap.Keys.Intersect(newMap.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            string before = summarize(oldMap[key]);
            string after = summarize(newMap[key]);
            if (!string.Equals(before, after, StringComparison.Ordinal))
            {
                changes.Add(new DiffChangeItem
                {
                    Section = section,
                    ChangeType = "modified",
                    Key = key,
                    Before = before,
                    After = after
                });
            }
        }
    }

    private static void CompareKeyedMaps(
        string section,
        Dictionary<string, List<ProcessRecord>> oldMap,
        Dictionary<string, List<ProcessRecord>> newMap,
        Func<List<ProcessRecord>, string> summarize,
        List<DiffChangeItem> changes,
        bool ignoreCountOnlyChanges)
    {
        foreach (string key in newMap.Keys.Except(oldMap.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            changes.Add(new DiffChangeItem
            {
                Section = section,
                ChangeType = "added",
                Key = key,
                After = summarize(newMap[key])
            });
        }

        foreach (string key in oldMap.Keys.Except(newMap.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            changes.Add(new DiffChangeItem
            {
                Section = section,
                ChangeType = "removed",
                Key = key,
                Before = summarize(oldMap[key])
            });
        }

        if (ignoreCountOnlyChanges)
        {
            return;
        }

        foreach (string key in oldMap.Keys.Intersect(newMap.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            string before = summarize(oldMap[key]);
            string after = summarize(newMap[key]);
            if (!string.Equals(before, after, StringComparison.Ordinal))
            {
                changes.Add(new DiffChangeItem
                {
                    Section = section,
                    ChangeType = "modified",
                    Key = key,
                    Before = before,
                    After = after
                });
            }
        }
    }

    private static string EscapeInline(string? value)
        => (value ?? string.Empty).Replace("`", "'").Replace("\r", " ").Replace("\n", " ");
}
