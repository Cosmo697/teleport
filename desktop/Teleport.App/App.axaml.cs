using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Teleport.App.ViewModels;
using Teleport.App.Views;
using Teleport.CoreBridge;
using Teleport.CoreBridge.Models;
using Teleport.Native;

namespace Teleport.App;

public partial class App : Application
{
    private SingleInstanceIpc? _ipc;
    private GlobalHotkeyService? _hotkeys;
    private WindowsToastService? _toasts;
    private PowerAndNetworkWatcher? _powerWatcher;
    private PortalViewModel? _vm;
    private PortalWindow? _window;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _stealthMenuItem;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var args = ParseArgs(desktop.Args ?? []);

            // Only enforce single-instance when using the default profile (lets devs launch 2 side-by-side instances with --data-dir).
            if (!args.HasCustomDataDir)
            {
                _ipc = new SingleInstanceIpc("default");
                if (!_ipc.IsPrimary)
                {
                    string msg = args.SendPath is not null
                        ? "SEND:" + args.SendPath
                        : (args.PairUri is not null ? args.PairUri : "SHOW");
                    SingleInstanceIpc.TryForwardToPrimary(msg, "default");
                    desktop.Shutdown();
                    return;
                }
            }

            Directory.CreateDirectory(args.DataDir);
            Directory.CreateDirectory(args.ShareDir);

            var client = new TeleportClient(new EngineConfig(
                DataDir: args.DataDir,
                ShareDir: args.ShareDir,
                DisplayName: args.DisplayName,
                UseDpapi: !args.NoDpapi,
                LocalOnly: args.LocalOnly,
                AutoAcceptPairs: false,
                EnableMdns: args.LocalOnly ? false : null));

            _hotkeys = new GlobalHotkeyService();
            _toasts = new WindowsToastService();
            _powerWatcher = new PowerAndNetworkWatcher();
            _vm = new PortalViewModel(client, _hotkeys);
            _vm.NativeToastRequested += (title, message, onClick) =>
                _toasts.Show(title, message, onClick is null ? null : () => Dispatcher.UIThread.Post(onClick));
            _powerWatcher.ReconnectRequested += () => _ = _vm.ReconnectPeersAsync();
            _window = new PortalWindow(_vm);
            _vm.SettingsVm.RequestAppShutdown = () => Dispatcher.UIThread.Post(() =>
            {
                _window.ForceQuit();
                desktop.Shutdown();
            });

            _hotkeys.HotkeyPressed += () => Dispatcher.UIThread.Post(TogglePortalVisibility);

            if (_ipc is not null)
            {
                _ipc.MessageReceived += msg => Dispatcher.UIThread.Post(() =>
                {
                    if (msg.StartsWith("SEND:", StringComparison.Ordinal))
                    {
                        _ = _vm.HandleSendFromExplorerAsync(msg[5..]);
                    }
                    else
                    {
                        _ = _vm.HandleIncomingUriAsync(msg);
                    }
                });
            }

            SetupTrayIcon(desktop);
            _vm.TrayStateChanged += UpdateTrayVisuals;

            _ = _vm.InitializeAsync().ContinueWith(_ =>
            {
                if (args.PairUri is not null)
                {
                    Dispatcher.UIThread.Post(() => _ = _vm.HandleIncomingUriAsync(args.PairUri));
                }
                else if (args.SendPath is not null)
                {
                    Dispatcher.UIThread.Post(() => _ = _vm.HandleSendFromExplorerAsync(args.SendPath));
                }
            });

            if (!args.StartInTray)
            {
                _window.ShowAndFocus();
            }

            desktop.Exit += (_, _) =>
            {
                if (_trayIcon is not null)
                {
                    _trayIcon.IsVisible = false;
                    _trayIcon.Dispose();
                }
                _powerWatcher?.Dispose();
                _toasts?.Dispose();
                _vm?.Dispose();
                _ipc?.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var openItem = new NativeMenuItem("Open Teleport Portal");
        openItem.Click += (_, _) => _window?.ShowAndFocus();

        var splitItem = new NativeMenuItem("Toggle Split View");
        splitItem.Click += (_, _) =>
        {
            if (_vm is null || _window is null) return;
            _vm.ToggleSplitView();
            _window.ShowAndFocus();
        };

        _stealthMenuItem = new NativeMenuItem("Stealth Mode (Pause Sharing)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox
        };
        _stealthMenuItem.Click += (_, _) =>
        {
            if (_vm is not null) _ = _vm.ToggleStealthAsync();
        };

        var folderItem = new NativeMenuItem("Open Local Share Folder");
        folderItem.Click += (_, _) => _vm?.OpenLocalShareFolder();

        var settingsItem = new NativeMenuItem("Settings…");
        settingsItem.Click += (_, _) =>
        {
            if (_vm is null || _window is null) return;
            _vm.OpenSettings();
            _window.ShowAndFocus();
        };

        var quitItem = new NativeMenuItem("Quit Teleport");
        quitItem.Click += (_, _) =>
        {
            _window?.ForceQuit();
            desktop.Shutdown();
        };

        var menu = new NativeMenu
        {
            Items =
            {
                openItem,
                splitItem,
                _stealthMenuItem,
                folderItem,
                settingsItem,
                new NativeMenuItemSeparator(),
                quitItem
            }
        };

        _trayIcon = new TrayIcon
        {
            ToolTipText = "Teleport — File Portal",
            Icon = CreateTrayIcon(TrayIconState.Normal),
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => TogglePortalVisibility();
    }

    private void UpdateTrayVisuals()
    {
        if (_trayIcon is null || _vm is null) return;
        TrayIconState state = _vm.IsStealthMode
            ? TrayIconState.Stealth
            : _vm.HasUnreadBadge
                ? TrayIconState.UnreadBadge
                : TrayIconState.Normal;

        _trayIcon.Icon = CreateTrayIcon(state);
        if (_stealthMenuItem is not null)
        {
            _stealthMenuItem.IsChecked = _vm.IsStealthMode;
        }
    }

    private static WindowIcon CreateTrayIcon(TrayIconState state)
    {
        using var stream = TrayIconBitmapGenerator.GenerateIcoStream(state);
        return new WindowIcon(stream);
    }

    private void TogglePortalVisibility()
    {
        if (_window is null) return;
        if (_window.IsVisible)
        {
            _window.HideToTray();
        }
        else
        {
            _window.ShowAndFocus();
        }
    }

    public sealed record LaunchArgs(
        string DataDir,
        string ShareDir,
        string DisplayName,
        bool HasCustomDataDir,
        bool LocalOnly,
        bool NoDpapi,
        bool StartInTray,
        string? PairUri,
        string? SendPath);

    public static LaunchArgs ParseArgs(string[] args)
    {
        string defaultData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Teleport");
        string defaultShare = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "TeleportShare");
        string dataDir = defaultData;
        string shareDir = defaultShare;
        string displayName = Environment.MachineName;
        bool hasCustom = false;
        bool localOnly = false;
        bool noDpapi = false;
        bool startInTray = false;
        string? pairUri = null;
        string? sendPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--data-dir" && i + 1 < args.Length) { dataDir = args[++i]; hasCustom = true; }
            else if (a == "--share-dir" && i + 1 < args.Length) { shareDir = args[++i]; }
            else if (a == "--name" && i + 1 < args.Length) { displayName = args[++i]; }
            else if (a == "--local-only") { localOnly = true; }
            else if (a == "--no-dpapi") { noDpapi = true; }
            else if (a == "--tray") { startInTray = true; }
            else if (a == "--send" && i + 1 < args.Length) { sendPath = args[++i]; }
            else if (a.StartsWith("teleport://pair/", StringComparison.OrdinalIgnoreCase)) { pairUri = a; }
        }

        return new LaunchArgs(dataDir, shareDir, displayName, hasCustom, localOnly, noDpapi, startInTray, pairUri, sendPath);
    }
}
