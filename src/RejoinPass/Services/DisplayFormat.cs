using System.Globalization;
using System.Text.RegularExpressions;
using RejoinPass.Localization;

namespace RejoinPass.Services;

public static partial class DisplayFormat
{
    [GeneratedRegex(@"~region\((?<region>[a-z]+)\)")]
    private static partial Regex RegionRegex();

    [GeneratedRegex(@"~groupAccessType\((?<type>[a-z]+)\)")]
    private static partial Regex GroupAccessRegex();

    /// <summary>Builds a description such as "Invite+ · JP" from an instance string.</summary>
    public static string DescribeInstance(string instanceId)
    {
        string access;
        if (instanceId.Contains("~hidden(", StringComparison.Ordinal)) access = L.Get("Instance_FriendsPlus");
        else if (instanceId.Contains("~friends(", StringComparison.Ordinal)) access = L.Get("Instance_Friends");
        else if (instanceId.Contains("~private(", StringComparison.Ordinal))
            access = instanceId.Contains("~canRequestInvite", StringComparison.Ordinal) ? L.Get("Instance_InvitePlus") : L.Get("Instance_Invite");
        else if (instanceId.Contains("~group(", StringComparison.Ordinal))
        {
            access = GroupAccessRegex().Match(instanceId).Groups["type"].Value switch
            {
                "public" => L.Get("Instance_GroupPublic"),
                "plus" => L.Get("Instance_GroupPlus"),
                _ => L.Get("Instance_Group"),
            };
        }
        else access = L.Get("Instance_Public");

        var region = RegionRegex().Match(instanceId);
        var regionText = region.Success ? region.Groups["region"].Value.ToUpperInvariant() : "US";
        return $"{access} · {regionText}";
    }

    /// <summary>Last visit time: "Today 21:55", "Yesterday 21:55", "9/27 21:55" (wording depends on the language).</summary>
    public static string FormatVisitTime(DateTimeOffset time)
    {
        var local = time.ToLocalTime().DateTime;
        var today = DateTime.Today;
        var clock = local.ToString("H:mm", CultureInfo.InvariantCulture);
        if (local.Date == today) return L.Format("Time_Today", clock);
        if (local.Date == today.AddDays(-1)) return L.Format("Time_Yesterday", clock);
        if (local.Year == today.Year) return L.Format("Time_Date", local.Month, local.Day, clock);
        return L.Format("Time_DateYear", local.Year, local.Month, local.Day, clock);
    }

    public static string FormatRelative(DateTimeOffset time)
    {
        var span = DateTimeOffset.Now - time;
        if (span < TimeSpan.FromMinutes(1)) return L.Get("Time_JustNow");
        if (span < TimeSpan.FromHours(1)) return L.Format("Time_MinutesAgo", (int)span.TotalMinutes);
        if (span < TimeSpan.FromDays(1)) return L.Format("Time_HoursAgo", (int)span.TotalHours);
        return L.Format("Time_DaysAgo", (int)span.TotalDays);
    }

    public static string WorldNameOrId(string name, string worldId) => string.IsNullOrWhiteSpace(name) ? worldId : name;

    [GeneratedRegex(@"wrld_[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex WorldIdRegex();

    /// <summary>Extracts a world ID from a world ID or a world URL.</summary>
    public static string? ExtractWorldId(string text)
    {
        var match = WorldIdRegex().Match(text ?? "");
        return match.Success ? match.Value : null;
    }
}
