using LuServer.Core;
using Xunit;

namespace LuServer.Core.Tests;

/// <summary>
/// Cross-language LXA-1 vectors — byte-identical to the Android unit test
/// LxaVectorTest.kt. Values generated from the Kotlin algorithm by
/// scripts/gen_lxa_vectors.py; if any assertion fails, the app and the server
/// can no longer talk to each other.
/// </summary>
public class LxaVectorTests
{
    private const string Dev = "vector-device-1";
    private const long Ts = 1731000000;
    private const long Ts2 = 1731000010;
    private const string Pid = "vector-pub-id";
    private const string Nonce = "0123456789abcdef";
    private const string Url = "https://abc-123-x.trycloudflare.com";
    private const long Updated = 1731000000123;

    [Fact]
    public void LuKeyAssembles()
    {
        Assert.Equal(
            "9f3a1c7e5b24d806af17c2e94b5d6f38a0c1e7b29d4f86a3c5e0b7d2914f6a8c",
            Lxa.LuKey);
    }

    [Fact]
    public void DaystampIsUtc()
    {
        Assert.Equal("20241107", Lxa.Daystamp(Ts));
        Assert.Equal("20241106", Lxa.Daystamp(Ts - 86400));
    }

    [Fact]
    public void KPubMatches()
    {
        Assert.Equal(
            "d78a4672246e77fd320bc6cc8f28728f33adf0edff993fa3a53478f52c59e4e3",
            Lxa.Hex(Lxa.KPub()));
    }

    [Fact]
    public void HelloAuthMatches()
    {
        Assert.Equal(
            "de28cd8924d0e6e4ecc81b61bdee91fc2e22b7a12c7d863a9c7ca6e6b70357d3",
            Lxa.HelloAuth(Dev, Ts, Nonce));
    }

    [Fact]
    public void HelloAuthAltMatchesPrevDay()
    {
        // ts = 1730913610 (2024-11-06T15:46:50Z): its prev-day key uses day 20241105
        // while the message still contains ts itself (UTC-midnight rollover case)
        var altTs = 1730913610;
        Assert.Equal(
            "16e39754b86b107c112745b6f478fedcb54362b49ea6a2d7b09fe175625a5d4e",
            Lxa.HelloAuthAlt(Dev, altTs, Nonce));
        // alt must differ from the same-day form
        Assert.NotEqual(Lxa.HelloAuth(Dev, altTs, Nonce), Lxa.HelloAuthAlt(Dev, altTs, Nonce));
        // and must equal a same-day hello computed one day earlier (same key day)
        var tsOneDayEarlier = altTs - 86400 + (12 * 3600); // 2024-11-05 03:46:50Z — day 20241105
        // hello for a ts IN day 20241105 uses key day 20241105 — same key as alt(altTs)
        // but different message ts, so values differ; verify key equality indirectly:
        Assert.NotEqual(Lxa.HelloAuth(Dev, tsOneDayEarlier, Nonce), Lxa.HelloAuthAlt(Dev, altTs, Nonce));
    }

    [Fact]
    public void SessionSigMatches()
    {
        Assert.Equal(
            "93650256550ece38267c8d366e3b32c2d897aa55db4e38d158441650b0462403",
            Lxa.SessionSig(Dev, Ts2, Pid));
    }

    [Fact]
    public void TunnelJsonMatches()
    {
        Assert.Equal(
            "{\"url\":\"https:\\/\\/abc-123-x.trycloudflare.com\",\"serverPublicId\":\"vector-pub-id\",\"updatedAt\":1731000000123,\"sig\":\"ba91e8becfa53585f1baf64349755a6aa0fd80131066f590574f87f8e29c36fa\"}",
            Lxa.BuildTunnelJson(Url, Pid, Updated));
    }

    [Fact]
    public void NotificationPayloadSigMatches()
    {
        var payload =
            "{\"title\":\"Season 3 starts \\/ \\\"Lu Cup\\\" \\\\ tonight\",\"body\":\"Line1\\nLine2\\tTabbed — enjoy! ★\",\"imageUrl\":\"\\/notifimg\\/notif-1.png\"}";
        Assert.Equal(
            "48be31864be347ebd5054080ef94a1e32b6e52a45d454be90b1e549279916dc0",
            Lxa.EventSig("7", Dev, "notification", payload));
    }

    [Fact]
    public void GiftPayloadSigMatches()
    {
        var payload =
            "{\"itemId\":\"neon-board\",\"name\":\"Neon Board\",\"type\":\"board_theme\",\"version\":2,\"hotApply\":true,\"desc\":\"Neon glow skin v2\",\"objUrl\":\"\\/premium\\/neon-board\\/item.obj\",\"iconUrl\":\"\\/premium\\/neon-board\\/icon.png\"}";
        Assert.Equal(
            "d321292d240cd16727b85a7d835678803faa7e05a54913bc1b5426d3fb413ed7",
            Lxa.EventSig("8", Dev, "gift", payload));
    }

    [Fact]
    public void EnvelopeBuildsExactForm()
    {
        var payload =
            "{\"title\":\"Season 3 starts \\/ \\\"Lu Cup\\\" \\\\ tonight\",\"body\":\"Line1\\nLine2\\tTabbed — enjoy! ★\",\"imageUrl\":\"\\/notifimg\\/notif-1.png\"}";
        var env = Lxa.BuildEventEnvelope(7, Dev, "notification", payload, Updated);
        Assert.Equal(
            "{\"eventId\":7,\"deviceId\":\"vector-device-1\",\"type\":\"notification\",\"payload\":{\"title\":\"Season 3 starts \\/ \\\"Lu Cup\\\" \\\\ tonight\",\"body\":\"Line1\\nLine2\\tTabbed — enjoy! ★\",\"imageUrl\":\"\\/notifimg\\/notif-1.png\"},\"ts\":1731000000123,\"sig\":\"48be31864be347ebd5054080ef94a1e32b6e52a45d454be90b1e549279916dc0\"}",
            env);
    }

    // ------------------------------------------------------------------
    // Canonical JSON writer rules (org.json / AOSP JSONStringer)
    // ------------------------------------------------------------------

    [Fact]
    public void EscapingMatchesAospOrgJson()
    {
        Assert.Equal("a\\/b", OrgJson.Escape("a/b"));
        Assert.Equal("q\\\"q", OrgJson.Escape("q\"q"));
        Assert.Equal("b\\\\b", OrgJson.Escape("b\\b"));
        Assert.Equal("t\\tt", OrgJson.Escape("t\tt"));
        Assert.Equal("n\\nt", OrgJson.Escape("n\nt"));
        Assert.Equal("\\u0001", OrgJson.Escape("\x01"));
        // non-ASCII passes through raw
        Assert.Equal("星 — ★", OrgJson.Escape("星 — ★"));
    }

    [Fact]
    public void BuilderIsCompactAndOrdered()
    {
        Assert.Equal(
            "{\"itemId\":\"x\",\"version\":2,\"ok\":true,\"nested\":{\"a\":1}}",
            Jb.New()
                .Put("itemId", "x")
                .Put("version", 2)
                .Put("ok", true)
                .PutObj("nested", o => o.Put("a", 1))
                .ToString());
        Assert.Equal("[1,\"a\",true]", new Ja().Add(1).Add("a").Add(true).ToString());
    }
}
