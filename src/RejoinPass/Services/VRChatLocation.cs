using System.Text.RegularExpressions;

namespace RejoinPass.Services;

/// <summary>Validates world and instance IDs and hides personal parts for the log.</summary>
public static partial class VRChatLocation
{
    private const int MaxInstanceIdLength = 512;

    // "wrld_" and a GUID
    [GeneratedRegex(@"^wrld_[0-9A-Za-z-]{1,64}\z")]
    private static partial Regex WorldIdRegex();

    // "12345~private(usr_...)~region(jp)~nonce(...)": a name, then "~tag" or "~tag(value)"
    [GeneratedRegex(@"^[A-Za-z0-9]+(~[A-Za-z]+(\([A-Za-z0-9_-]+\))?)*\z")]
    private static partial Regex InstanceIdRegex();

    // Owner and group IDs and the nonce
    [GeneratedRegex(@"\((?:usr|grp)_[^)]*\)|(?<=~nonce)\([^)]*\)")]
    private static partial Regex PrivatePartRegex();

    // User or group ID in any text
    [GeneratedRegex(@"\b(?:usr|grp)_[0-9A-Za-z-]+")]
    private static partial Regex PersonIdRegex();

    public static bool IsValidWorld(string? worldId) => worldId != null && WorldIdRegex().IsMatch(worldId);

    public static bool IsValid(string? worldId, string? instanceId) =>
        IsValidWorld(worldId)
        && instanceId is { Length: > 0 and <= MaxInstanceIdLength } && InstanceIdRegex().IsMatch(instanceId);

    /// <summary>"wrld_...:12345~region(jp)".</summary>
    public static string Combine(string worldId, string instanceId) => $"{worldId}:{instanceId}";

    /// <summary>Location for the log, with personal parts hidden.</summary>
    public static string ForLog(string worldId, string instanceId) => $"{worldId}:{PrivatePartRegex().Replace(instanceId, "(…)")}";

    /// <summary>Text for the log, with locations and IDs hidden.</summary>
    public static string Redact(string text) => PersonIdRegex().Replace(PrivatePartRegex().Replace(text, "(…)"), "…");
}
