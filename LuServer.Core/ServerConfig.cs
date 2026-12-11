using System.Security.Cryptography;
using System.Text.Json;

namespace LuServer.Core;

/// <summary>Persisted server settings (config.json next to the executable / in AppData).</summary>
public sealed class ServerConfig
{
    public string ServerName { get; set; } = Environment.UserName + "'s LuServer";
    public int ApiPort { get; set; } = 7788;
    public string ServerPublicId { get; set; } = Guid.NewGuid().ToString("N");
    public string DataDir { get; set; } = "data";
    public string PremiumDir { get; set; } = "PremiumLibrary";
    public string? CloudflaredPath { get; set; }
    public bool AutostartTunnel { get; set; } = true;

    // GitHub link publishing
    public string GithubRepo { get; set; } = "mythos0/lusystem";
    public string GithubBranch { get; set; } = "main";
    public string GithubLinkFile { get; set; } = "server/tunnel.json";
    public string? GithubToken { get; set; }

    // Admin API bearer token (headless / remote dashboards). Auto-generated once.
    public string AdminToken { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static ServerConfig LoadOrCreate(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var cfg = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path), Opts);
                if (cfg != null) return cfg;
            }
        }
        catch { /* corrupt config: recreate */ }
        var fresh = new ServerConfig();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(fresh, Opts));
        return fresh;
    }

    public void Save(string path)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(this, Opts));
    }
}

/// <summary>In-memory ring-buffer log with subscriptions (dashboard live stream).</summary>
public sealed class Log
{
    public sealed record Entry(long Ts, string Level, string Msg);

    private readonly object _lock = new();
    private readonly Queue<Entry> _ring = new();
    private readonly List<Action<Entry>> _subs = new();
    private const int Max = 500;

    public event Action<Entry>? Subscribed
    {
        add { lock (_lock) { _subs.Add(value!); } }
        remove { lock (_lock) { _subs.Remove(value!); } }
    }

    public void Info(string msg) => Add("INFO", msg);
    public void Warn(string msg) => Add("WARN", msg);
    public void Error(string msg) => Add("ERROR", msg);

    private void Add(string level, string msg)
    {
        Entry e;
        List<Action<Entry>> subs;
        lock (_lock)
        {
            e = new Entry(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), level, msg);
            _ring.Enqueue(e);
            while (_ring.Count > Max) _ring.Dequeue();
            subs = new List<Action<Entry>>(_subs);
        }
        foreach (var s in subs)
        {
            try { s(e); } catch { }
        }
    }

    public List<Entry> Tail(int n = 200)
    {
        lock (_lock) { return _ring.Skip(Math.Max(0, _ring.Count - n)).ToList(); }
    }
}
