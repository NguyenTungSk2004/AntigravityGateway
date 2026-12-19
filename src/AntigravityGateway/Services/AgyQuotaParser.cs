using System.Text.Json;
using AntigravityGateway.Models;

namespace AntigravityGateway.Services;

public static class AgyQuotaParser
{
    public static AgyWorkerQuotaSnapshot Parse(string workerId, string jsonOutput, DateTimeOffset fetchedAt)
    {
        if (string.IsNullOrWhiteSpace(jsonOutput))
        {
            return Unavailable(workerId, fetchedAt, "Empty output from agy usage.");
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonOutput);
            var root = doc.RootElement;

            // agy usage --json wraps data inside { command: { name: "usage", data: { description, groups } } }
            JsonElement data = root;
            if (root.TryGetProperty("command", out var cmd) &&
                cmd.ValueKind == JsonValueKind.Object &&
                cmd.TryGetProperty("data", out var cmdData) &&
                cmdData.ValueKind == JsonValueKind.Object)
            {
                data = cmdData;
            }
            else if (root.TryGetProperty("data", out var directData) &&
                     directData.ValueKind == JsonValueKind.Object)
            {
                data = directData;
            }

            var description = data.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String
                ? descProp.GetString()
                : null;

            var groups = new List<AgyQuotaGroup>();
            if (data.TryGetProperty("groups", out var groupsEl) && groupsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in groupsEl.EnumerateArray())
                {
                    if (g.ValueKind != JsonValueKind.Object) continue;
                    var groupName = GetString(g, "name") ?? "Unknown";
                    var groupDesc = GetString(g, "description");
                    var buckets = new List<AgyQuotaBucket>();

                    if (g.TryGetProperty("buckets", out var bucketsEl) && bucketsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var b in bucketsEl.EnumerateArray())
                        {
                            if (b.ValueKind != JsonValueKind.Object) continue;
                            var id = GetString(b, "id") ?? string.Empty;
                            var name = GetString(b, "name") ?? id;
                            var window = GetString(b, "window") ?? string.Empty;
                            var bucketDesc = GetString(b, "description");
                            var fraction = b.TryGetProperty("remaining_fraction", out var fracEl) && fracEl.ValueKind == JsonValueKind.Number
                                ? Math.Clamp(fracEl.GetDouble(), 0.0, 1.0)
                                : 0.0;
                            var percent = Math.Round(fraction * 100.0, 2);

                            DateTimeOffset? resetTime = null;
                            var resetRaw = GetString(b, "reset_time");
                            if (!string.IsNullOrWhiteSpace(resetRaw) &&
                                DateTimeOffset.TryParse(resetRaw, out var parsedReset))
                            {
                                resetTime = parsedReset;
                            }

                            buckets.Add(new AgyQuotaBucket(id, name, window, fraction, percent, resetTime, bucketDesc));
                        }
                    }

                    groups.Add(new AgyQuotaGroup(groupName, groupDesc, buckets));
                }
            }

            if (groups.Count == 0)
            {
                var err = GetString(root, "error") ?? GetString(root, "message") ?? "No quota groups returned by agy usage.";
                return Unavailable(workerId, fetchedAt, err);
            }

            return new AgyWorkerQuotaSnapshot(workerId, Available: true, FetchedAt: fetchedAt, Description: description, Groups: groups);
        }
        catch (JsonException ex)
        {
            return Unavailable(workerId, fetchedAt, $"Failed to parse agy usage JSON: {ex.Message}");
        }
    }

    public static AgyWorkerQuotaSnapshot Unavailable(string workerId, DateTimeOffset fetchedAt, string error) =>
        new(workerId, Available: false, FetchedAt: fetchedAt, Description: null, Groups: [], Error: error);

    private static string? GetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
