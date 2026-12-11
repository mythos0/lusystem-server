using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LuServer.Core;

/// <summary>
/// Kestrel host exposing:
///  - device API (/api/hello, /api/events long-poll, /api/ack, /api/status,
///    /api/premium/catalog, /api/premium/request, /premium/{item}/{file}, /notifimg/{file})
///  - admin API (Bearer adminToken): /admin/state, /admin/notify, /admin/gift,
///    /admin/request/{id}/approve|deny, /admin/catalog/refresh, /admin/logs
/// </summary>
public static class ApiServer
{
    public static IHost BuildHost(LuServerEngine engine, int port, CancellationToken ct = default)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();

        // ---------------- unauthenticated ----------------
        app.MapGet("/api/ping", () => Results.Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["game"] = "lusystem",
            ["proto"] = 1,
            ["name"] = engine.Config.ServerName
        }));

        // ---------------- device API (LXA-1) ----------------

        app.MapPost("/api/hello", async (HttpRequest req) =>
        {
            var body = await ParseBody(req);
            var deviceId = Str(body, "deviceId") ?? "";
            var playerName = Str(body, "playerName", "Player") ?? "Player";
            var deviceInfo = Str(body, "deviceInfo", "") ?? "";
            var ts = Long(body, "ts");
            var nonce = Str(body, "nonce") ?? "";
            var auth = req.Headers["X-LXA-Auth"].FirstOrDefault() ?? "";
            var r = engine.Hello(deviceId, ts, nonce, auth, playerName, deviceInfo);
            if (!r.Ok) return Results.Json(new { ok = false, error = r.Error }, statusCode: 401);
            return Results.Json(new { ok = true, ts2 = r.Ts2, serverPublicId = r.ServerPublicId });
        });

        app.MapGet("/api/events", async (HttpRequest req, CancellationToken reqCt) =>
        {
            if (!engine.ValidateSession(req.Headers["X-LXA-Session"].FirstOrDefault()))
                return Results.Json(new { ok = false, error = "bad session" }, statusCode: 401);

            var deviceId = req.Query["deviceId"].FirstOrDefault() ?? SessionDeviceId(req);
            var since = long.TryParse(req.Query["since"].FirstOrDefault(), out var s) ? s : 0;
            var events = await engine.Registry.PollAsync(deviceId, since, 25_000, reqCt);

            var sb = new System.Text.StringBuilder(256);
            sb.Append("{\"ok\":true,\"events\":[");
            for (var i = 0; i < events.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(events[i].Envelope);
            }
            sb.Append("]}");
            return Results.Text(sb.ToString(), "application/json");
        });

        app.MapPost("/api/ack", async (HttpRequest req) =>
        {
            if (!engine.ValidateSession(req.Headers["X-LXA-Session"].FirstOrDefault()))
                return Results.Json(new { ok = false, error = "bad session" }, statusCode: 401);
            var deviceId = SessionDeviceId(req);
            var body = await ParseBody(req);
            var ids = new List<long>();
            if (body != null && body.TryGetValue("eventIds", out var el) && el.ValueKind == JsonValueKind.Array)
                foreach (var v in el.EnumerateArray())
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var id)) ids.Add(id);
            engine.Registry.Ack(deviceId, ids);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/status", async (HttpRequest req) =>
        {
            if (!engine.ValidateSession(req.Headers["X-LXA-Session"].FirstOrDefault()))
                return Results.Json(new { ok = false, error = "bad session" }, statusCode: 401);
            var deviceId = SessionDeviceId(req);
            var body = await ParseBody(req);
            var status = (Str(body, "status", "idle") ?? "idle").Truncate(200);
            var name = Str(body, "playerName", null);
            engine.Registry.SetStatus(deviceId, status);
            if (name != null) engine.Registry.Touch(deviceId, name, "");
            return Results.Json(new { ok = true });
        });

        app.MapGet("/api/premium/catalog", (HttpRequest req) =>
        {
            if (!engine.ValidateSession(req.Headers["X-LXA-Session"].FirstOrDefault()))
                return Results.Json(new { ok = false, error = "bad session" }, statusCode: 401);
            var deviceId = SessionDeviceId(req);
            var json = engine.Catalog.BuildCatalogJson(engine.Registry, deviceId, engine.PendingItemsFor(deviceId));
            return Results.Text(json, "application/json");
        });

        app.MapPost("/api/premium/request", async (HttpRequest req) =>
        {
            if (!engine.ValidateSession(req.Headers["X-LXA-Session"].FirstOrDefault()))
                return Results.Json(new { ok = false, error = "bad session" }, statusCode: 401);
            var deviceId = SessionDeviceId(req);
            var body = await ParseBody(req);
            var itemId = Str(body, "itemId");
            if (string.IsNullOrWhiteSpace(itemId))
                return Results.Json(new { ok = false, error = "itemId required" }, statusCode: 400);
            var (ok, msg) = engine.RequestItem(deviceId, itemId);
            return Results.Json(new { ok, message = msg }, statusCode: ok ? 200 : 404);
        });

        // premium item files (session-authenticated static)
        app.MapGet("/premium/{itemId}/{file}", (HttpRequest req, string itemId, string file) =>
        {
            if (!engine.ValidateSession(req.Headers["X-LXA-Session"].FirstOrDefault()))
                return Results.Json(new { ok = false, error = "bad session" }, statusCode: 401);
            var item = engine.Catalog.ById(itemId);
            if (item == null) return Results.NotFound();
            var path = Path.Combine(item.DirPath, Path.GetFileName(file));
            if (!File.Exists(path)) return Results.NotFound();
            return Results.File(path, file.EndsWith(".png") ? "image/png" : "application/octet-stream");
        });

        // notification images (session-authenticated static)
        app.MapGet("/notifimg/{file}", (HttpRequest req, string file) =>
        {
            if (!engine.ValidateSession(req.Headers["X-LXA-Session"].FirstOrDefault()))
                return Results.Json(new { ok = false, error = "bad session" }, statusCode: 401);
            var path = Path.Combine(engine.NotifImgDir, Path.GetFileName(file));
            if (!File.Exists(path)) return Results.NotFound();
            return Results.File(path, file.EndsWith(".png") ? "image/png" : "image/jpeg");
        });

        // ---------------- admin API (Bearer token) ----------------

        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/admin"))
            {
                var auth = ctx.Request.Headers.Authorization.FirstOrDefault() ?? "";
                var token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? auth["Bearer ".Length..].Trim() : "";
                if (token != engine.Config.AdminToken)
                {
                    ctx.Response.StatusCode = 401;
                    await ctx.Response.WriteAsync("{\"ok\":false,\"error\":\"bad admin token\"}");
                    return;
                }
            }
            await next();
        });

        app.MapGet("/admin/state", () => Results.Text(engine.StateJson(), "application/json"));

        app.MapGet("/admin/logs", () => Results.Json(new { ok = true, logs = engine.LogsTail(300) }));

        app.MapPost("/admin/notify", async (HttpRequest req) =>
        {
            var b = await ParseBody(req);
            var title = Str(b, "title", "LuServer") ?? "LuServer";
            var body = Str(b, "body", "") ?? "";
            var image = Str(b, "imagePath", null); // local file on the server PC
            bool all = b != null && b.TryGetValue("all", out var allEl) && allEl.ValueKind == JsonValueKind.True;
            var deviceIds = StrList(b, "deviceIds");
            if (!all && deviceIds.Count == 0)
                return Results.Json(new { ok = false, error = "audience required: all=true or deviceIds[]" }, statusCode: 400);
            var rec = engine.Notify(title, body, image, all, deviceIds);
            return Results.Json(new { ok = true, id = rec.Id, sentTo = rec.DeviceIds });
        });

        app.MapPost("/admin/gift", async (HttpRequest req) =>
        {
            var b = await ParseBody(req);
            var itemId = Str(b, "itemId");
            if (string.IsNullOrWhiteSpace(itemId))
                return Results.Json(new { ok = false, error = "itemId required" }, statusCode: 400);
            bool all = b != null && b.TryGetValue("all", out var allEl) && allEl.ValueKind == JsonValueKind.True;
            var deviceIds = StrList(b, "deviceIds");
            var (ok, msg, rec) = engine.Gift(itemId, all, deviceIds);
            return Results.Json(new { ok, message = msg, id = rec?.Id }, statusCode: ok ? 200 : 400);
        });

        app.MapPost("/admin/request/{id}/{action}", (long id, string action) =>
        {
            var (ok, msg) = action switch
            {
                "approve" => engine.ApproveRequest(id),
                "deny" => engine.DenyRequest(id),
                _ => (false, "unknown action")
            };
            return Results.Json(new { ok, message = msg }, statusCode: ok ? 200 : 400);
        });

        app.MapPost("/admin/catalog/refresh", () =>
        {
            engine.CatalogChanged();
            return Results.Json(new { ok = true });
        });

        app.MapPost("/admin/tunnel/{action}", (string action) =>
        {
            switch (action)
            {
                case "start": engine.StartTunnel(); return Results.Json(new { ok = true });
                case "stop": engine.StopTunnel(); return Results.Json(new { ok = true });
                default: return Results.Json(new { ok = false, error = "unknown action" }, statusCode: 400);
            }
        });

        return app;
    }

    // ---------------- helpers ----------------

    private static string SessionDeviceId(HttpRequest req)
    {
        var header = req.Headers["X-LXA-Session"].FirstOrDefault() ?? "";
        return header.Split(':').FirstOrDefault() ?? "";
    }

    private static async Task<Dictionary<string, JsonElement>?> ParseBody(HttpRequest req)
    {
        try
        {
            if (req.ContentLength is null or 0) return new Dictionary<string, JsonElement>();
            using var bodyReader = new StreamReader(req.Body);
            var text = await bodyReader.ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, JsonElement>();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            // Clone() detaches elements from the disposed document
            return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        }
        catch
        {
            return null;
        }
    }

    private static string? Str(Dictionary<string, JsonElement>? b, string key, string? def = null)
    {
        if (b != null && b.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        return def;
    }
    private static long Long(Dictionary<string, JsonElement>? b, string key, long def = 0)
    {
        if (b != null && b.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v))
            return v;
        return def;
    }

    private static List<string> StrList(Dictionary<string, JsonElement>? b, string key)
    {
        var result = new List<string>();
        if (b != null && b.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.Array)
            foreach (var v in el.EnumerateArray())
                if (v.ValueKind == JsonValueKind.String && v.GetString() is { } s) result.Add(s);
        return result;
    }

    private static string Truncate(this string s, int max) => s.Length <= max ? s : s[..max];
}
