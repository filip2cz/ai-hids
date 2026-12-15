using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiHids.Core.Security;

public sealed class HostIdentityDocument
{
    [JsonPropertyName("host_id")]
    public string HostId { get; set; } = string.Empty;

    [JsonPropertyName("created_at_utc")]
    public string CreatedAtUtc { get; set; } = string.Empty;
}

public static class HostIdentityProvider
{
    public static string GetOrCreateHostId(string hostIdentityPath)
    {
        try
        {
            if (File.Exists(hostIdentityPath))
            {
                string json = File.ReadAllText(hostIdentityPath);
                HostIdentityDocument? existing = JsonSerializer.Deserialize<HostIdentityDocument>(json, AiHidsConstants.JsonOptions);
                if (existing is not null && !string.IsNullOrWhiteSpace(existing.HostId))
                {
                    return existing.HostId;
                }
            }
        }
        catch
        {
            // Fall through to regenerate if unreadable/corrupt, or ephemeral fallback if directory is read-only.
        }

        string newHostId = $"hids-{Guid.NewGuid():N}";
        try
        {
            string? dir = Path.GetDirectoryName(hostIdentityPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var doc = new HostIdentityDocument
            {
                HostId = newHostId,
                CreatedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
            };
            string temp = $"{hostIdentityPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(doc, AiHidsConstants.JsonOptions) + Environment.NewLine, new System.Text.UTF8Encoding(false));
            File.Move(temp, hostIdentityPath, overwrite: true);
        }
        catch
        {
            // If running unprivileged without write access to ProgramData/state, return session-ephemeral ID.
        }

        return newHostId;
    }
}
