using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
#if DEBUG
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
#endif
using Avalonia.Threading;
using Paneless.App.ViewModels;
using Paneless.App.Views;
using Paneless.Core;

namespace Paneless.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <summary>A mistake in one feature must not close Paneless (and every mirror's toolbar with it):
    /// unexpected errors are written to %TEMP%\paneless\errors.log and shown in the status line.</summary>
    static void KeepRunningOnErrors(Func<MainViewModel?> vm)
    {
        void Log(Exception ex)
        {
            try
            {
                Directory.CreateDirectory(Paneless.Core.AppPaths.LogDir);
                File.AppendAllText(Path.Combine(Paneless.Core.AppPaths.LogDir, "errors.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}" + Environment.NewLine + Environment.NewLine);
            }
            catch { }
        }
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log(e.Exception);
            e.Handled = true;
            vm()?.Report(Localization.Loc.F("Something went wrong: {0} (details in {1})", e.Exception.Message, Path.Combine(Paneless.Core.AppPaths.LogDir, "errors.log")), StatusKind.Error);
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception); e.SetObserved(); };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) Log(ex); };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            var demo = args.Contains("--demo");
#if DEBUG
            var snapshot = ArgAfter(args, "--snapshot");
            var view = ArgAfter(args, "--snapshot-view") ?? "main";
#endif

            var services = new AppServices(demo);
            // Language and theme first: every window reads its texts and colours while it's built.
            Localization.Loc.Init(ArgAfter(args, "--lang") ?? services.Data.Settings.Language);
            Paneless.Core.Text.Translate = Localization.Loc.T;
            Theme.Apply(ArgAfter(args, "--theme") ?? services.Data.Settings.Theme);

            // Launch targets: "--open-app <id>", "--mirror <deviceId>", "--screen <deviceId>".
            var openApp = ArgAfter(args, "--open-app");
            var openMirror = ArgAfter(args, "--mirror");
            var openScreen = ArgAfter(args, "--screen");

            // Embedded host mode (for tab managers such as Remote Desktop Manager): bypass single-instance so the
            // launched process stays alive and owns a dedicated top-level window hosting scrcpy.
            if (args.Contains("--embed") && (openApp != null || openMirror != null || openScreen != null))
            {
                KeepRunningOnErrors(() => null);
                var (kind, id) = openApp != null ? (EmbeddedTargetKind.RemoteApp, openApp)
                               : openScreen != null ? (EmbeddedTargetKind.Screen, openScreen)
                               : (EmbeddedTargetKind.Mirror, openMirror!);
                var hostWindow = new EmbeddedSessionWindow(services, kind, id);
                desktop.MainWindow = hostWindow;
                desktop.ShutdownRequested += (_, _) => hostWindow.ShutdownSession();
                base.OnFrameworkInitializationCompleted();
                return;
            }

            var instanceMessage = openApp != null ? "open-app " + openApp
                                : openMirror != null ? "mirror " + openMirror
                                : "show";
            // One Paneless per user: a second start brings the first one forward (or has it open the remote app/mirror).
#if DEBUG
            if (snapshot == null && !demo && !SingleInstance.TryClaim(instanceMessage))
#else
            if (!demo && !SingleInstance.TryClaim(instanceMessage))
#endif
            {
                desktop.Shutdown();
                base.OnFrameworkInitializationCompleted();
                return;
            }

            var vm = new MainViewModel(services);
            KeepRunningOnErrors(() => vm);
            var window = new MainWindow(services)
            {
                DataContext = vm,
#if DEBUG
                SuppressAutoOnboarding = demo || snapshot != null || args.Contains("--tray") || openApp != null || openMirror != null || openScreen != null,
#else
                SuppressAutoOnboarding = demo || args.Contains("--tray") || openApp != null || openMirror != null || openScreen != null,
#endif
            };
            desktop.MainWindow = window;

#if DEBUG
            if (snapshot != null)
                window.Opened += async (_, _) => await SnapshotAsync(desktop, window, services, view, snapshot);
            else
#endif
            {
                SetUpTray(desktop, window, vm, services);
                // Started with Windows, or by a shortcut: stay in the notification area (once, so clicking the
                // tray icon can show it later).
                if (args.Contains("--tray") || openApp != null || openMirror != null)
                {
                    EventHandler? hideOnce = null;
                    hideOnce = (_, _) =>
                    {
                        window.Opened -= hideOnce;
                        window.Hide();
                        if (openApp != null) _ = window.OpenRemoteAppFromShortcutAsync(openApp);
                        else if (openMirror != null) _ = window.OpenMirrorFromShortcutAsync(openMirror);
                    };
                    window.Opened += hideOnce;
                }
                window.Closing += (_, e) =>
                {
                    if (_quitting || !services.Data.Settings.CloseToTray) return;
                    e.Cancel = true;
                    window.Hide();
                };
                desktop.ShutdownRequested += (_, _) =>
                {
                    if (window.Wall != null)
                        try { window.Wall.RestoreAllDimmedAsync().Wait(TimeSpan.FromSeconds(1)); } catch { }
                    if (services.Helpers != null)
                        try { services.Helpers.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
                    if (services.BrowserBridge != null)
                        try { services.BrowserBridge.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
                };
                if (!demo)
                {
                    SingleInstance.Listen(message => Dispatcher.UIThread.Post(() =>
                    {
                        if (message.StartsWith("open-app ")) { _ = window.OpenRemoteAppFromShortcutAsync(message[9..].Trim()); return; }
                        if (message.StartsWith("mirror ")) { _ = window.OpenMirrorFromShortcutAsync(message[7..].Trim()); return; }
                        window.Show();
                        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                        window.Activate();
                    }));
                    if (!AppPaths.IsWindowsPackaged)
                    {
                        // Updates from GitHub Releases: shortly after start-up, then every 6 hours.
                        EventHandler? startUpdates = null;
                        startUpdates = async (_, _) =>
                        {
                            window.Opened -= startUpdates;
                            await Task.Delay(TimeSpan.FromSeconds(20));
                            while (true)
                            {
                                if (services.Data.Settings.AutoUpdate)
                                {
                                    var check = await Updates.CheckAsync(services, interactive: false);
                                    if (check.Downloaded) vm.Report(check.Message, StatusKind.Ok);
                                }
                                await Task.Delay(TimeSpan.FromHours(6));
                            }
                        };
                        window.Opened += startUpdates;
                    }
                }
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    bool _quitting;

    /// <summary>The notification-area icon: open Paneless, mirror a device, settings, quit.</summary>
    void SetUpTray(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window, MainViewModel vm, AppServices services)
    {
        void ShowWindow()
        {
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }

        var mirrorMenu = new NativeMenu();
        var mirrorItem = new NativeMenuItem(Localization.Loc.T("Mirror")) { Menu = mirrorMenu };
        var open = new NativeMenuItem(Localization.Loc.T("Open Paneless"));
        open.Click += (_, _) => ShowWindow();
        var settings = new NativeMenuItem(Localization.Loc.T("Settings…"));
        settings.Click += (_, _) => { ShowWindow(); window.ShowSettings(); };
        var quit = new NativeMenuItem(Localization.Loc.T("Quit Paneless"));
        quit.Click += (_, _) => { _quitting = true; desktop.Shutdown(); };

        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(mirrorItem);
        menu.Items.Add(settings);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(quit);

        // The Mirror submenu lists the devices; rebuilt only when they change.
        var shape = "";
        void UpdateMirrorMenu()
        {
            var rows = vm.NetworkRows.Where(r => r.CanMirror).OrderBy(r => r.Name, NaturalComparer.Instance).ToList();
            var now = string.Join('|', rows.Select(r => r.Key + r.Name + r.State));
            if (now == shape) return;
            shape = now;
            mirrorMenu.Items.Clear();
            if (rows.Count == 0) mirrorMenu.Items.Add(new NativeMenuItem(Localization.Loc.T("No devices found")) { IsEnabled = false });
            foreach (var r in rows)
            {
                var item = new NativeMenuItem(r.State == DeviceState.Mirroring ? Localization.Loc.F("{0} (mirroring)", r.Name) : r.Name);
                var id = r.GroupId;
                item.Click += (_, _) => _ = vm.MirrorByIdAsync(id);
                mirrorMenu.Items.Add(item);
            }
        }
        UpdateMirrorMenu();
        vm.DevicesChanged += UpdateMirrorMenu;

        var iconAsset = OperatingSystem.IsWindows() ? "avares://Paneless/Assets/Paneless.ico" : "avares://Paneless/Assets/Paneless.png";
        var tray = new TrayIcon
        {
            Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri(iconAsset))),
            ToolTipText = "Paneless",
            Menu = menu,
            IsVisible = true,
        };
        tray.Clicked += (_, _) => ShowWindow();
        TrayIcon.SetIcons(this, [tray]);
        desktop.Exit += (_, _) => tray.Dispose();
    }

    static string? ArgAfter(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

#if DEBUG
    /// <summary>Testing aid: docks a toolbar to a stand-in window (no device involved) and reports where it ends up.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static async Task DockTestAsync(MainWindow main, string path)
    {
        var log = new System.Text.StringBuilder();
        var fake = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
            "-NoProfile -Command \"Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.Form; " +
            "$f.Text = 'Stand-in mirror'; $f.StartPosition = 'Manual'; $f.Left = 200; $f.Top = 150; $f.Width = 420; $f.Height = 800; [void]$f.ShowDialog()\"")
            { UseShellExecute = false, CreateNoWindow = true })!;
        var session = new Paneless.Core.MirrorSession { Serial = "dock-test", Name = "Stand-in", Process = fake, LogPath = "" };
        var toolbar = main.AddToolbar(session, AppServices.DemoRows()[0]);
        nint hwnd = 0;
        for (var i = 0; i < 50 && hwnd == 0; i++) { await Task.Delay(200); fake.Refresh(); hwnd = fake.MainWindowHandle; }

        void Report(string step)
        {
            var b = Platform.Win32.Bounds(hwnd);
            var scale = toolbar.Screens.ScreenFromVisual(toolbar)?.Scaling ?? 1;
            log.AppendLine($"{step}: mirror={(b is { } r ? $"{r.Left},{r.Top}-{r.Right},{r.Bottom}" : "none")} " +
                           $"toolbar visible={toolbar.IsVisible} pos={toolbar.Position.X},{toolbar.Position.Y} heightPx={Math.Round(toolbar.Height * scale)}");
        }
        await Task.Delay(800); Report("docked");
        log.AppendLine($"docked: order top->bottom = {Platform.Win32.ZOrder([hwnd, toolbar.TryGetPlatformHandle()?.Handle ?? 0], ["mirror", "toolbar"])}");

        // Stacking order: cover the mirror with another window and check the toolbar stays right above the mirror
        // (below the covering window), then bring the mirror back to the front.
        var cover = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
            "-NoProfile -Command \"Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.Form; " +
            "$f.Text = 'Cover'; $f.StartPosition = 'Manual'; $f.Left = 150; $f.Top = 120; $f.Width = 700; $f.Height = 700; $f.TopMost = $false; [void]$f.ShowDialog()\"")
            { UseShellExecute = false, CreateNoWindow = true })!;
        nint coverHwnd = 0;
        for (var i = 0; i < 50 && coverHwnd == 0; i++) { await Task.Delay(200); cover.Refresh(); coverHwnd = cover.MainWindowHandle; }
        Platform.Win32.Activate(coverHwnd);
        await Task.Delay(700);
        var tb = toolbar.TryGetPlatformHandle()?.Handle ?? 0;
        log.AppendLine($"toolbar owner = {Platform.Win32.GetWindow(tb, 4):X}, mirror = {hwnd:X}");
        log.AppendLine($"covered: order top->bottom = {Platform.Win32.ZOrder([coverHwnd, tb, hwnd], ["cover", "toolbar", "mirror"])}");
        Platform.Win32.Raise(hwnd);
        await Task.Delay(700);
        log.AppendLine($"mirror raised: order top->bottom = {Platform.Win32.ZOrder([coverHwnd, tb, hwnd], ["cover", "toolbar", "mirror"])}");
        cover.Kill();
        Platform.Win32.Move(hwnd, 700, 100); await Task.Delay(500); Report("after move");
        Platform.Win32.ShowWindow(hwnd, 6 /* minimise */); await Task.Delay(500); Report("minimised");
        Platform.Win32.ShowWindow(hwnd, 9 /* restore */); await Task.Delay(500); Report("restored");
        fake.Kill(); await Task.Delay(600);
        log.AppendLine($"mirror closed: toolbar still open={toolbar.IsVisible || toolbar.IsActive}");
        await File.WriteAllTextAsync(path + ".dock.txt", log.ToString());
    }

    /// <summary>Testing aid: talks to Paneless through the real Claude bridge ("Paneless.exe --mcp") in demo mode,
    /// like Claude Desktop does, and writes the conversation to a log. Touches no device.</summary>
    static async Task McpSelfTestAsync(MainWindow main, string path)
    {
        var log = new System.Text.StringBuilder();
        main.StartAssistantServerForTest();
        var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--mcp")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        async Task<string> Ask(string json)
        {
            log.AppendLine(">> " + json);
            await p.StandardInput.WriteLineAsync(json);
            await p.StandardInput.FlushAsync();
            var readTask = p.StandardOutput.ReadLineAsync();
            var line = await Task.WhenAny(readTask, Task.Delay(15000)) == readTask ? await readTask ?? "(closed)" : "(no answer in 15 s)";
            log.AppendLine("<< " + (line.Length > 1500 ? line[..1500] + "…" : line));
            log.AppendLine();
            return line;
        }
        await Ask("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"selftest","version":"1"}}}""");
        await p.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await Ask("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        await Ask("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_devices","arguments":{}}}""");
        await Ask("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"list_groups","arguments":{}}}""");
        await Ask("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"device_info","arguments":{"device":"Lab phone 03"}}}""");
        await Ask("""{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"run_command","arguments":{"device":"Pixel 11 Pro","command":"echo hi"}}}""");
        await Ask("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"no_such_tool","arguments":{}}}""");
        await Ask("""{"jsonrpc":"2.0","id":8,"method":"ping"}""");
        p.StandardInput.Close();
        p.WaitForExit(5000);
        try { if (!p.HasExited) p.Kill(); } catch { }
        await File.WriteAllTextAsync(path + ".mcp.txt", log.ToString());
    }

    /// <summary>Testing aid: renders a window to a PNG and exits (--snapshot file.png [--snapshot-view main|pair|unlock]).</summary>
    static async Task SnapshotAsync(IClassicDesktopStyleApplicationLifetime desktop, MainWindow main, AppServices s, string view, string path)
    {
        await Task.Delay(2500);   // let the first refresh finish
        Window target = main;
        if (view == "pair")
        {
            var w = new PairWindow { DataContext = new PairViewModel(s.Adb, "192.168.2.41:41234") };
            w.Show(main); target = w;
        }
        else if (view == "export")
        {
            var w = new ConnectionExportWindow();
            w.SummaryText.Text = "3 remote apps";
            w.FolderBox.Text = "Paneless";
            w.FormatBox.SelectedIndex = 1;
            w.Show(main); target = w;
        }
        else if (view == "browser-probe")
        {
            var probe = new System.Text.StringBuilder();
            using var pCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                using (var portPicker = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
                {
                    portPicker.Start();
                    s.Data.Settings.BrowserServerPort = ((System.Net.IPEndPoint)portPicker.LocalEndpoint).Port;
                }
                var bridge = s.BrowserBridge!;
                var startErr = await bridge.EnsureStartedAsync();
                probe.AppendLine($"startErr={startErr ?? "none"} isRunning={bridge.IsRunning}");
                using var handler = new System.Net.Http.HttpClientHandler { UseProxy = false };
                using var http = new System.Net.Http.HttpClient(handler) { BaseAddress = new Uri(bridge.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
                var hubHtml = await http.GetStringAsync("/", pCts.Token);
                var appId = s.RemoteApps.All.FirstOrDefault()?.Id ?? "demo";
                var playerHtml = await http.GetStringAsync($"/app/{Uri.EscapeDataString(appId)}", pCts.Token);
                var logoBytes = await http.GetByteArrayAsync("/icon/paneless.png", pCts.Token);
                var appIconResp = await http.GetAsync($"/icon/app/{Uri.EscapeDataString(appId)}.png", pCts.Token);
                var badWsResp = await http.GetAsync($"/ws/session?kind=app&id={Uri.EscapeDataString(appId)}&token=wrong", pCts.Token);
                probe.AppendLine($"hubOk={hubHtml.Contains("<title>Paneless</title>")} appLink={hubHtml.Contains($"/app/{appId}")}");
                probe.AppendLine($"playerOk={playerHtml.Contains("VideoDecoder")} faviconOk={logoBytes.Length > 8 && logoBytes[0] == 0x89 && appIconResp.IsSuccessStatusCode}");
                probe.AppendLine($"unauthWsStatus={(int)badWsResp.StatusCode}");

                var tm = System.Text.RegularExpressions.Regex.Match(playerHtml, @"""token""\s*:\s*""([a-f0-9]+)""");
                if (tm.Success)
                {
                    using var ws = new System.Net.WebSockets.ClientWebSocket();
                    ws.Options.Proxy = null;
                    ws.Options.SetRequestHeader("Origin", bridge.BaseUrl);
                    await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.Port}/ws/session?kind=app&id={Uri.EscapeDataString(appId)}&token={tm.Groups[1].Value}"), pCts.Token);
                    var wsBuf = new byte[4096];
                    var gotDemoMeta = false;
                    for (var k = 0; k < 4; k++)
                    {
                        var r = await ws.ReceiveAsync(wsBuf, pCts.Token);
                        var msg = System.Text.Encoding.UTF8.GetString(wsBuf, 0, r.Count);
                        if (msg.Contains("\"demo\":true")) { gotDemoMeta = true; break; }
                    }
                    await ws.SendAsync(System.Text.Encoding.UTF8.GetBytes("{\"type\":\"resize\",\"width\":800,\"height\":1280}"), System.Net.WebSockets.WebSocketMessageType.Text, true, pCts.Token);
                    await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "ok", pCts.Token);
                    probe.AppendLine($"authWsDemoMeta={gotDemoMeta}");
                }
                await bridge.DisposeAsync();
                probe.AppendLine($"disposedStopped={!bridge.IsRunning}");
            }
            catch (Exception ex)
            {
                probe.AppendLine($"EXCEPTION={ex.GetType().Name}: {ex.Message}");
            }
            await File.WriteAllTextAsync(path, probe.ToString());
            desktop.Shutdown();
            return;
        }
        else if (view == "unlock")
        {
            var w = new UnlockWindow { DataContext = new UnlockViewModel(null, AppServices.DemoRows()[0]) };
            w.Show(main); target = w;
        }
        else if (view == "onboarding" || view.StartsWith("onboarding-"))
        {
            var step = view.StartsWith("onboarding-") && int.TryParse(view[11..], out var sIdx) ? sIdx : 0;
            target = main.ShowOnboarding(step);
            await Task.Delay(400);
        }
        else if (view == "launch-pill")
        {
            var icon = RemoteAppIcons.LetterTile("Smart AudioBook Player", 64);
            var pill = new LaunchStatusWindow("Smart AudioBook Player", icon, Localization.Loc.T("Opening window…"));
            pill.Show(main);
            target = pill;
            await Task.Delay(400);
        }
        else if (view == "dock" && OperatingSystem.IsWindows())
        {
            await DockTestAsync(main, path);
            desktop.Shutdown();
            return;
        }
        else if (view is "files" or "files-grid")
        {
            var fw = main.ShowFiles(AppServices.DemoRows()[0]);
            if (view == "files-grid" && fw.DataContext is FilesViewModel fvm)
                fvm.IsGridView = true;
            target = fw;
            await Task.Delay(500);
        }
        else if (view == "controls")
        {
            target = main.ShowControls(AppServices.DemoRows()[0]);
            await Task.Delay(500);
        }
        else if (view is "toolbar" or "toolbar2")
        {
            var row = AppServices.DemoRows()[0];
            var session = new Paneless.Core.MirrorSession { Serial = "demo", Name = row.Name, Process = System.Diagnostics.Process.GetCurrentProcess(), LogPath = "",
                Kind = view == "toolbar2" ? Paneless.Core.SessionKind.Screen : Paneless.Core.SessionKind.Mirror };
            var tb = new MirrorToolbar(session, new ToolbarViewModel(s, session, row)) { Height = view == "toolbar2" ? 310 : 430, Position = new PixelPoint(60, 60) };
            tb.Show(); target = tb;
        }
        else if (view == "keymap")
        {
            var row = AppServices.DemoRows()[0];
            var ed = main.OpenKeymapEditor("demo", row, null);
            ed.ShowDemo(); target = ed;
        }
        else if (view is "scripts" or "scripts-run")
        {
            if (main.DeviceListCount > 0) main.SelectFirst();
            target = main.ShowScripts();
            if (target.DataContext is ScriptsViewModel svm)
            {
                var name = view == "scripts" ? "Exempt an app from battery optimisation" : "Battery status";
                svm.SelectedEntry = svm.Items.OfType<ScriptEntry>().FirstOrDefault(e => e.Script.Name == name);
                if (view == "scripts-run") await svm.RunCommand.ExecuteAsync(null);   // read-only script, first selected device
            }
        }
        else if (view == "settings" || view.StartsWith("page-settings"))
        {
            main.Height = 780; main.Width = 1140;
            string[] cats = ["General", "Mirroring", "Sync", "Connecting", "Updates", "About"];
            string? cat = null;
            if (view.StartsWith("page-settings-") && int.TryParse(view[14..], out var idx) && idx >= 0 && idx < cats.Length)
                cat = cats[idx];
            main.ShowSettings(cat);
            await Task.Delay(400);
        }
        else if (view.StartsWith("page-") && main.DataContext is MainViewModel pvm)
        {
            // A page of the main window: page-wall, page-logs, page-inventory, page-claude, page-automation[-1|-2] (tab).
            main.Height = 780; main.Width = 1240;
            var parts = view[5..].Split('-');
            pvm.Page = char.ToUpperInvariant(parts[0][0]) + parts[0][1..];
            await Task.Delay(400);
            if (parts.Length > 1 && main.GetVisualDescendants().OfType<TabControl>().FirstOrDefault() is { } tabs) tabs.SelectedIndex = int.Parse(parts[1]);
            if (pvm.IsLogsPage && main.Logs is { } logs) { logs.Device = logs.Devices.FirstOrDefault(); await logs.ToggleCommand.ExecuteAsync(null); }
            if (pvm.IsInventoryPage && main.Inventory is { } inv) await inv.Refresh();
            await Task.Delay(800);
        }
        else if (view == "wall-menu" && main.DataContext is MainViewModel wvm)
        {
            // The Wall in demo mode: a tile's right-click menu (is every item wired?), then moving, resizing and hiding, logged.
            main.Height = 780; main.Width = 1240;
            wvm.Page = "Wall";
            await Task.Delay(1500);
            var log = new System.Text.StringBuilder();
            var wall = main.Wall!;
            string Order() => string.Join(", ", wall.Tiles.Select(t => $"{t.Name} {t.Width:0}{(t.HasOwnSize ? "*" : "")}{(t.ScreenOff ? " off" : "")}"));
            log.AppendLine("tiles: " + Order());
            if (main.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("tile")) is { ContextMenu: { } menu } tile)
            {
                menu.Open(tile);
                await Task.Delay(400);
                async Task Dump(IEnumerable<object> items, string indent)
                {
                    foreach (var mi in items.OfType<MenuItem>().ToList())
                    {
                        log.AppendLine($"{indent}{mi.Header} visible={mi.IsVisible} enabled={mi.IsEffectivelyEnabled} command={(mi.Command != null ? "yes" : mi.Items.Count > 0 ? "submenu" : "NO")}");
                        if (mi.Items.Count == 0) continue;
                        mi.Open();   // submenu items are only enabled once they're shown
                        await Task.Delay(300);
                        await Dump(mi.Items.OfType<object>(), indent + "  ");
                        mi.Close();
                    }
                }
                log.AppendLine($"menu open={menu.IsOpen} for {(tile.DataContext as WallTile)?.Name}");
                await Dump(menu.Items.OfType<object>(), "  ");
                menu.Close();
            }
            else log.AppendLine("FAIL no tile with a context menu");
            var first = wall.Tiles[0];
            wall.MoveLastCommand.Execute(first); log.AppendLine("moved first to the end: " + Order());
            wall.LargerCommand.Execute(first); log.AppendLine("made it larger: " + Order());
            wall.SmallerCommand.Execute(wall.Tiles[0]); wall.SmallerCommand.Execute(wall.Tiles[0]);
            wall.MakeAllThisSizeCommand.Execute(wall.Tiles[0]); log.AppendLine("made all the size of a smaller one: " + Order());
            wall.HideCommand.Execute(wall.Tiles[0]); log.AppendLine($"hid the first: {Order()} | hidden={wall.HiddenCount} button=\"{wall.ShowHiddenText}\"");
            await wall.ShowHiddenCommand.ExecuteAsync(null); log.AppendLine("show hidden: " + Order());
            wall.LargerCommand.Execute(first); wall.SameSizeCommand.Execute(first); wall.SortByNameCommand.Execute(null);
            log.AppendLine("larger, then same size as the others, sorted by name: " + Order());
            await File.WriteAllTextAsync(path + ".wall.txt", log.ToString());
            await Task.Delay(500);
        }
        else if (view == "remote-add" && main.DataContext is MainViewModel rvm)
        {
            // The Remote apps page while adding an app (demo apps with letter tiles).
            main.Height = 780; main.Width = 1240;
            rvm.Page = "RemoteApps";
            await Task.Delay(400);
            main.RemoteApps?.StartAddCommand.Execute(null);
            await Task.Delay(800);
            if (main.RemoteApps is { } ra) ra.AddSelected = ra.AddApps.Skip(3).FirstOrDefault();
            await Task.Delay(400);
        }
        else if (view == "remote-shortcut" && OperatingSystem.IsWindows())
        {
            // Writes a demo shortcut (with its badged icon) next to the PNG and gives the main window a taskbar identity;
            // touches nothing else. The log says what worked.
            var log = new System.Text.StringBuilder();
            var app = new RemoteApp { Id = "test", Name = "Chat", Package = "com.example.chat" };
            var ico = path + ".ico";
            try
            {
                using var tile = RemoteAppIcons.LetterTile(app.Name, 256);
                var frames = new[] { 16, 32, 48, 256 }.Select(px =>
                {
                    using var b = RemoteAppIcons.BadgedPreview(app.Name, px);
                    using var ms = new MemoryStream();
#pragma warning disable CS0618
                    b.Save(ms);
#pragma warning restore CS0618
                    return (px, ms.ToArray());
                }).ToList();
                File.WriteAllBytes(ico, IcoFile.FromPngs(frames));
                Platform.ShellLinks.CreateShortcut(path + ".lnk", Environment.ProcessPath!, "--open-app test", ico, "Chat on Pixel 11 Pro, opened with Paneless", "Paneless.RemoteApp.test");
                log.AppendLine("shortcut: written");
            }
            catch (Exception ex) { log.AppendLine("shortcut: FAILED " + ex.Message); }
            var hwnd = main.TryGetPlatformHandle()?.Handle ?? 0;
            log.AppendLine("window identity: " + Platform.ShellLinks.SetWindowIdentity(hwnd, "Paneless.RemoteApp.test", $"\"{Environment.ProcessPath}\" --open-app test", "Chat", ico));
            try { Platform.ShellLinks.SetWindowIcon(hwnd, ico); log.AppendLine("window icon: set"); } catch (Exception ex) { log.AppendLine("window icon: FAILED " + ex.Message); }
            await File.WriteAllTextAsync(path + ".shortcut.txt", log.ToString());
        }
        else if (view == "remote-icon")
        {
            // The shortcut icon of a demo app (letter tile + Paneless badge), drawn at the sizes the .ico gets.
            var host = new Window { Width = 520, Height = 300, Background = Avalonia.Media.Brushes.White };
            var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 16, Margin = new Thickness(16) };
            foreach (var px in new[] { 256, 48, 32, 16 })
                row.Children.Add(new Image { Width = px, Height = px, Source = RemoteAppIcons.BadgedPreview("Chat", px), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top });
            host.Content = row;
            host.Show(main); target = host;
            await Task.Delay(500);
        }
        else if (view == "mcp-selftest" && main.DataContext is MainViewModel)
        {
            await McpSelfTestAsync(main, path);
            desktop.Shutdown();
            return;
        }
        else if (view == "device-settings" || view.StartsWith("device-settings-"))
        {
            var dw = main.ShowDeviceSettings("A", "Pixel 11 Pro", null);
            target = dw;
            if (view.StartsWith("device-settings-") && int.TryParse(view[16..], out var ti)
                && dw.GetVisualDescendants().OfType<TabControl>().FirstOrDefault() is { } dtabs)
                dtabs.SelectedIndex = ti;
        }
        else if (view == "group-settings") target = main.ShowDeviceSettings(null, "Test lab", s.Groups.Find("Test lab"));
        else if (view == "apps") { target = main.ShowApps(AppServices.DemoRows()[0]); await Task.Delay(500); }
        else if (view == "menus")
        {
            // Opens every drop-down of the main window and reports whether it showed up with items.
            var log = new System.Text.StringBuilder();
            foreach (var b in main.GetVisualDescendants().OfType<DropDownButton>().ToList())
            {
                b.Flyout!.ShowAt(b);
                await Task.Delay(300);
                var open = b.Flyout is Avalonia.Controls.Primitives.PopupFlyoutBase p && p.IsOpen;
                var items = b.Flyout is MenuFlyout mf ? mf.Items.Count : -1;
                log.AppendLine($"{b.Content}: open={open} menuItems={items}");
                b.Flyout.Hide();
                await Task.Delay(200);
            }
            await File.WriteAllTextAsync(path + ".menus.txt", log.ToString());
        }
        else if (view == "groups" && main.DataContext is MainViewModel gm)
        {
            // The group manager on "Test lab"; then a few clicks' worth of changes, logged.
            var w = main.ShowGroups(s.Groups.Find("Test lab"));
            target = w;
            if (w.DataContext is GroupsViewModel gvm)
            {
                var log = new System.Text.StringBuilder();
                void Dump(string step) => log.AppendLine($"{step}: groups=[{string.Join(", ", gvm.Groups.Select(g => $"{g.Name} ({g.CountText})"))}] " +
                    $"selected={gvm.SelectedGroup?.Name} ticked=[{string.Join(", ", gvm.Devices.Where(d => d.IsMember).Select(d => d.Name))}] " +
                    $"elsewhere=[{string.Join(", ", gvm.Devices.Where(d => d.WhereText.Length > 0).Select(d => $"{d.Name} {d.WhereText}"))}] msg=\"{gvm.Message}\"");
                Dump("opened");
                gvm.Devices.First(d => d.Name == "Pixel Watch 5").IsMember = true; Dump("ticked Pixel Watch 5 (was in My devices)");
                gvm.Devices.First(d => d.Name == "Lab phone 07").IsMember = false; Dump("unticked Lab phone 07");
                gvm.MoveUpCommand.Execute(null); Dump("moved Test lab up");
                gvm.Filter = "lobby"; Dump("filter lobby");
                gvm.Filter = "";
                gvm.Devices.First(d => d.Name == "Lab phone 07").IsMember = true; Dump("ticked Lab phone 07 again");
                await Task.Delay(400);
                log.AppendLine($"main list: [{string.Join(", ", gm.Items.Select(i => i is GroupHeaderViewModel h ? $"<{h.Name}>" : ((DeviceItemViewModel)i).Name))}]");
                await File.WriteAllTextAsync(path + ".groups.txt", log.ToString());
                gvm.SelectedGroup = gvm.Groups.First(g => g.Name == "Test lab");
            }
        }
        else if (view == "groups-flow" && main.DataContext is MainViewModel mvm)
        {
            // Drives the group features like a user would (demo groups live in memory only) and logs the result.
            var log = new System.Text.StringBuilder();
            void Dump(string step) => log.AppendLine($"{step}: list=[{string.Join(", ", mvm.Items.Select(i => i is GroupHeaderViewModel h ? $"<{h.Name}{(h.IsCollapsed ? " +" : "")}>" : ((DeviceItemViewModel)i).Name))}] " +
                $"selected=[{string.Join(", ", mvm.SelectedRows.Select(r => r.Name))}] listbox={main.SelectedCount} mirror=\"{mvm.MirrorLabel}\"");
            main.Height = 1000; await Task.Delay(300);
            main.SelectFirst(2); await Task.Delay(200); Dump("selected 2");
            mvm.PromptAsync = (_, _, _) => Task.FromResult<string?>("Desk");
            await mvm.NewGroupCommand.ExecuteAsync(null); await Task.Delay(300); Dump("new group Desk");
            var lab = mvm.Items.OfType<GroupHeaderViewModel>().First(h => h.Name == "Test lab");
            lab.ToggleCommand.Execute(null); await Task.Delay(300); Dump("collapsed Test lab");
            await mvm.RefreshListAsync(); await Task.Delay(300); Dump("after a refresh");
            mvm.Search = "lobby"; await Task.Delay(300); Dump("search lobby");
            mvm.Search = ""; await Task.Delay(300);
            mvm.MoveToGroupCommand.Execute(null); await Task.Delay(300); Dump("took selection out of group");
            await File.WriteAllTextAsync(path + ".groups.txt", log.ToString());
        }
        else
        {
            if (view == "main-tall") { main.Height = 1000; await Task.Delay(400); }
            if (main.DeviceListCount > 0) main.SelectFirst(view == "main-tall" ? 3 : 1);
        }
        await Task.Delay(600);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var size = new PixelSize((int)target.Bounds.Width, (int)target.Bounds.Height);
            using var rtb = new RenderTargetBitmap(size, new Vector(96, 96));
            rtb.Render(target);
#pragma warning disable CS0618   // the PNG default of the old overload is exactly what a test snapshot needs
            rtb.Save(path);
#pragma warning restore CS0618
        });
        // Which adb/scrcpy this build picked up, for checking packaged builds.
        await File.WriteAllTextAsync(path + ".tools.txt",
            $"adb={s.Tools?.Adb}\nscrcpy={s.Tools?.Scrcpy}\nversion={AppServices.Version}\nbase={AppContext.BaseDirectory}\n");
        desktop.Shutdown();
    }
#endif
}
