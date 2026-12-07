using System.Text.Json.Serialization;
using RejoinPass.Services;

namespace RejoinPass.Models;

/// <summary>A record of a world (instance) you stayed in.</summary>
public sealed class WorldVisit
{
    public string WorldId { get; set; } = "";

    /// <summary>The instance string after the colon, such as "12345~region(jp)".</summary>
    public string InstanceId { get; set; } = "";

    public string WorldName { get; set; } = "";

    public DateTimeOffset JoinedAt { get; set; }

    /// <summary>When the world was left (shown as the last visit).</summary>
    public DateTimeOffset LeftAt { get; set; }

    public string? ThumbnailPath { get; set; }

    [JsonIgnore]
    public string Location => VRChatLocation.Combine(WorldId, InstanceId);

    /// <summary>The name to show (the world ID while the name is unknown).</summary>
    [JsonIgnore]
    public string DisplayName => DisplayFormat.WorldNameOrId(WorldName, WorldId);

    [JsonIgnore]
    public string VisitKey => $"{WorldId}|{JoinedAt.ToUnixTimeSeconds()}";

    public WorldVisit Clone() => (WorldVisit)MemberwiseClone();
}

/// <summary>A world that is never saved.</summary>
public sealed class ExcludedWorld
{
    public string WorldId { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>The world you are in now.</summary>
public sealed record CurrentWorld(string WorldId, string InstanceId, string WorldName, DateTimeOffset JoinedAt)
{
    public string Location => VRChatLocation.Combine(WorldId, InstanceId);
}
