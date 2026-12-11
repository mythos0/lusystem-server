using Microsoft.UI.Xaml;

namespace LuServer.WinUI;

public partial class App : Application
{
    public static MainWindow? Main { get; private set; }
    public static LuServer.Core.LuServerEngine Engine { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        var exeDir = System.AppContext.BaseDirectory;
        var configPath = System.IO.Path.Combine(exeDir, "config.json");
        var config = LuServer.Core.ServerConfig.LoadOrCreate(configPath);
        Engine = new LuServer.Core.LuServerEngine(config, configPath);
        Engine.StartTunnel();

        Main = new MainWindow();
        Main.Activate();
    }
}
