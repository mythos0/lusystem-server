using System.Security.Cryptography;
using System.Text;

namespace LuServer.Core;

/// <summary>
/// LXA-1 — passwordless custom auth between the LuSystem Android app and this
/// server. Byte-for-byte mirror of the client implementation in
/// lusystem/android/app/src/main/java/com/lusystem/game/auth/Lxa.kt — both sides
/// must produce identical HMACs; cross-language vectors are pinned in
/// LuServer.Core.Tests/LxaVectorTests.cs and in the Android unit tests.
/// </summary>
public static class Lxa
{
    public const string Version = "LXA1";

    // LuKey, stored lightly obfuscated (reversed halves), reassembled at runtime.
    private const string A = "83f6d5b49e2c71fa608d42b5e7c1a3f9";
    private const string B = "c8a6f4192d7b0e5c3a68f4d92b7e1c0a";

    public static readonly string LuKey = new string(A.Reverse().ToArray()) + new string(B.Reverse().ToArray());

    public static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    public static byte[] Sha256(string s) => SHA256.HashData(Encoding.UTF8.GetBytes(s));

    public static byte[] Hmac(byte[] key, string msg)
    {
        using var mac = new HMACSHA256(key);
        return mac.ComputeHash(Encoding.UTF8.GetBytes(msg));
    }

    /// <summary>UTC YYYYMMDD of a unix-seconds timestamp (matches Kotlin daystamp).</summary>
    public static string Daystamp(long tsSeconds)
    {
        var t = DateTimeOffset.FromUnixTimeSeconds(tsSeconds).UtcDateTime;
        return $"{t.Year:D4}{t.Month:D2}{t.Day:D2}";
    }

    public static byte[] KPub() => Sha256("LXA-PUB|" + LuKey);

    public static byte[] KDev(string deviceId, long ts, bool prevDay = false)
    {
        var day = Daystamp(prevDay ? ts - 86400L : ts);
        return Sha256("LXA-DEV|" + LuKey + "|" + day);
    }

    public static byte[] KSes(string serverPublicId) => Sha256("LXA-SES|" + LuKey + "|" + serverPublicId);

    /// <summary>Expected X-LXA-Auth value for /api/hello (today, and yesterday for UTC rollover).</summary>
    public static string HelloAuth(string deviceId, long ts, string nonce) =>
        Hex(Hmac(KDev(deviceId, ts), $"hello|{Version}|{deviceId}|{ts}|{nonce}"));

    public static string HelloAuthAlt(string deviceId, long ts, string nonce) =>
        Hex(Hmac(KDev(deviceId, ts, prevDay: true), $"hello|{Version}|{deviceId}|{ts}|{nonce}"));

    public static string SessionSig(string deviceId, long ts2, string serverPublicId) =>
        Hex(Hmac(KSes(serverPublicId), $"session|{Version}|{deviceId}|{ts2}"));

    // -------------------------------------------------------------------
    // tunnel.json (published to the game repo so apps can find this server)
    // -------------------------------------------------------------------

    public static string TunnelSig(string url, string serverPublicId, long updatedAt) =>
        Hex(Hmac(KPub(), $"{Version}|tunnel|{url}|{serverPublicId}|{updatedAt}"));

    /// <summary>Builds the signed tunnel.json body (exact field order the client reads).</summary>
    public static string BuildTunnelJson(string url, string serverPublicId, long updatedAtMs) =>
        "{\"url\":\"" + OrgJson.Escape(url) + "\",\"serverPublicId\":\"" + OrgJson.Escape(serverPublicId) +
        "\",\"updatedAt\":" + updatedAtMs + ",\"sig\":\"" + TunnelSig(url, serverPublicId, updatedAtMs) + "\"}";

    // -------------------------------------------------------------------
    // Signed push events (gifts, notifications, grants, denials)
    // -------------------------------------------------------------------

    public static string EventSig(string eventId, string? deviceId, string type, string payload) =>
        Hex(Hmac(KPub(), $"{Version}|event|{eventId}|{deviceId ?? "*"}|{type}|{payload}"));

    /// <summary>
    /// Builds the exact envelope the Android client verifies:
    /// {eventId, deviceId?, type, payload, ts, sig}.
    /// eventId is a JSON NUMBER (client acks via optLong and reads its string form
    /// via getString — org.json coerces a numeric 5 to "5", which is the sig input).
    /// sig covers the payload exactly as the client re-serializes it with org.json
    /// (compact, ordered).
    /// </summary>
    public static string BuildEventEnvelope(long eventId, string? deviceId, string type, string payload, long tsMs)
    {
        var eid = eventId.ToString();
        var sb = new StringBuilder(256 + payload.Length);
        sb.Append("{\"eventId\":").Append(eid);
        if (deviceId != null)
            sb.Append(",\"deviceId\":\"").Append(OrgJson.Escape(deviceId)).Append("\"");
        sb.Append(",\"type\":\"").Append(OrgJson.Escape(type)).Append("\"");
        sb.Append(",\"payload\":").Append(payload);
        sb.Append(",\"ts\":").Append(tsMs);
        sb.Append(",\"sig\":\"").Append(EventSig(eid, deviceId, type, payload)).Append("\"}");
        return sb.ToString();
    }
}
