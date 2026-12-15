using System.Text.Json;
using AiHids.Core;
using AiHids.Core.Models;
using AiHids.Core.Snapshots;

namespace AiHids.Install;

public static class HealthStore
{
    public static CollectorHealthRecord Load(string healthPath)
    {
        if (!File.Exists(healthPath))
        {
            return new CollectorHealthRecord();
        }

        try
        {
            return JsonSerializer.Deserialize<CollectorHealthRecord>(
                File.ReadAllText(healthPath, HashingHelper.Utf8NoBom),
                AiHidsConstants.JsonOptions) ?? new CollectorHealthRecord();
        }
        catch
        {
            return new CollectorHealthRecord();
        }
    }

    public static void Save(string healthPath, CollectorHealthRecord record)
    {
        try
        {
            string? dir = Path.GetDirectoryName(healthPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string temp = $"{healthPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(record, AiHidsConstants.JsonOptions) + Environment.NewLine, HashingHelper.Utf8NoBom);
            File.Move(temp, healthPath, overwrite: true);
        }
        catch
        {
            // Health recording must not fail collection.
        }
    }
}
