using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LuServer.Core;
using Xunit;

namespace LuServer.Core.Tests;

/// <summary>
/// End-to-end integration test: boots the real Kestrel server on a random
/// localhost port and drives it with a simulated Android client that mirrors
/// com.lusystem.game.net.ServerLink + auth.Lxa (client-side logic re-implemented
/// here): hello → session → long-poll events → signature verification → ack →
/// status → catalog → request → admin approve (gift push) → item download →
/// notification with image. Admin operations go through the admin HTTP API.
/// </summary>
public class IntegrationTests : IAsyncLifetime
{
    private sealed class TestEnv : IDisposable
    {
        public string Root = "";
        public LuServerEngine Engine = null!;
        public Microsoft.Extensions.Hosting.IHost Host = null!;
        public HttpClient Http = null!;
        public int Port;
        public string Base => $"http://127.0.0.1:{Port}";

        public void Dispose()
        {
            try { Host.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token).GetAwaiter().GetResult(); }
            catch { }
            Host.Dispose();
            Http.Dispose();
            try { Directory.Delete(Root, true); } catch { }
        }
    }

    private TestEnv? _env;

    private static int FreePort()
    {
        var l = System.Net.Sockets.TcpListener.Create(0);
        l.Start();
        var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public Task InitializeAsync()
    {
        var env = new TestEnv
        {
            Root = Path.Combine(Path.GetTempPath(), "luserver-it-" + Guid.NewGuid().ToString("N"))
        };
        Directory.CreateDirectory(env.Root);

        // premium library with one item
        var itemDir = Path.Combine(env.Root, "PremiumLibrary", "neon-board");
        Directory.CreateDirectory(itemDir);
        File.WriteAllText(Path.Combine(itemDir, "meta.json"),
            """{"id":"neon-board","name":"Neon Board","type":"board_theme","version":2,"hotApply":true,"desc":"Neon glow skin v2"}""");
        File.WriteAllText(Path.Combine(itemDir, "item.obj"),
            """{"boardBg":"#101820","playerColors":["#ff2d55","#00e5ff","#ffd60a","#bf5af2"],"tokenShape":"hex","tokenGlow":true}""");
        // 1x1 PNG (red pixel)
        File.WriteAllBytes(Path.Combine(itemDir, "icon.png"),
            Convert.FromHexString("89504e470d0a1a0a0000000d4948445200000001000000010802000000907753de0000000c4944415478da63f8af1b0a0003b00182e89de30a0000000049454e44ae426082"));

        // notification image (distinct 1x1 PNG — cyan pixel)
        var imgPath = Path.Combine(env.Root, "notif-source.png");
        File.WriteAllBytes(imgPath,
            Convert.FromHexString("89504e470d0a1a0a0000000d4948445200000001000000010802000000907753de0000000c4944415478da636078fa1f0002cd01e554872a3f0000000049454e44ae426082"));

        var cfg = new ServerConfig
        {
            ApiPort = FreePort(),
            DataDir = Path.Combine(env.Root, "data"),
            PremiumDir = Path.Combine(env.Root, "PremiumLibrary"),
            AutostartTunnel = false,
            AdminToken = "test-admin-token",
            GithubToken = null
        };
        var cfgPath = Path.Combine(env.Root, "config.json");
        var engine = new LuServerEngine(cfg, cfgPath);
        var host = ApiServer.BuildHost(engine, cfg.ApiPort);
        host.StartAsync().GetAwaiter().GetResult();

        env.Engine = engine;
        env.Host = host;
        env.Port = cfg.ApiPort;
        env.Http = new HttpClient { BaseAddress = new Uri(env.Base), Timeout = TimeSpan.FromSeconds(40) };
        _env = env;
        _testImagePath = imgPath;
        return Task.CompletedTask;
    }

    private string _testImagePath = "";

    public Task DisposeAsync()
    {
        _env?.Dispose();
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------
    // Simulated Android client (mirrors ServerLink.kt / Lxa.kt client side)
    // ------------------------------------------------------------------

    private const string DevId = "it-device-1";

    private static string ClientHex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    private static byte[] ClientSha256(string s) => System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s));
    private static byte[] ClientHmac(byte[] key, string msg) =>
        new System.Security.Cryptography.HMACSHA256(key).ComputeHash(Encoding.UTF8.GetBytes(msg));

    private static string ClientLuKey() =>
        new string("83f6d5b49e2c71fa608d42b5e7c1a3f9".Reverse().ToArray()) +
        new string("c8a6f4192d7b0e5c3a68f4d92b7e1c0a".Reverse().ToArray());

    private static string ClientDaystamp(long ts) =>
        DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime.ToString("yyyyMMdd");

    private static async Task<JsonDocument> Post(HttpClient hc, string path, string json, string? session = null, string? auth = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (session != null) req.Headers.Add("X-LXA-Session", session);
        if (auth != null) req.Headers.Add("X-LXA-Auth", auth);
        using var resp = await hc.SendAsync(req);
        Assert.True(resp.IsSuccessStatusCode, $"{path} -> {(int)resp.StatusCode}");
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Client-style event verification: re-serialize payload in document order with org.json rules, HMAC it.</summary>
    private static bool ClientVerifyEvent(JsonElement envelope, string? devId)
    {
        try
        {
            var eid = envelope.GetProperty("eventId").ToString(); // AOSP getString coerces numbers via String.valueOf
            var type = envelope.GetProperty("type").GetString()!;
            var payloadEl = envelope.GetProperty("payload");
            var payload = ClientReserialize(payloadEl); // JSONObject.toString()
            var dev = devId ?? "*";
            var sig = envelope.GetProperty("sig").GetString()!;
            var expect = ClientHex(ClientHmac(ClientSha256("LXA-PUB|" + ClientLuKey()),
                $"LXA1|event|{eid}|{dev}|{type}|{payload}"));
            return string.Equals(sig, expect, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string ClientReserialize(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                var parts = new List<string>();
                foreach (var p in el.EnumerateObject())
                    parts.Add("\"" + ClientEscape(p.Name) + "\":" + ClientReserialize(p.Value));
                return "{" + string.Join(",", parts) + "}";
            case JsonValueKind.Array:
                return "[" + string.Join(",", el.EnumerateArray().Select(ClientReserialize)) + "]";
            case JsonValueKind.String:
                return "\"" + ClientEscape(el.GetString()!) + "\"";
            case JsonValueKind.Number:
                return el.GetRawText(); // integers only in payloads
            case JsonValueKind.True: return "true";
            case JsonValueKind.False: return "false";
            default: return "null";
        }
    }

    private static string ClientEscape(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': case '\\': case '/': sb.Append('\\').Append(c); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c <= 0x1F) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------
    // The flow
    // ------------------------------------------------------------------

    [Fact]
    public async Task FullDeviceFlow()
    {
        var env = _env!;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = ClientHex(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

        // --- hello with BAD auth → 401
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/hello")
        {
            Content = new StringContent(
                $$"""{"deviceId":"{{DevId}}","playerName":"Tester","deviceInfo":"Test|Android 15|app 1.0.0","ts":{{now}},"nonce":"{{nonce}}"}""",
                Encoding.UTF8, "application/json")
        })
        {
            req.Headers.Add("X-LXA-Auth", "deadbeef");
            using var resp = await env.Http.SendAsync(req);
            Assert.Equal(401, (int)resp.StatusCode);
        }

        // --- hello with GOOD auth (client-side computation)
        var kDev = ClientSha256("LXA-DEV|" + ClientLuKey() + "|" + ClientDaystamp(now));
        var helloAuth = ClientHex(ClientHmac(kDev, $"hello|LXA1|{DevId}|{now}|{nonce}"));
        using (var doc = await Post(env.Http, "/api/hello",
            $$"""{"deviceId":"{{DevId}}","playerName":"Tester","deviceInfo":"Test PC|Android 15|app 1.0.0","ts":{{now}},"nonce":"{{nonce}}"}""",
            auth: helloAuth))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var ts2 = doc.RootElement.GetProperty("ts2").GetInt64();
            var pid = doc.RootElement.GetProperty("serverPublicId").GetString()!;
            Assert.Equal(env.Engine.Config.ServerPublicId, pid);

            var session = DevId + ":" + ts2 + ":" + ClientHex(ClientHmac(
                ClientSha256("LXA-SES|" + ClientLuKey() + "|" + pid),
                $"session|LXA1|{DevId}|{ts2}"));
            _session = session;
        }

        // --- bad session rejected
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/events?deviceId=" + DevId + "&since=0"))
        {
            req.Headers.Add("X-LXA-Session", DevId + ":1:bad");
            using var resp = await env.Http.SendAsync(req);
            Assert.Equal(401, (int)resp.StatusCode);
        }

        // --- status update (marks online)
        using (await Post(env.Http, "/api/status",
            $$"""{"status":"in match: vs AI, 2 players","deviceId":"{{DevId}}","playerName":"Tester"}""",
            session: _session))
        { }

        // --- catalog (before any gift): neon-board not owned, not requested
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/premium/catalog"))
        {
            req.Headers.Add("X-LXA-Session", _session);
            using var resp = await env.Http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var items = doc.RootElement.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            var it = items[0];
            Assert.Equal("neon-board", it.GetProperty("itemId").GetString());
            Assert.Equal(2, it.GetProperty("version").GetInt32());
            Assert.False(it.GetProperty("owned").GetBoolean());
            Assert.False(it.GetProperty("requested").GetBoolean());
        }

        // --- request the item
        using (var doc = await Post(env.Http, "/api/premium/request", $$"""{"itemId":"neon-board"}""", session: _session))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // --- admin: notification WITH IMAGE to all active devices
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/admin/notify")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { title = "Season 3 starts / \"Lu Cup\" tonight", body = "Line1\nLine2 — enjoy! ★", all = true, imagePath = _testImagePath }),
                Encoding.UTF8, "application/json")
        })
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-admin-token");
            using var resp = await env.Http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        }

        // --- device long-poll receives the notification; verify signature client-style
        long notifEventId;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/events?deviceId=" + DevId + "&since=0"))
        {
            req.Headers.Add("X-LXA-Session", _session);
            using var resp = await env.Http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var events = doc.RootElement.GetProperty("events");
            Assert.True(events.GetArrayLength() >= 1, "expected the notification event");
            var notif = events.EnumerateArray().First(e => e.GetProperty("type").GetString() == "notification");

            Assert.True(ClientVerifyEvent(notif, DevId), "notification signature must verify client-side");
            var payload = notif.GetProperty("payload");
            Assert.Equal("Season 3 starts / \"Lu Cup\" tonight", payload.GetProperty("title").GetString());
            Assert.Equal("Line1\nLine2 — enjoy! ★", payload.GetProperty("body").GetString());
            Assert.StartsWith("/notifimg/", payload.GetProperty("imageUrl").GetString());
            notifEventId = notif.GetProperty("eventId").GetInt64();
        }

        // --- download the notification image WITH session headers
        string imageUrl;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/events?deviceId=" + DevId + "&since=0"))
        {
            req.Headers.Add("X-LXA-Session", _session);
            using var resp = await env.Http.SendAsync(req);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var notif = doc.RootElement.GetProperty("events").EnumerateArray()
                .First(e => e.GetProperty("type").GetString() == "notification");
            imageUrl = notif.GetProperty("payload").GetProperty("imageUrl").GetString()!;
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, imageUrl))
        {
            req.Headers.Add("X-LXA-Session", _session);
            using var resp = await env.Http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode, "image must be downloadable with session auth");
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            Assert.True(bytes.Length > 50);
            Assert.Equal(0x89, bytes[0]); // PNG magic
        }
        // ...and rejected WITHOUT session
        using (var resp = await env.Http.GetAsync(imageUrl))
        {
            Assert.Equal(401, (int)resp.StatusCode);
        }

        // --- ack the notification (client sends numeric ids)
        using (var doc = await Post(env.Http, "/api/ack",
            $$"""{"eventIds":[{{notifEventId}}]}""", session: _session))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // --- admin approves the request → grant event
        long requestId;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/admin/state"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-admin-token");
            using var resp = await env.Http.SendAsync(req);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var reqs = doc.RootElement.GetProperty("requests");
            Assert.Equal(1, reqs.GetArrayLength());
            Assert.Equal("pending", reqs[0].GetProperty("state").GetString());
            Assert.Equal("Tester", reqs[0].GetProperty("playerName").GetString());
            requestId = reqs[0].GetProperty("id").GetInt64();
        }
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"/admin/request/{requestId}/approve"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-admin-token");
            using var resp = await env.Http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        }

        // --- device receives the grant; signature verifies; downloads item.obj
        long grantId;
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/api/events?deviceId={DevId}&since={notifEventId}"))
        {
            req.Headers.Add("X-LXA-Session", _session);
            using var resp = await env.Http.SendAsync(req);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var events = doc.RootElement.GetProperty("events");
            Assert.True(events.GetArrayLength() >= 1);
            var grant = events.EnumerateArray().First(e => e.GetProperty("type").GetString() == "grant");
            Assert.True(ClientVerifyEvent(grant, DevId), "grant signature must verify client-side");
            var p = grant.GetProperty("payload");
            Assert.Equal("neon-board", p.GetProperty("itemId").GetString());
            Assert.Equal(2, p.GetProperty("version").GetInt32());
            Assert.True(p.GetProperty("hotApply").GetBoolean());
            Assert.Equal("/premium/neon-board/item.obj", p.GetProperty("objUrl").GetString());
            grantId = grant.GetProperty("eventId").GetInt64();
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/premium/neon-board/item.obj"))
        {
            req.Headers.Add("X-LXA-Session", _session);
            using var resp = await env.Http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
            var text = await resp.Content.ReadAsStringAsync();
            Assert.Contains("tokenShape", text);
        }
        // icon also downloadable
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/premium/neon-board/icon.png"))
        {
            req.Headers.Add("X-LXA-Session", _session);
            using var resp = await env.Http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
        }

        // --- catalog now shows owned
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/premium/catalog"))
        {
            req.Headers.Add("X-LXA-Session", _session);
            using var resp = await env.Http.SendAsync(req);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var it = doc.RootElement.GetProperty("items")[0];
            Assert.True(it.GetProperty("owned").GetBoolean());
        }

        // --- deny flow: request again then deny
        using (await Post(env.Http, "/api/premium/request", $$"""{"itemId":"neon-board"}""", session: _session)) { }
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/admin/state"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-admin-token");
            using var resp = await env.Http.SendAsync(req);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var pending = doc.RootElement.GetProperty("requests").EnumerateArray()
                .First(r => r.GetProperty("state").GetString() == "pending");
            using var denyReq = new HttpRequestMessage(HttpMethod.Post, $"/admin/request/{pending.GetProperty("id").GetInt64()}/deny");
            denyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-admin-token");
            using var denyResp = await env.Http.SendAsync(denyReq);
            Assert.True(denyResp.IsSuccessStatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/api/events?deviceId={DevId}&since={grantId}"))
        {
            req.Headers.Add("X-LXA-Session", _session);
            using var resp = await env.Http.SendAsync(req);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var denied = doc.RootElement.GetProperty("events").EnumerateArray()
                .FirstOrDefault(e => e.GetProperty("type").GetString() == "denied");
            Assert.Equal(JsonValueKind.Object, denied.ValueKind);
            Assert.True(ClientVerifyEvent(denied, DevId));
            Assert.Equal("Neon Board", denied.GetProperty("payload").GetProperty("name").GetString());
        }

        // --- gift to a specific device via admin API
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/admin/gift")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { itemId = "neon-board", deviceIds = new[] { DevId } }),
                Encoding.UTF8, "application/json")
        })
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-admin-token");
            using var resp = await env.Http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        }

        // --- admin state shows devices + history
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/admin/state"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-admin-token");
            using var resp = await env.Http.SendAsync(req);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var devices = doc.RootElement.GetProperty("devices");
            Assert.Equal(1, devices.GetArrayLength());
            var d = devices[0];
            Assert.Equal("Tester", d.GetProperty("playerName").GetString());
            Assert.True(d.GetProperty("online").GetBoolean());
            Assert.Equal("in match: vs AI, 2 players", d.GetProperty("status").GetString());
            var gifts = doc.RootElement.GetProperty("gifts");
            Assert.True(gifts.GetArrayLength() >= 2); // grant + gift
            var notifs = doc.RootElement.GetProperty("notifications");
            Assert.Equal(1, notifs.GetArrayLength());
        }

        // --- admin auth required
        using (var resp = await env.Http.GetAsync("/admin/state"))
        {
            Assert.Equal(401, (int)resp.StatusCode);
        }

        // --- tunnel.json dry-run: publisher writes the exact signed file
        var dryFile = Path.Combine(Path.GetTempPath(), "tunnel-dry-" + Guid.NewGuid().ToString("N") + ".json");
        env.Engine.Publisher.DryRunFile = dryFile;
        var published = await env.Engine.Publisher.PublishTunnelLinkAsync("https://dry-run.trycloudflare.com", env.Engine.Config.ServerPublicId);
        Assert.True(published);
        var tj = File.ReadAllText(dryFile);
        using (var doc = JsonDocument.Parse(tj))
        {
            var url = doc.RootElement.GetProperty("url").GetString()!;
            var pid2 = doc.RootElement.GetProperty("serverPublicId").GetString()!;
            var upd = doc.RootElement.GetProperty("updatedAt").GetInt64();
            var sig = doc.RootElement.GetProperty("sig").GetString()!;
            // client-side verification (Lxa.verifyTunnelJson mirror)
            var expect = ClientHex(ClientHmac(ClientSha256("LXA-PUB|" + ClientLuKey()),
                $"LXA1|tunnel|{url}|{pid2}|{upd}"));
            Assert.Equal(expect, sig.ToLowerInvariant());
        }
        File.Delete(dryFile);
    }

    private string? _session;
}
