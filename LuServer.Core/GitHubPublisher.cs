using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace LuServer.Core;

/// <summary>
/// Publishes the signed tunnel link to the game repo (server/tunnel.json) via the
/// GitHub Contents API every time the tunnel (re)starts, so all players discover
/// the current server link automatically.
/// </summary>
public sealed class GitHubPublisher
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly Log _log;
    public string Repo { get; set; } = "mythos0/lusystem";
    public string Branch { get; set; } = "main";
    public string Path { get; set; } = "server/tunnel.json";
    public string? Token { get; set; }

    // set to a local file path in tests to avoid touching the real repo
    public string? DryRunFile { get; set; }

    public GitHubPublisher(Log log, ServerConfig cfg)
    {
        _log = log;
        Repo = cfg.GithubRepo;
        Branch = cfg.GithubBranch;
        Path = cfg.GithubLinkFile;
        Token = cfg.GithubToken;
    }

    public async Task<bool> PublishTunnelLinkAsync(string tunnelUrl, string serverPublicId)
    {
        var body = Lxa.BuildTunnelJson(tunnelUrl, serverPublicId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (DryRunFile != null)
        {
            await File.WriteAllTextAsync(DryRunFile, body);
            _log.Info($"github: dry-run wrote link file to {DryRunFile}");
            return true;
        }
        if (string.IsNullOrEmpty(Token))
        {
            _log.Warn("github: no token configured — tunnel link NOT published (set it in Settings)");
            return false;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{Repo}/contents/{Uri.EscapeDataString(Path).Replace("%2F", "/")}?ref={Uri.EscapeDataString(Branch)}");
            req.Headers.Authorization = new AuthenticationHeaderValue("token", Token);
            req.Headers.UserAgent.ParseAdd("LuServer/1.0");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            string? sha = null;
            using (var resp = await _http.SendAsync(req))
            {
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    if (doc.RootElement.TryGetProperty("sha", out var shaEl)) sha = shaEl.GetString();
                }
                else if (resp.StatusCode != System.Net.HttpStatusCode.NotFound)
                {
                    _log.Warn($"github: contents GET failed: {(int)resp.StatusCode}");
                    return false;
                }
            }

            var put = new HttpRequestMessage(HttpMethod.Put,
                $"https://api.github.com/repos/{Repo}/contents/{Uri.EscapeDataString(Path).Replace("%2F", "/")}");
            put.Headers.Authorization = new AuthenticationHeaderValue("token", Token);
            put.Headers.UserAgent.ParseAdd("LuServer/1.0");
            put.Headers.Accept.ParseAdd("application/vnd.github+json");
            var payload = JsonSerializer.Serialize(new
            {
                message = $"LuServer tunnel link update ({DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC)",
                content = Convert.ToBase64String(Encoding.UTF8.GetBytes(body)),
                branch = Branch,
                sha
            });
            put.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using (var resp = await _http.SendAsync(put))
            {
                if (resp.IsSuccessStatusCode)
                {
                    _log.Info($"github: tunnel link published to {Repo}/{Path} -> {tunnelUrl}");
                    return true;
                }
                _log.Error($"github: publish failed: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
                return false;
            }
        }
        catch (Exception ex)
        {
            _log.Error($"github: publish error: {ex.Message}");
            return false;
        }
    }
}
