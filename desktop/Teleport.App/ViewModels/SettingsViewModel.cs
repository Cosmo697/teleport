using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Teleport.CoreBridge;
using Teleport.CoreBridge.Models;
using Teleport.Native;

namespace Teleport.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly TeleportClient _client;
    private readonly Action<AppSettings> _onSaved;
    private readonly Action _onClose;

    [ObservableProperty] private string _activeTab = "general";

    // General
    [ObservableProperty] private string _displayName = "Teleport User";
    [ObservableProperty] private bool _launchOnStartup;
    [ObservableProperty] private string _cornerAnchor = "bottom_right";
    [ObservableProperty] private bool _alwaysOnTop;
    [ObservableProperty] private string _globalHotkey = "Ctrl+Shift+T";
    [ObservableProperty] private double _windowOpacity = 0.85;

    // Storage
    [ObservableProperty] private string _shareRoot = "";
    [ObservableProperty] private string _pullDestination = "";
    [ObservableProperty] private string _conflictPolicy = TeleportConflictPolicies.AutoRename;
    [ObservableProperty] private ulong _maxFileSizeMb;
    [ObservableProperty] private ulong _quotaMb;
    [ObservableProperty] private uint _autoCleanupDays;
    [ObservableProperty] private bool _showHiddenFiles;

    // Network
    [ObservableProperty] private ulong _uploadLimitKbps;
    [ObservableProperty] private ulong _downloadLimitKbps;
    [ObservableProperty] private bool _enableMdns = true;
    [ObservableProperty] private bool _allowRelay = true;
    [ObservableProperty] private string _customRelayUrl = "";
    [ObservableProperty] private bool _allowDelete;

    // Security
    [ObservableProperty] private bool _requireIncomingConfirm;
    [ObservableProperty] private string _blockedExtensionsText = "";
    [ObservableProperty] private bool _stealthMode;
    [ObservableProperty] private string _selfEndpointId = "";

    // Notifications
    [ObservableProperty] private bool _playSounds = true;
    [ObservableProperty] private bool _showToasts = true;
    [ObservableProperty] private bool _showTrayBadge = true;

    // v0.4.0 Settings: Explorer menu, smart compression, optional @handle directory
    [ObservableProperty] private bool _enableExplorerContextMenu;
    [ObservableProperty] private bool _enableCompression = true;
    [ObservableProperty] private string _directoryUrl = "";
    [ObservableProperty] private string _myHandle = "";
    [ObservableProperty] private string _directoryStatusText = "";

    // Window & Updates
    [ObservableProperty] private double _portalWidth = 380.0;
    [ObservableProperty] private double _portalHeight = 500.0;
    [ObservableProperty] private string _updateRepo = "Cosmo697/teleport";
    [ObservableProperty] private string _updateStatusText = "";
    [ObservableProperty] private bool _isUpdateAvailable;
    [ObservableProperty] private bool _isDownloadingUpdate;
    [ObservableProperty] private double _updateProgress;
    private UpdateCheckResult? _latestUpdate;

    public Action? RequestAppShutdown { get; set; }

    [ObservableProperty] private string _statusMessage = "";

    public string VersionLabel { get; } = "v" + TeleportClient.GetCoreVersion();

    public ObservableCollection<PeerItemViewModel> Peers { get; }

    public string[] CornerOptions { get; } = ["bottom_right", "bottom_left", "top_right", "top_left"];
    public string[] ConflictOptions { get; } = ["auto_rename", "overwrite", "ask"];
    public string[] PermissionOptions { get; } = ["full_portal", "drop_only", "read_only", "blocked"];

    public bool IsGeneralTab => ActiveTab == "general";
    public bool IsStorageTab => ActiveTab == "storage";
    public bool IsNetworkTab => ActiveTab == "network";
    public bool IsSecurityTab => ActiveTab == "security";
    public bool IsNotificationsTab => ActiveTab == "notifications";

    public SettingsViewModel(
        TeleportClient client,
        ObservableCollection<PeerItemViewModel> peers,
        Action<AppSettings> onSaved,
        Action onClose)
    {
        _client = client;
        Peers = peers;
        _onSaved = onSaved;
        _onClose = onClose;
    }

    partial void OnActiveTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsGeneralTab));
        OnPropertyChanged(nameof(IsStorageTab));
        OnPropertyChanged(nameof(IsNetworkTab));
        OnPropertyChanged(nameof(IsSecurityTab));
        OnPropertyChanged(nameof(IsNotificationsTab));
    }

    [RelayCommand]
    private void SelectTab(string tab) => ActiveTab = tab;

    public void LoadFrom(AppSettings s, string selfEndpointId)
    {
        SelfEndpointId = selfEndpointId;
        DisplayName = s.DisplayName;
        LaunchOnStartup = s.LaunchOnStartup;
        CornerAnchor = s.CornerAnchor;
        AlwaysOnTop = s.AlwaysOnTop;
        GlobalHotkey = s.GlobalHotkey;
        WindowOpacity = s.WindowOpacity;

        ShareRoot = s.ShareRoot;
        PullDestination = s.PullDestination;
        ConflictPolicy = s.ConflictPolicy;
        MaxFileSizeMb = s.MaxFileSizeMb;
        QuotaMb = s.QuotaMb;
        AutoCleanupDays = s.AutoCleanupDays;
        ShowHiddenFiles = s.ShowHiddenFiles;

        UploadLimitKbps = s.UploadLimitKbps;
        DownloadLimitKbps = s.DownloadLimitKbps;
        EnableMdns = s.EnableMdns;
        AllowRelay = s.AllowRelay;
        CustomRelayUrl = s.CustomRelayUrl ?? "";
        AllowDelete = s.AllowDelete;

        RequireIncomingConfirm = s.RequireIncomingConfirm;
        BlockedExtensionsText = string.Join(", ", s.BlockedExtensions);
        StealthMode = s.StealthMode;

        PlaySounds = s.PlaySounds;
        ShowToasts = s.ShowToasts;
        ShowTrayBadge = s.ShowTrayBadge;

        PortalWidth = Math.Clamp(s.PortalWidth, 340, 900);
        PortalHeight = Math.Clamp(s.PortalHeight, 380, 950);
        UpdateRepo = s.UpdateRepo;
        EnableCompression = s.EnableCompression;
        DirectoryUrl = s.DirectoryUrl ?? "";
        MyHandle = s.MyHandle ?? "";
        try { EnableExplorerContextMenu = StartupAndProtocolNative.IsExplorerContextMenuEnabled(); } catch { }
        StatusMessage = "";
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var exts = BlockedExtensionsText
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.TrimStart('.').ToLowerInvariant())
            .Where(e => e.Length > 0)
            .Distinct()
            .ToList();

        var updated = new AppSettings(
            DisplayName: string.IsNullOrWhiteSpace(DisplayName) ? "Teleport User" : DisplayName.Trim(),
            LaunchOnStartup: LaunchOnStartup,
            CornerAnchor: CornerAnchor,
            AlwaysOnTop: AlwaysOnTop,
            GlobalHotkey: GlobalHotkey.Trim(),
            ViewMode: "list",
            WindowOpacity: Math.Clamp(WindowOpacity, 0.45, 1.0),
            ShareRoot: ShareRoot.Trim(),
            PullDestination: string.IsNullOrWhiteSpace(PullDestination) ? ShareRoot.Trim() : PullDestination.Trim(),
            ConflictPolicy: ConflictPolicy,
            MaxFileSizeMb: MaxFileSizeMb,
            QuotaMb: QuotaMb,
            AutoCleanupDays: AutoCleanupDays,
            ShowHiddenFiles: ShowHiddenFiles,
            UploadLimitKbps: UploadLimitKbps,
            DownloadLimitKbps: DownloadLimitKbps,
            EnableMdns: EnableMdns,
            AllowRelay: AllowRelay,
            CustomRelayUrl: string.IsNullOrWhiteSpace(CustomRelayUrl) ? null : CustomRelayUrl.Trim(),
            AllowDelete: AllowDelete,
            RequireIncomingConfirm: RequireIncomingConfirm,
            BlockedExtensions: exts,
            StealthMode: StealthMode,
            PlaySounds: PlaySounds,
            ShowToasts: ShowToasts,
            ShowTrayBadge: ShowTrayBadge,
            PortalWidth: PortalWidth,
            PortalHeight: PortalHeight,
            UpdateRepo: UpdateRepo.Trim(),
            EnableCompression: EnableCompression,
            DirectoryUrl: string.IsNullOrWhiteSpace(DirectoryUrl) ? null : DirectoryUrl.Trim(),
            MyHandle: DirectoryService.NormalizeHandle(MyHandle));

        try
        {
            var saved = await _client.UpdateSettingsAsync(updated);
            try
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    StartupAndProtocolNative.SetLaunchOnStartup(saved.LaunchOnStartup, exe);
                    StartupAndProtocolNative.SetExplorerContextMenu(EnableExplorerContextMenu, exe);
                }
            }
            catch { }

            _onSaved(saved);
            StatusMessage = "Settings saved";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Close() => _onClose();

    [RelayCommand]
    private void TestSound() => PortalSoundNative.Play(PortalSoundKind.Receive);

    [RelayCommand]
    private void RegisterUriProtocol()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                StartupAndProtocolNative.RegisterUriProtocol(exe);
                StatusMessage = "Registered teleport:// link handler";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Protocol error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        try
        {
            var report = await _client.ExportDiagnosticsAsync();
            string destDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(destDir) || !Directory.Exists(destDir))
            {
                destDir = string.IsNullOrWhiteSpace(PullDestination) ? Path.GetTempPath() : PullDestination;
            }
            Directory.CreateDirectory(destDir);
            string fileName = $"teleport-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json";
            string outPath = Path.Combine(destDir, fileName);
            string pretty = System.Text.Json.JsonSerializer.Serialize(
                report,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(outPath, pretty);
            StatusMessage = $"Saved {fileName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Diagnostics error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RegisterHandleAsync()
    {
        try
        {
            string? norm = DirectoryService.NormalizeHandle(MyHandle);
            if (norm is null)
            {
                DirectoryStatusText = "Enter a valid handle (2–32 chars, letters/digits/._-).";
                return;
            }
            DirectoryStatusText = $"Registering @{norm}…";
            var inv = await _client.CreateInviteTicketAsync();
            await DirectoryService.RegisterHandleAsync(DirectoryUrl, norm, inv.Ticket);
            MyHandle = norm;
            DirectoryStatusText = $"Registered @{norm}!";
        }
        catch (Exception ex)
        {
            DirectoryStatusText = $"Register failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (string.IsNullOrWhiteSpace(UpdateRepo))
        {
            UpdateStatusText = "Enter GitHub repo (owner/repo) first.";
            IsUpdateAvailable = false;
            return;
        }
        try
        {
            UpdateStatusText = "Checking for updates…";
            IsUpdateAvailable = false;
            string current = TeleportClient.GetCoreVersion();
            var result = await UpdateService.CheckForUpdateAsync(current, UpdateRepo);
            _latestUpdate = result;
            if (result.IsUpdateAvailable)
            {
                IsUpdateAvailable = true;
                UpdateStatusText = $"Update available: v{result.LatestVersion}";
            }
            else
            {
                UpdateStatusText = $"Up to date (v{current})";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Update check failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DownloadAndInstallUpdateAsync()
    {
        if (_latestUpdate is null || !_latestUpdate.IsUpdateAvailable || IsDownloadingUpdate) return;
        IsDownloadingUpdate = true;
        UpdateProgress = 0;
        try
        {
            UpdateStatusText = $"Downloading v{_latestUpdate.LatestVersion}…";
            var prog = new Progress<double>(pct => UpdateProgress = pct);
            string installerPath = await UpdateService.DownloadAndVerifyInstallerAsync(_latestUpdate, prog);
            UpdateStatusText = "Verified! Launching installer…";
            Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });
            RequestAppShutdown?.Invoke();
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Install failed: {ex.Message}";
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    [RelayCommand]
    private async Task RemovePeerAsync(PeerItemViewModel peer)
    {
        try
        {
            await _client.RemovePeerAsync(peer.EndpointId);
            Peers.Remove(peer);
            StatusMessage = $"Removed {peer.DisplayName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CyclePeerPermissionAsync(PeerItemViewModel peer)
    {
        string next = peer.Permission switch
        {
            TeleportPermissions.FullPortal => TeleportPermissions.DropOnly,
            TeleportPermissions.DropOnly => TeleportPermissions.ReadOnly,
            TeleportPermissions.ReadOnly => TeleportPermissions.Blocked,
            _ => TeleportPermissions.FullPortal
        };
        try
        {
            var updated = await _client.UpdatePeerAsync(peer.EndpointId, next, peer.Record.FolderMapping);
            peer.UpdateRecord(updated);
            StatusMessage = $"{peer.DisplayName} → {peer.PermissionLabel}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
    }
}
