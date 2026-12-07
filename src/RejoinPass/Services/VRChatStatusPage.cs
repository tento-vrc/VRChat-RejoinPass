using System.Text.Json;

namespace RejoinPass.Services;

/// <summary>What VRChat reports about its own services.</summary>
public enum ServiceHealth
{
    /// <summary>Nothing reported, or the page could not be read.</summary>
    Operational,

    /// <summary>Something the app depends on is unwell.</summary>
    Incident,
}

/// <summary>Reads VRChat's status page.</summary>
public static class VRChatStatusPage
{
    private const string SummaryUrl = "https://status.vrchat.com/api/v2/summary.json";

    private static readonly string[] Watched = ["API / Website", "Authentication / Login"];

    private static readonly HttpClient Http = CreateClient();

    public static async Task<ServiceHealth> CheckAsync()
    {
        try
        {
            var summary = await Http.GetByteArrayAsync(SummaryUrl).ConfigureAwait(false);
            using var document = JsonDocument.Parse(summary);
            var root = document.RootElement;
            var found = false;

            if (root.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Array)
            {
                foreach (var component in components.EnumerateArray())
                {
                    if (component.ValueKind != JsonValueKind.Object
                        || !component.TryGetProperty("name", out var name)
                        || Array.IndexOf(Watched, name.GetString()) < 0)
                    {
                        continue;
                    }

                    found = true;
                    if (component.TryGetProperty("status", out var status)
                        && status.GetString() is { } value
                        && !value.Equals("operational", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Write($"[VRChat] Status page: {name.GetString()} = {value}");
                        return ServiceHealth.Incident;
                    }
                }
            }

            if (found) return ServiceHealth.Operational;

            // Fall back to the overall indicator
            if (root.TryGetProperty("status", out var overall)
                && overall.TryGetProperty("indicator", out var indicator)
                && indicator.GetString() is { } level)
            {
                return level.Equals("none", StringComparison.OrdinalIgnoreCase) ? ServiceHealth.Operational : ServiceHealth.Incident;
            }

            return ServiceHealth.Operational;
        }
        catch (Exception ex)
        {
            Log.Write($"[VRChat] Could not read the status page: {ex.Message}");
            return ServiceHealth.Operational;
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 256 * 1024 };
        VRChatApiClient.Identify(client);
        return client;
    }
}
