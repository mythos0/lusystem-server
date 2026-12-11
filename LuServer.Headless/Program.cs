using LuServer.Core;
using Microsoft.Extensions.Hosting;

// ---------------------------------------------------------------------------
// LuServer headless host — runs the full server engine + device/admin API on
// any OS (Windows/Linux/macOS). The WinUI dashboard app embeds the same engine
// in-process; this console host is for CI integration tests, Windows services
// (via `sc create` + dotnet), and headless deployments.
// ---------------------------------------------------------------------------

var configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
if (args.Contains("--config") && args.Length > Array.IndexOf(args, "--config") + 1)
    configPath = args[Array.IndexOf(args, "--config") + 1];

// env overrides for CI/tests
var portEnv = Environment.GetEnvironmentVariable("LUSERVER_PORT");
var adminTokenEnv = Environment.GetEnvironmentVariable("LUSERVER_ADMIN_TOKEN");

var config = ServerConfig.LoadOrCreate(configPath);
if (portEnv != null && int.TryParse(portEnv, out var p)) config.ApiPort = p;
if (adminTokenEnv != null) config.AdminToken = adminTokenEnv;

var engine = new LuServerEngine(config, configPath);

Console.WriteLine($"╔══════════════════════════════════════════════════════════╗");
Console.WriteLine($"║  LuServer {config.ServerName,-45} ║");
Console.WriteLine($"╚══════════════════════════════════════════════════════════╝");
Console.WriteLine($" API      : http://0.0.0.0:{config.ApiPort}");
Console.WriteLine($" Admin    : Authorization: Bearer {config.AdminToken}");
Console.WriteLine($" Data dir : {engine.DataDir}");
Console.WriteLine($" Premium  : {config.PremiumDir}");

if (!string.IsNullOrEmpty(config.GithubToken))
    Console.WriteLine($" GitHub   : will publish tunnel link to {config.GithubRepo}/{config.GithubLinkFile}");
else
    Console.WriteLine(" GitHub   : token not set — tunnel link will NOT be published until configured");

if (args.Contains("--no-tunnel"))
{
    Console.WriteLine(" Tunnel   : disabled (--no-tunnel)");
}
else
{
    engine.StartTunnel();
}

var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

// live log to console
engine.Log.Subscribed += e => Console.WriteLine($"[{e.Level}] {e.Msg}");

var host = ApiServer.BuildHost(engine, config.ApiPort);
await host.RunAsync(cts.Token);
engine.StopTunnel();
Console.WriteLine("LuServer stopped.");
