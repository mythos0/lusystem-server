using System;
using System.Linq;
using LuServer.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LuServer.WinUI;

public sealed partial class MainWindow : Window
{
    private const string NavDashboard = "Dashboard";
    private const string NavNotify = "Notifications";
    private const string NavGifts = "Gifts";
    private const string NavCatalog = "Premium Library";
    private const string NavLogs = "Logs";
    private const string NavSettings = "Settings";

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private string _currentView = NavDashboard;

    private static LuServerEngine Engine => App.Engine;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"LuServer — {Engine.Config.ServerName}";
        BuildNav();
        ShowView(NavDashboard);
        _timer.Tick += (_, _) => { RefreshHeader(); if (_currentView is NavDashboard or NavLogs) ShowView(_currentView); };
        _timer.Start();
        RefreshHeader();
        Engine.Log.Subscribed += _ => { /* logs refresh via timer */ };
    }

    // ------------------------------------------------------------------
    // Nav
    // ------------------------------------------------------------------

    private void BuildNav()
    {
        foreach (var name in new[] { NavDashboard, NavNotify, NavGifts, NavCatalog, NavLogs, NavSettings })
        {
            var b = new Button
            {
                Content = name,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                FontSize = 14
            };
            b.Click += (_, _) => ShowView(name);
            NavPanel.Children.Add(b);
        }
    }

    private void ShowView(string name)
    {
        _currentView = name;
        ContentHost.Children.Clear();
        switch (name)
        {
            case NavDashboard: ContentHost.Children.Add(BuildDashboard()); break;
            case NavNotify: ContentHost.Children.Add(BuildNotify()); break;
            case NavGifts: ContentHost.Children.Add(BuildGifts()); break;
            case NavCatalog: ContentHost.Children.Add(BuildCatalog()); break;
            case NavLogs: ContentHost.Children.Add(BuildLogs()); break;
            case NavSettings: ContentHost.Children.Add(BuildSettings()); break;
        }
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => ShowView(_currentView);

    private void OnRestartTunnel(object sender, RoutedEventArgs e)
    {
        Engine.StopTunnel();
        Engine.StartTunnel();
        RefreshHeader();
    }

    private void RefreshHeader()
    {
        var online = Engine.Registry.All.Count(d => d.Online);
        var url = Engine.Tunnel?.CurrentUrl ?? "";
        var state = Engine.Tunnel?.State ?? "stopped";
        HeaderStatus.Text = state switch
        {
            "running" when url != "" => $"tunnel: {url}  •  {online} device(s) online",
            _ => $"tunnel: {state}  •  {online} device(s) online"
        };
    }

    // ------------------------------------------------------------------
    // Shared building blocks
    // ------------------------------------------------------------------

    private static TextBlock H1(string text) => new()
    {
        Text = text, FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
        Foreground = new SolidColorBrush(Colors.White), Margin = new Thickness(0, 4, 0, 2)
    };

    private static TextBlock H2(string text) => new()
    {
        Text = text, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Color.FromArgb(255, 220, 224, 240)), Margin = new Thickness(0, 8, 0, 2)
    };

    private static Border Card(UIElement content)
    {
        var p = new StackPanel { Spacing = 4, Padding = new Thickness(14) };
        if (content is StackPanel sp) p = sp;
        else p.Children.Add(content);
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 32, 36, 52)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 58, 64, 92)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14),
            Child = p
        };
    }

    private static Border StatCard(string label, string value, Color color)
    {
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 32, 36, 52)),
            BorderBrush = new SolidColorBrush(color),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 10, 16, 10),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = value, FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                                    Foreground = new SolidColorBrush(color) },
                    new TextBlock { Text = label, FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 150, 156, 180)) }
                }
            }
        };
    }

    private static ListView DeviceMultiSelect()
    {
        var lv = new ListView
        {
            SelectionMode = ListViewSelectionMode.Multiple,
            MaxHeight = 220,
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 58, 64, 92)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6)
        };
        foreach (var d in Engine.Registry.All)
        {
            lv.Items.Add(new CheckBox
            {
                Content = $"{d.PlayerName} — {(d.Online ? "online" : d.OnlineText)}",
                Tag = d.DeviceId,
                IsEnabled = d.Online
            });
        }
        return lv;
    }

    private static System.Collections.Generic.List<string> SelectedDeviceIds(ListView lv)
    {
        var ids = new System.Collections.Generic.List<string>();
        foreach (var item in lv.Items)
            if (item is CheckBox { IsChecked: true, Tag: string id }) ids.Add(id);
        return ids;
    }

    private static void AddRow(StackPanel parent, string left, string right)
    {
        parent.Children.Add(new TextBlock
        {
            Text = $"{left}:  {right}",
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 205, 210, 228)),
            TextWrapping = TextWrapping.Wrap
        });
    }

    // ------------------------------------------------------------------
    // Dashboard
    // ------------------------------------------------------------------

    private UIElement BuildDashboard()
    {
        var root = new StackPanel { Spacing = 12 };

        var devices = Engine.Registry.All.ToList();
        var online = devices.Count(d => d.Online);
        var pending = Engine.RequestsSnapshot().Count(r => r.State == "pending");

        var stats = new Grid { ColumnSpacing = 10 };
        for (var i = 0; i < 4; i++) stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var c0 = StatCard("devices online", online.ToString(), Color.FromArgb(255, 80, 220, 140));
        stats.Children.Add(c0); Grid.SetColumn(c0, 0);
        var c1 = StatCard("tunnel", Engine.Tunnel?.State ?? "stopped",
            (Engine.Tunnel?.State ?? "") == "running" ? Color.FromArgb(255, 120, 170, 255) : Color.FromArgb(255, 240, 120, 120));
        stats.Children.Add(c1); Grid.SetColumn(c1, 1);
        var c2 = StatCard("pending requests", pending.ToString(), Color.FromArgb(255, 255, 200, 90));
        stats.Children.Add(c2); Grid.SetColumn(c2, 2);
        var c3 = StatCard("premium items", Engine.Catalog.Items.Count.ToString(), Color.FromArgb(255, 220, 140, 255));
        stats.Children.Add(c3); Grid.SetColumn(c3, 3);
        root.Children.Add(stats);

        // Devices
        var devCard = new StackPanel { Spacing = 4 };
        devCard.Children.Add(H2("Active players"));
        if (devices.Count == 0)
        {
            devCard.Children.Add(new TextBlock
            {
                Text = "No players yet. They appear here as soon as the LuSystem app on their phone connects through the tunnel.",
                TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromArgb(255, 150, 156, 180)), FontSize = 13
            });
        }
        foreach (var d in devices)
        {
            var line = new StackPanel { Spacing = 1 };
            line.Children.Add(new TextBlock
            {
                Text = (d.Online ? "● " : "○ ") + d.PlayerName + "   " + (d.Online ? "Online" : d.OnlineText),
                FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(d.Online ? Colors.LightGreen : Colors.Gray)
            });
            AddRow(line, "device", d.DeviceInfo);
            AddRow(line, "status", d.Status);
            AddRow(line, "id", d.DeviceId);
            devCard.Children.Add(new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 58, 64, 92)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 4, 0, 8),
                Child = line
            });
        }
        root.Children.Add(Card(devCard));

        // Requests
        var reqCard = new StackPanel { Spacing = 6 };
        reqCard.Children.Add(H2("Premium requests"));
        var pendingReqs = Engine.RequestsSnapshot().Where(r => r.State == "pending").ToList();
        if (pendingReqs.Count == 0)
            reqCard.Children.Add(new TextBlock { Text = "No pending requests.", FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(255, 150, 156, 180)) });
        foreach (var r in pendingReqs)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = $"{r.PlayerName} wants “{r.ItemName}”",
                FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Colors.White)
            });
            var approve = new Button { Content = "Approve & push", Tag = r.Id };
            approve.Click += (s, _) =>
            {
                var (ok, msg) = Engine.ApproveRequest((long)((Button)s).Tag!);
                ShowResult(reqCard, ok, msg);
                ShowView(NavDashboard);
            };
            var deny = new Button { Content = "Deny", Tag = r.Id };
            deny.Click += (s, _) =>
            {
                var (ok, msg) = Engine.DenyRequest((long)((Button)s).Tag!);
                ShowResult(reqCard, ok, msg);
                ShowView(NavDashboard);
            };
            row.Children.Add(approve);
            row.Children.Add(deny);
            reqCard.Children.Add(row);
        }
        root.Children.Add(Card(reqCard));

        return root;
    }

    private static void ShowResult(StackPanel parent, bool ok, string message)
    {
        parent.Children.Add(new TextBlock
        {
            Text = (ok ? "✓ " : "✗ ") + message,
            Foreground = new SolidColorBrush(ok ? Colors.LightGreen : new Color() { A = 255, R = 255, G = 120, B = 120 }),
            FontSize = 13
        });
    }

    // ------------------------------------------------------------------
    // Notification composer
    // ------------------------------------------------------------------

    private UIElement BuildNotify()
    {
        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(H1("Send notification"));
        root.Children.Add(new TextBlock
        {
            Text = "Delivered instantly to every selected player's phone (as long as the app is reachable). Images are downloaded by the app and shown inside the system notification.",
            TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(255, 150, 156, 180))
        });

        var title = new TextBox { Header = "Title", PlaceholderText = "Season 3 starts tonight!" };
        var body = new TextBox
        {
            Header = "Message", PlaceholderText = "Write something nice…", AcceptsReturn = true,
            Height = 90, TextWrapping = TextWrapping.Wrap
        };
        var imageBox = new TextBox { Header = "Image (optional, JPG/PNG)", PlaceholderText = "Click Browse to pick an image on this PC" };
        var browse = new Button { Content = "Browse…" };
        browse.Click += async (_, _) =>
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".webp");
            var file = await picker.PickSingleFileAsync();
            if (file != null) imageBox.Text = file.Path;
        };
        var imageRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        imageRow.Children.Add(imageBox);
        imageRow.Children.Add(browse);

        var all = new CheckBox { Content = "Send to ALL active devices", IsChecked = true };
        var devices = DeviceMultiSelect();
        all.Click += (_, _) => devices.IsEnabled = all.IsChecked != true;
        devices.IsEnabled = false;

        var result = new StackPanel();
        var send = new Button { Content = "Send now", CornerRadius = new CornerRadius(8), Padding = new Thickness(20, 8, 20, 8) };
        send.Click += (_, _) =>
        {
            result.Children.Clear();
            var ids = all.IsChecked == true ? new System.Collections.Generic.List<string>() : SelectedDeviceIds(devices);
            var rec = Engine.Notify(title.Text, body.Text,
                string.IsNullOrWhiteSpace(imageBox.Text) ? null : imageBox.Text,
                all.IsChecked == true, ids);
            result.Children.Add(new TextBlock
            {
                Text = rec.DeviceIds.Count == 0
                    ? "No active devices matched — nobody received it. Players must have the app running."
                    : $"✓ Sent to {rec.DeviceIds.Count} device(s)",
                Foreground = new SolidColorBrush(rec.DeviceIds.Count == 0 ? Colors.Orange : Colors.LightGreen),
                FontSize = 14
            });
        };

        root.Children.Add(Card(new StackPanel { Spacing = 10, Children = { title, body, imageRow, all, H2("Target devices"), devices, send, result } }));
        return root;
    }

    // ------------------------------------------------------------------
    // Gifts
    // ------------------------------------------------------------------

    private UIElement BuildGifts()
    {
        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(H1("Gift premium items"));
        root.Children.Add(new TextBlock
        {
            Text = "Gifted items are pushed straight into the player's phone. Items with hotApply=true become usable immediately — no app restart needed.",
            TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(255, 150, 156, 180))
        });

        var itemCombo = new ComboBox { Header = "Item", PlaceholderText = "Pick an item", HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 300 };
        foreach (var it in Engine.Catalog.Items)
            itemCombo.Items.Add($"{it.Name}  ({it.Type} v{it.Version}, {(it.SizeBytes / 1024)} KB{(it.HotApply ? ", hot-apply" : ", restart needed")})");

        var all = new CheckBox { Content = "Send to ALL active devices" };
        var devices = DeviceMultiSelect();
        all.Click += (_, _) => devices.IsEnabled = all.IsChecked != true;

        var result = new StackPanel();
        var send = new Button { Content = "Send gift", CornerRadius = new CornerRadius(8), Padding = new Thickness(20, 8, 20, 8) };
        send.Click += (_, _) =>
        {
            result.Children.Clear();
            if (itemCombo.SelectedItem == null)
            {
                result.Children.Add(new TextBlock { Text = "✗ Pick an item first.", Foreground = new SolidColorBrush(Colors.Orange), FontSize = 14 });
                return;
            }
            var idx = itemCombo.SelectedIndex;
            var item = Engine.Catalog.Items[idx];
            var ids = all.IsChecked == true ? new System.Collections.Generic.List<string>() : SelectedDeviceIds(devices);
            var (ok, msg, _) = Engine.Gift(item.Id, all.IsChecked == true, ids);
            result.Children.Add(new TextBlock
            {
                Text = (ok ? "✓ " : "✗ ") + msg,
                Foreground = new SolidColorBrush(ok ? Colors.LightGreen : Colors.Orange), FontSize = 14
            });
        };

        root.Children.Add(Card(new StackPanel { Spacing = 10, Children = { itemCombo, all, H2("Target devices"), devices, send, result } }));
        return root;
    }

    // ------------------------------------------------------------------
    // Catalog
    // ------------------------------------------------------------------

    private UIElement BuildCatalog()
    {
        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(H1("Premium Library"));

        var hint = new TextBlock
        {
            Text = $"Items live in: {System.IO.Path.GetFullPath(Engine.Catalog.RootDir)}\n" +
                   "Each item is a folder: meta.json + item.obj (+ icon.png). Add a folder and press Rescan.",
            TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(255, 150, 156, 180))
        };
        root.Children.Add(hint);

        var rescan = new Button { Content = "Rescan library" };
        rescan.Click += (_, _) => { Engine.CatalogChanged(); ShowView(NavCatalog); };
        root.Children.Add(rescan);

        var list = new StackPanel { Spacing = 6 };
        foreach (var it in Engine.Catalog.Items)
        {
            var p = new StackPanel { Spacing = 1 };
            p.Children.Add(new TextBlock { Text = $"{it.Name}  ({it.Id})", FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White) });
            AddRow(p, "type", it.Type + " v" + it.Version + (it.HotApply ? " • hot-apply" : " • restart needed"));
            AddRow(p, "size", $"{it.SizeBytes / 1024} KB");
            if (!string.IsNullOrEmpty(it.Desc)) AddRow(p, "desc", it.Desc);
            list.Children.Add(Card(p));
        }
        if (Engine.Catalog.Items.Count == 0)
            list.Children.Add(new TextBlock { Text = "Library is empty — add item folders next to the app.", FontSize = 13, Foreground = new SolidColorBrush(Colors.Gray) });
        root.Children.Add(list);
        return root;
    }

    // ------------------------------------------------------------------
    // Logs
    // ------------------------------------------------------------------

    private UIElement BuildLogs()
    {
        var root = new StackPanel { Spacing = 8 };
        root.Children.Add(H1("Live logs"));
        var box = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 190, 200, 220))
        };
        var sb = new System.Text.StringBuilder();
        foreach (var e in Engine.LogsTail(300))
            sb.Append('[').Append(e.Level).Append("] ").Append(e.Msg).Append('\n');
        box.Text = sb.ToString();
        root.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 24, 26, 38)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Child = new ScrollViewer { Content = box, MaxHeight = 520 }
        });
        return root;
    }

    // ------------------------------------------------------------------
    // Settings
    // ------------------------------------------------------------------

    private UIElement BuildSettings()
    {
        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(H1("Settings"));

        var name = new TextBox { Header = "Server name", Text = Engine.Config.ServerName };
        var port = new TextBox { Header = "API port (app-internal; restart app to apply)", Text = Engine.Config.ApiPort.ToString() };
        var cfPath = new TextBox { Header = "cloudflared path (empty = auto: PATH, tools/, auto-download)", Text = Engine.Config.CloudflaredPath ?? "" };
        var autoTunnel = new ToggleSwitch { Header = "Start tunnel automatically", IsOn = Engine.Config.AutostartTunnel };

        var ghToken = new PasswordBox { Header = "GitHub token (needs repo write access to publish the tunnel link)" };
        var ghRepo = new TextBox { Header = "Game repo (owner/name)", Text = Engine.Config.GithubRepo };
        var ghBranch = new TextBox { Header = "Branch", Text = Engine.Config.GithubBranch };
        var ghFile = new TextBox { Header = "Link file path in repo", Text = Engine.Config.GithubLinkFile };

        var info = new TextBlock
        {
            Text = $"Server public id: {Engine.Config.ServerPublicId}\n" +
                   $"Data dir: {Engine.DataDir}\n" +
                   $"Admin API token: {Engine.Config.AdminToken}\n" +
                   "The tunnel link is republished to the game repo on every tunnel start.",
            FontSize = 12, FontFamily = new FontFamily("Consolas"),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 150, 156, 180)), TextWrapping = TextWrapping.Wrap
        };

        var result = new StackPanel();
        var save = new Button { Content = "Save settings", CornerRadius = new CornerRadius(8) };
        save.Click += (_, _) =>
        {
            result.Children.Clear();
            Engine.Config.ServerName = name.Text.Trim();
            if (int.TryParse(port.Text.Trim(), out var p) && p is > 0 and < 65536) Engine.Config.ApiPort = p;
            Engine.Config.CloudflaredPath = string.IsNullOrWhiteSpace(cfPath.Text) ? null : cfPath.Text.Trim();
            Engine.Config.AutostartTunnel = autoTunnel.IsOn;
            Engine.Config.GithubToken = string.IsNullOrWhiteSpace(ghToken.Password) ? Engine.Config.GithubToken : ghToken.Password;
            Engine.Config.GithubRepo = ghRepo.Text.Trim();
            Engine.Config.GithubBranch = ghBranch.Text.Trim();
            Engine.Config.GithubLinkFile = ghFile.Text.Trim();
            Engine.SaveConfig();
            result.Children.Add(new TextBlock { Text = "✓ Saved. Restart the tunnel (or the app) to apply.", Foreground = new SolidColorBrush(Colors.LightGreen), FontSize = 14 });
        };

        root.Children.Add(Card(new StackPanel
        {
            Spacing = 10,
            Children = { name, port, cfPath, autoTunnel, H2("GitHub link publishing"), ghToken, ghRepo, ghBranch, ghFile, save, result, info }
        }));
        return root;
    }
}
