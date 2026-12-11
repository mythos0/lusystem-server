using System.Text.Json;

namespace LuServer.Core;

/// <summary>
/// Glue layer owning every subsystem. Used in-process by the WinUI dashboard
/// (direct calls) and by the Kestrel ApiServer (device API + admin HTTP API).
/// </summary>
public sealed class LuServerEngine
{
    public ServerConfig Config { get; }
    public Log Log { get; } = new();
    public DeviceRegistry Registry { get; }
    public PremiumCatalog Catalog { get; }
    public GitHubPublisher Publisher { get; }
    public TunnelManager? Tunnel { get; private set; }

    private readonly object _histLock = new();
    private readonly List<PremiumRequest> _requests = new();
    private readonly List<GiftRecord> _gifts = new();
    private readonly List<NotificationRecord> _notifications = new();
    private long _requestCounter;
    private long _giftCounter;
    private long _notifCounter;
    private string _notifiedDataDir = "";

    // anti-replay for hello nonces
    private readonly HashSet<string> _usedNonces = new();
    private readonly object _nonceLock = new();

    public string DataDir { get; }
    public string NotifImgDir => Path.Combine(DataDir, "notifications");
    public string ConfigPath { get; }

    public LuServerEngine(ServerConfig config, string configPath)
    {
        Config = config;
        ConfigPath = configPath;
        DataDir = Path.IsPathRooted(Config.DataDir)
            ? Config.DataDir
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, Config.DataDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(NotifImgDir);
        _notifiedDataDir = NotifImgDir;

        var premiumDir = Path.IsPathRooted(Config.PremiumDir)
            ? Config.PremiumDir
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, Config.PremiumDir);
        Registry = new DeviceRegistry(Log);
        Catalog = new PremiumCatalog(premiumDir, Log);
        Publisher = new GitHubPublisher(Log, Config);
        Log.Info($"LuServer engine ready — name='{Config.ServerName}' publicId={Config.ServerPublicId} data={DataDir}");
    }

    public void StartTunnel()
    {
        if (!Config.AutostartTunnel)
        {
            Log.Info("tunnel: autostart disabled in settings");
            return;
        }
        Tunnel?.Dispose();
        Tunnel = new TunnelManager(
            Log,
            (url, pid) => Publisher.PublishTunnelLinkAsync(url, pid),
            () => Config.ServerPublicId,
            Config.ApiPort,
            Config.CloudflaredPath);
        Tunnel.Start();
    }

    public void StopTunnel()
    {
        Tunnel?.Dispose();
        Tunnel = null;
        Log.Info("tunnel: stopped");
    }

    // ------------------------------------------------------------------
    // LXA-1 handshake + session validation
    // ------------------------------------------------------------------

    public sealed record HelloResult(bool Ok, long Ts2, string ServerPublicId, string? Error);

    public HelloResult Hello(string deviceId, long ts, string nonce, string authHeader,
        string playerName, string deviceInfo)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 64 ||
            string.IsNullOrWhiteSpace(nonce) || nonce.Length > 64)
            return new HelloResult(false, 0, Config.ServerPublicId, "bad request");

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(now - ts) > 300)
            return new HelloResult(false, 0, Config.ServerPublicId, "timestamp skew");

        var expect = Lxa.HelloAuth(deviceId, ts, nonce);
        var expectAlt = Lxa.HelloAuthAlt(deviceId, ts, nonce);
        var ok = FixedTimeEquals(authHeader.ToLowerInvariant(), expect) ||
                 FixedTimeEquals(authHeader.ToLowerInvariant(), expectAlt);
        if (!ok)
        {
            Log.Warn($"hello: bad auth from device {deviceId[..Math.Min(8, deviceId.Length)]}…");
            return new HelloResult(false, 0, Config.ServerPublicId, "bad auth");
        }

        // anti-replay: record only after a valid signature (failed attempts must
        // not poison the nonce; the signature itself already proves authenticity)
        lock (_nonceLock)
        {
            var key = deviceId + "|" + nonce + "|" + ts;
            if (_usedNonces.Contains(key))
                return new HelloResult(false, 0, Config.ServerPublicId, "nonce replay");
            _usedNonces.Add(key);
            if (_usedNonces.Count > 4096) _usedNonces.Clear();
        }

        var device = Registry.Touch(deviceId, playerName, deviceInfo);
        var ts2 = now;
        Registry.SetSession(deviceId, ts2);
        Log.Info($"hello: device '{device.PlayerName}' connected ({device.DeviceInfo})");
        return new HelloResult(true, ts2, Config.ServerPublicId, null);
    }

    /// <summary>Validates the X-LXA-Session header (deviceId:ts2:sig). Marks device seen.</summary>
    public bool ValidateSession(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return false;
        var parts = header.Split(':');
        if (parts.Length != 3) return false;
        var deviceId = parts[0];
        if (!long.TryParse(parts[1], out var ts2)) return false;
        var sig = parts[2];

        var d = Registry.Get(deviceId);
        if (d == null || !d.SessionValid) return false;
        var expect = Lxa.SessionSig(deviceId, ts2, Config.ServerPublicId);
        if (!FixedTimeEquals(sig.ToLowerInvariant(), expect)) return false;
        Registry.MarkSeen(deviceId);
        return true;
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        if (a.Length != b.Length) return false;
        var r = 0;
        for (var i = 0; i < a.Length; i++) r |= a[i] ^ b[i];
        return r == 0;
    }

    // ------------------------------------------------------------------
    // Owner operations (dashboard buttons)
    // ------------------------------------------------------------------

    /// <summary>Send a realtime notification (optionally with an image) to selected devices or all active.</summary>
    public NotificationRecord Notify(string title, string body, string? imageSourcePath, bool allDevices, List<string> deviceIds)
    {
        if (string.IsNullOrWhiteSpace(title)) title = "LuServer";
        title = title.Trim();
        body ??= "";
        body = body.Trim();

        string? servedPath = null;
        if (!string.IsNullOrWhiteSpace(imageSourcePath) && File.Exists(imageSourcePath))
        {
            long id;
            lock (_histLock) { id = ++_notifCounter; }
            var ext = Path.GetExtension(imageSourcePath).ToLowerInvariant();
            if (ext != ".png" && ext != ".jpg" && ext != ".jpeg" && ext != ".webp") ext = ".png";
            var name = $"notif-{id}{ext}";
            File.Copy(imageSourcePath, Path.Combine(NotifImgDir, name), overwrite: true);
            servedPath = "/notifimg/" + name;
        }

        // payload key order is frozen: title, body, imageUrl?
        var payload = Jb.New()
            .Put("title", title)
            .Put("body", body);
        if (servedPath != null) payload.Put("imageUrl", servedPath);
        var payloadStr = payload.ToString();

        List<string> targets;
        if (allDevices)
        {
            targets = Registry.Enqueue(null, "notification", payloadStr, d => d.Online);
        }
        else
        {
            targets = new List<string>();
            foreach (var target in deviceIds.Distinct())
                if (Registry.Get(target) != null)
                    targets.AddRange(Registry.Enqueue(target, "notification", payloadStr));
        }

        var rec = new NotificationRecord
        {
            Id = _notifCounter,
            Title = title,
            Body = body,
            ImagePath = servedPath,
            DeviceIds = targets,
            AllDevices = allDevices,
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            DeliveredTo = new List<string>()
        };
        lock (_histLock) { _notifications.Insert(0, rec); if (_notifications.Count > 200) _notifications.RemoveAt(_notifications.Count - 1); }
        Log.Info($"notify: '{title}' → {(allDevices ? $"all active ({targets.Count})" : string.Join(",", targets))}{(servedPath != null ? " +image" : "")}");
        return rec;
    }

    /// <summary>Gift a premium item: pushes the bundle; hot-apply items are usable immediately.</summary>
    public (bool Ok, string Message, GiftRecord? Record) Gift(string itemId, bool allDevices, List<string> deviceIds, string kind = "gift")
    {
        var item = Catalog.ById(itemId);
        if (item == null) return (false, $"item '{itemId}' not found in PremiumLibrary", null);

        var targets = new List<string>();
        if (allDevices)
        {
            foreach (var d in Registry.All.Where(d => d.Online))
            {
                targets.Add(d.DeviceId);
            }
        }
        else
        {
            foreach (var target in deviceIds.Distinct())
                if (Registry.Get(target) != null) targets.Add(target);
        }
        if (targets.Count == 0) return (false, "no matching devices", null);

        foreach (var t in targets)
        {
            // payload key order is frozen: itemId, name, type, version, hotApply, desc, objUrl, iconUrl?
            var payload = Jb.New()
                .Put("itemId", item.Id)
                .Put("name", item.Name)
                .Put("type", item.Type)
                .Put("version", item.Version)
                .Put("hotApply", item.HotApply)
                .Put("desc", item.Desc)
                .Put("objUrl", "/premium/" + item.Id + "/item.obj");
            if (File.Exists(Path.Combine(item.DirPath, "icon.png")))
                payload.Put("iconUrl", "/premium/" + item.Id + "/icon.png");

            Registry.Enqueue(t, kind, payload.ToString());
            Registry.MarkDelivered(t, item.Id, item.Version);
        }

        long id;
        lock (_histLock) { id = ++_giftCounter; }
        var rec = new GiftRecord
        {
            Id = id,
            ItemId = item.Id,
            ItemName = item.Name,
            DeviceIds = targets,
            AllDevices = allDevices,
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Kind = kind
        };
        lock (_histLock) { _gifts.Insert(0, rec); if (_gifts.Count > 200) _gifts.RemoveAt(_gifts.Count - 1); }
        Log.Info($"{kind}: '{item.Name}' → {string.Join(",", targets.Select(t => Registry.Get(t)?.PlayerName ?? t))}");
        return (true, $"sent to {targets.Count} device(s)", rec);
    }

    public (bool Ok, string Message) RequestItem(string deviceId, string itemId)
    {
        var d = Registry.Get(deviceId);
        if (d == null) return (false, "unknown device");
        var item = Catalog.ById(itemId);
        if (item == null) return (false, "unknown item");

        lock (_histLock)
        {
            if (_requests.Any(r => r.DeviceId == deviceId && r.ItemId == itemId && r.State == "pending"))
                return (true, "already requested");
            _requests.Insert(0, new PremiumRequest
            {
                Id = ++_requestCounter,
                DeviceId = deviceId,
                PlayerName = d.PlayerName,
                ItemId = itemId,
                ItemName = item.Name,
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
        }
        Log.Info($"request: '{d.PlayerName}' wants '{item.Name}'");
        return (true, "queued");
    }

    public (bool Ok, string Message) ApproveRequest(long requestId)
    {
        PremiumRequest? req;
        lock (_histLock) { req = _requests.FirstOrDefault(r => r.Id == requestId); }
        if (req == null) return (false, "no such request");
        if (req.State != "pending") return (false, "already handled");

        var (ok, msg, _) = Gift(req.ItemId, false, new List<string> { req.DeviceId }, kind: "grant");
        if (ok)
        {
            lock (_histLock) { req.State = "approved"; }
        }
        return (ok, msg);
    }

    public (bool Ok, string Message) DenyRequest(long requestId)
    {
        PremiumRequest? req;
        lock (_histLock) { req = _requests.FirstOrDefault(r => r.Id == requestId); }
        if (req == null) return (false, "no such request");
        if (req.State != "pending") return (false, "already handled");

        Registry.Enqueue(req.DeviceId, "denied", Jb.New().Put("name", req.ItemName).ToString());
        lock (_histLock) { req.State = "denied"; }
        Log.Info($"request: denied '{req.ItemName}' for '{req.PlayerName}'");
        return (true, "denied");
    }

    public void CatalogChanged()
    {
        Catalog.Refresh();
        Registry.Enqueue(null, "catalog_changed", "{}", d => d.Online);
    }

    public ISet<string> PendingItemsFor(string deviceId)
    {
        lock (_histLock)
        {
            return _requests.Where(r => r.DeviceId == deviceId && r.State == "pending")
                .Select(r => r.ItemId).ToHashSet();
        }
    }

    // ------------------------------------------------------------------
    // Dashboard state snapshot
    // ------------------------------------------------------------------

    public string StateJson()
    {
        lock (_histLock)
        {
            var jb = Jb.New()
                .Put("serverName", Config.ServerName)
                .Put("serverPublicId", Config.ServerPublicId)
                .Put("apiPort", Config.ApiPort)
                .Put("tunnelUrl", Tunnel?.CurrentUrl ?? "")
                .Put("tunnelState", Tunnel?.State ?? "stopped")
                .Put("githubConfigured", !string.IsNullOrEmpty(Config.GithubToken));

            jb.PutArr("devices", a =>
            {
                foreach (var d in Registry.All)
                {
                    a.AddObj(o => o
                        .Put("deviceId", d.DeviceId)
                        .Put("playerName", d.PlayerName)
                        .Put("deviceInfo", d.DeviceInfo)
                        .Put("status", d.Status)
                        .Put("online", d.Online)
                        .Put("onlineText", d.OnlineText)
                        .Put("lastSeen", d.LastSeen)
                        .Put("firstSeen", d.FirstSeen));
                }
            });

            jb.PutArr("requests", a =>
            {
                foreach (var r in _requests.Take(100))
                {
                    a.AddObj(o => o
                        .Put("id", r.Id)
                        .Put("deviceId", r.DeviceId)
                        .Put("playerName", r.PlayerName)
                        .Put("itemId", r.ItemId)
                        .Put("itemName", r.ItemName)
                        .Put("ts", r.Ts)
                        .Put("state", r.State));
                }
            });

            jb.PutArr("gifts", a =>
            {
                foreach (var g in _gifts.Take(100))
                {
                    a.AddObj(o => o
                        .Put("id", g.Id)
                        .Put("itemId", g.ItemId)
                        .Put("itemName", g.ItemName)
                        .PutArr("deviceIds", arr => { foreach (var t in g.DeviceIds) arr.Add(t); })
                        .Put("allDevices", g.AllDevices)
                        .Put("ts", g.Ts)
                        .Put("kind", g.Kind));
                }
            });

            jb.PutArr("notifications", a =>
            {
                foreach (var n in _notifications.Take(100))
                {
                    a.AddObj(o => o
                        .Put("id", n.Id)
                        .Put("title", n.Title)
                        .Put("body", n.Body)
                        .Put("imagePath", n.ImagePath)
                        .Put("allDevices", n.AllDevices)
                        .Put("ts", n.Ts)
                        .PutArr("deliveredTo", arr => { foreach (var t in n.DeliveredTo) arr.Add(t); }));
                }
            });

            jb.PutArr("catalog", a =>
            {
                foreach (var it in Catalog.Items)
                {
                    a.AddObj(o => o
                        .Put("itemId", it.Id)
                        .Put("name", it.Name)
                        .Put("type", it.Type)
                        .Put("version", it.Version)
                        .Put("hotApply", it.HotApply)
                        .Put("desc", it.Desc)
                        .Put("sizeBytes", it.SizeBytes));
                }
            });

            return jb.ToString();
        }
    }

    public List<PremiumRequest> RequestsSnapshot()
    {
        lock (_histLock) { return new List<PremiumRequest>(_requests); }
    }

    public List<Log.Entry> LogsTail(int n = 200) => Log.Tail(n);

    public void SaveConfig()
    {
        Config.Save(ConfigPath);
        Publisher.Token = Config.GithubToken;
        Publisher.Repo = Config.GithubRepo;
        Publisher.Branch = Config.GithubBranch;
        Publisher.Path = Config.GithubLinkFile;
        Log.Info("settings saved");
    }
}
