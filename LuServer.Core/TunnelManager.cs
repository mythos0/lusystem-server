using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LuServer.Core;

/// <summary>
/// Runs a Cloudflare quick tunnel (cloudflared tunnel --url http://127.0.0.1:port)
/// pointing at the local API, parses the trycloudflare.com URL, auto-restarts on
/// exit with exponential backoff, and republishes the GitHub link on every
/// (re)start. On Windows, downloads cloudflared.exe automatically when missing.
/// </summary>
public sealed partial class TunnelManager : IDisposable
{
    [GeneratedRegex(@"https://[a-z0-9-]+\.trycloudflare\.com")]
    private static partial Regex TunnelUrlRegex();

    public string? CurrentUrl { get; private set; }
    public string State { get; private set; } = "stopped"; // stopped | starting | running | error
    public event Action<string>? UrlChanged;
    public event Action<string>? StateChanged;

    private readonly Log _log;
    private readonly Func<string, string, Task<bool>> _publish;
    private readonly Func<string> _serverPublicId;
    private readonly int _targetPort;
    private readonly string? _cloudflaredPath;
    private Process? _proc;
    private CancellationTokenSource? _cts;
    private readonly object _lock = new();
    private int _restartAttempt;

    public TunnelManager(Log log, Func<string, string, Task<bool>> publishLink, Func<string> serverPublicId, int targetPort, string? cloudflaredPath)
    {
        _log = log;
        _publish = publishLink;
        _serverPublicId = serverPublicId;
        _targetPort = targetPort;
        _cloudflaredPath = cloudflaredPath;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            _restartAttempt = 0;
        }
        _ = Task.Run(() => RunLoopAsync(_cts!.Token));
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
        }
        cts?.Cancel();
        KillProc();
        SetState("stopped");
        CurrentUrl = null;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var exe = ResolveCloudflared();
                if (exe == null)
                {
                    SetState("error");
                    _log.Error("tunnel: cloudflared binary not found (see Settings — set its path or install it)");
                    await Task.Delay(TimeSpan.FromMinutes(2), ct);
                    continue;
                }

                SetState("starting");
                _log.Info($"tunnel: starting cloudflared for http://127.0.0.1:{_targetPort}");
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = $"tunnel --url http://127.0.0.1:{_targetPort} --no-autoupdate --protocol http2",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                lock (_lock) { _proc = proc; }
                var urlFound = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

                void ScanLine(string? line)
                {
                    if (line == null) return;
                    var m = TunnelUrlRegex().Match(line);
                    if (m.Success && CurrentUrl != m.Value)
                    {
                        CurrentUrl = m.Value;
                        _log.Info($"tunnel: URL assigned: {m.Value}");
                        urlFound.TrySetResult(m.Value);
                        UrlChanged?.Invoke(m.Value);
                    }
                }

                proc.OutputDataReceived += (_, e) => ScanLine(e.Data);
                proc.ErrorDataReceived += (_, e) => ScanLine(e.Data);
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                var found = await Task.WhenAny(urlFound.Task, Task.Delay(30000, ct));
                if (found != urlFound.Task)
                {
                    _log.Warn("tunnel: no URL after 30s — restarting");
                }
                else
                {
                    SetState("running");
                    _restartAttempt = 0;
                    // publish the fresh link every (re)start
                    _ = Task.Run(async () =>
                    {
                        try { await _publish(CurrentUrl!, _serverPublicId()); }
                        catch (Exception ex) { _log.Error($"tunnel: link publish failed: {ex.Message}"); }
                    }, CancellationToken.None);
                }

                await proc.WaitForExitAsync(ct);
                _log.Warn($"tunnel: cloudflared exited (code {proc.ExitCode})");
                CurrentUrl = null;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error($"tunnel: {ex.Message}");
            }

            SetState("error");
            var backoff = Math.Min(60, 5 * Math.Max(1, ++_restartAttempt));
            _log.Info($"tunnel: restarting in {backoff}s");
            try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void KillProc()
    {
        lock (_lock)
        {
            try
            {
                if (_proc is { HasExited: false })
                {
                    _proc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            _proc = null;
        }
    }

    private void SetState(string s)
    {
        State = s;
        StateChanged?.Invoke(s);
    }

    private string? ResolveCloudflared()
    {
        if (!string.IsNullOrWhiteSpace(_cloudflaredPath) && File.Exists(_cloudflaredPath))
            return _cloudflaredPath;

        var local = Path.Combine(AppContext.BaseDirectory, "tools", "cloudflared" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        if (File.Exists(local)) return local;

        // PATH lookup
        var name = OperatingSystem.IsWindows() ? "cloudflared.exe" : "cloudflared";
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
            catch { }
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                _log.Info("tunnel: downloading cloudflared.exe (first run)...");
                var dir = Path.Combine(AppContext.BaseDirectory, "tools");
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, "cloudflared.exe");
                using var hc = new HttpClient { Timeout = TimeSpan.FromMinutes(4) };
                var bytes = hc.GetByteArrayAsync("https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe").GetAwaiter().GetResult();
                File.WriteAllBytes(dest, bytes);
                _log.Info($"tunnel: downloaded cloudflared.exe ({bytes.Length / 1024 / 1024} MB)");
                return dest;
            }
            catch (Exception ex)
            {
                _log.Error($"tunnel: cloudflared download failed: {ex.Message}");
            }
        }
        return null;
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}
