using System.Text.Json.Serialization;

namespace LuServer.Core;

public sealed class Device
{
    public string DeviceId { get; set; } = "";
    public string PlayerName { get; set; } = "Player";
    public string DeviceInfo { get; set; } = "";
    public string Status { get; set; } = "idle";
    public long FirstSeen { get; set; }
    public long LastSeen { get; set; }
    public long LastStatusTs { get; set; }
    public long SessionTs2 { get; set; }          // 0 = no live session
    public bool SessionValid { get; set; }
    [JsonIgnore] public object? Tag;
    public bool Online => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - LastSeen < 90_000;
    public string OnlineText => Online ? "Online"
        : LastSeen == 0 ? "Never seen" : $"Seen {(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - LastSeen) / 60000}m ago";
}

public sealed class PendingEvent
{
    public long NumericId { get; set; }            // per-device monotonic cursor
    public string EventId { get; set; } = "";
    public string? DeviceId { get; set; }
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "";      // org.json canonical, sig covers this exact string
    public long Ts { get; set; }
    public string Envelope { get; set; } = "";     // prebuilt signed envelope
    public bool Acked { get; set; }
}

public sealed class PremiumRequest
{
    public long Id { get; set; }
    public string DeviceId { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string ItemName { get; set; } = "";
    public long Ts { get; set; }
    public string State { get; set; } = "pending"; // pending | approved | denied
}

public sealed class GiftRecord
{
    public long Id { get; set; }
    public string ItemId { get; set; } = "";
    public string ItemName { get; set; } = "";
    public List<string> DeviceIds { get; set; } = new();
    public bool AllDevices { get; set; }
    public long Ts { get; set; }
    public string Kind { get; set; } = "gift";     // gift | grant (request approval)
}

public sealed class NotificationRecord
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? ImagePath { get; set; }         // /notifimg/<file> served path
    public List<string> DeviceIds { get; set; } = new();
    public bool AllDevices { get; set; }
    public long Ts { get; set; }
    public List<string> DeliveredTo { get; set; } = new();
}
