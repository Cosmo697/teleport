using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Teleport.CoreBridge;
using Teleport.CoreBridge.Models;
using Teleport.Native;

namespace Teleport.App.ViewModels;

public sealed record PortalChoice(string Label, string Value)
{
    public override string ToString() => Label;
}

public enum PortalOverlayKind
{
    None,
    PeerSwitcher,
    Settings,
    History,
    PairApproval,
    FilePreview
}

public sealed partial class PortalViewModel : ObservableObject, IDisposable
{
    private const int MaxThumbnailCache = 128;
    private const ulong MaxRemoteThumbImageBytes = 4 * 1024 * 1024;

    private readonly TeleportClient _client;
    private readonly GlobalHotkeyService? _hotkeys;
    private readonly SemaphoreSlim _thumbGate = new(3, 3);
    private readonly Dictionary<string, Bitmap> _thumbCache = new();
    private readonly LinkedList<string> _thumbLru = new();
    private CancellationTokenSource? _localThumbCts;
    private CancellationTokenSource? _remoteThumbCts;
    private List<FileItemViewModel> _allRemoteItems = [];
    private AppSettings? _settings;
    private CancellationTokenSource? _toastCts;

    public ObservableCollection<PeerItemViewModel> Peers { get; } = [];
    public ObservableCollection<NearbyPeer> NearbyPeers { get; } = [];
    public ObservableCollection<FileItemViewModel> RemoteEntries { get; } = [];
    public ObservableCollection<FileItemViewModel> LocalEntries { get; } = [];
    public ObservableCollection<TransferItemViewModel> ActiveTransfers { get; } = [];
    public ObservableCollection<HistoryItemViewModel> HistoryItems { get; } = [];

    public SettingsViewModel SettingsVm { get; }
    public FilePreviewViewModel PreviewVm { get; }

    [ObservableProperty] private PeerItemViewModel? _selectedPeer;
    [ObservableProperty] private string _remotePath = "";
    [ObservableProperty] private string _localPath = "";
    [ObservableProperty] private string _localRootPath = "";
    [ObservableProperty] private string _searchFilter = "";
    [ObservableProperty] private bool _isSplitView;
    [ObservableProperty] private bool _isLocalTabActive;
    [ObservableProperty] private bool _hasNewLocalBadge;
    [ObservableProperty] private bool _isAlwaysOnTop;
    [ObservableProperty] private bool _isStealthMode;
    [ObservableProperty] private bool _isDragOver;
    [ObservableProperty] private bool _hasUnreadBadge;
    [ObservableProperty] private PortalOverlayKind _activeOverlay = PortalOverlayKind.None;
    [ObservableProperty] private double _windowOpacity = 0.88;
    [ObservableProperty] private string _cornerAnchor = "bottom_right";
    [ObservableProperty] private double _portalWidth = 380.0;
    [ObservableProperty] private double _portalHeight = 500.0;
    [ObservableProperty] private int _selectedLocalCount;
    [ObservableProperty] private int _selectedRemoteCount;

    public bool HasMultiSelection => (IsSplitView ? (SelectedLocalCount + SelectedRemoteCount) : (IsLocalTabActive ? SelectedLocalCount : SelectedRemoteCount)) >= 2;
    public bool CanSendSelected => SelectedLocalCount > 0 && (IsSplitView || IsLocalTabActive);
    public bool CanPullSelected => SelectedRemoteCount > 0 && (IsSplitView || !IsLocalTabActive);
    public string SelectionSummary
    {
        get
        {
            int count = IsSplitView
                ? (SelectedLocalCount + SelectedRemoteCount)
                : (IsLocalTabActive ? SelectedLocalCount : SelectedRemoteCount);
            return $"{count} selected";
        }
    }

    private FileItemViewModel? _lastSelectedLocal;
    private FileItemViewModel? _lastSelectedRemote;

    [ObservableProperty] private string _selfDisplayName = "Teleport";
    [ObservableProperty] private string _selfEndpointId = "";
    [ObservableProperty] private string _myInviteTicket = "";
    [ObservableProperty] private string _pasteTicketText = "";
    [ObservableProperty] private string _pairFolderKind = "dedicated_subfolder";
    [ObservableProperty] private string _pairPermission = TeleportPermissions.FullPortal;
    [ObservableProperty] private string _pairCustomPath = "";

    [ObservableProperty] private PendingPairRequest? _pendingPair;
    [ObservableProperty] private string _approvalFolderKind = "dedicated_subfolder";
    [ObservableProperty] private string _approvalPermission = TeleportPermissions.FullPortal;
    [ObservableProperty] private string _approvalCustomPath = "";

    public PortalChoice[] FolderChoices { get; } =
    [
        new("Dedicated Subfolder", "dedicated_subfolder"),
        new("Shared Root", "shared_root"),
        new("Custom Path", "custom_path")
    ];

    public PortalChoice[] PermissionChoices { get; } =
    [
        new("Push + Pull", TeleportPermissions.FullPortal),
        new("Drop-Only", TeleportPermissions.DropOnly),
        new("Read-Only", TeleportPermissions.ReadOnly)
    ];

    [ObservableProperty] private string _statusToastText = "";
    [ObservableProperty] private bool _isStatusToastVisible;
    [ObservableProperty] private bool _isLoadingRemote;
    [ObservableProperty] private string? _remoteError;

    [ObservableProperty] private string _lastReceivedFileName = "";
    [ObservableProperty] private string _lastReceivedLocalPath = "";
    [ObservableProperty] private string _lastReceivedSizeLabel = "";
    [ObservableProperty] private bool _isReceivedBannerVisible;

    public bool IsWindowVisible { get; set; }

    public event Action? LayoutRequested;
    public event Action? TrayStateChanged;
    public event Action? HideToTrayRequested;
    public event Action<string>? CopyToClipboardRequested;
    public event Action? ShowWindowRequested;

    public bool IsNoOverlayOpen => ActiveOverlay == PortalOverlayKind.None;
    public bool IsPeerSwitcherOpen => ActiveOverlay == PortalOverlayKind.PeerSwitcher;
    public bool IsSettingsOpen => ActiveOverlay == PortalOverlayKind.Settings;
    public bool IsHistoryOpen => ActiveOverlay == PortalOverlayKind.History;
    public bool IsPairApprovalOpen => ActiveOverlay == PortalOverlayKind.PairApproval;
    public bool IsPreviewOpen => ActiveOverlay == PortalOverlayKind.FilePreview;
    public bool ShowCompactTabs => !IsSplitView;
    public bool ShowLocalPane => IsSplitView || IsLocalTabActive;
    public bool ShowRemotePane => IsSplitView || !IsLocalTabActive;
    public bool IsViewingRemoteTab => !IsLocalTabActive;
    public bool IsViewingLocalTab => IsLocalTabActive;
    public string LocalTabTitle => SelectedPeer is not null ? $"Received ({SelectedPeer.DisplayName})" : "My Share";
    public string RemoteTabTitle => SelectedPeer is not null ? $"Remote ({SelectedPeer.DisplayName})" : "Remote";
    public bool HasActiveTransfers => ActiveTransfers.Count > 0;
    public bool HasPeers => Peers.Count > 0;
    public bool HasRemoteEntries => RemoteEntries.Count > 0;
    public bool ShowEmptyRemoteState => SelectedPeer is not null && !IsLoadingRemote && RemoteEntries.Count == 0 && RemoteError is null;
    public bool ShowNoPeerState => SelectedPeer is null;
    public bool HasNearbyPeers => NearbyPeers.Count > 0;
    public bool CanNavigateRemoteUp => !string.IsNullOrEmpty(RemotePath);
    public bool CanNavigateLocalUp => !string.IsNullOrEmpty(LocalPath);

    public string SelectedPeerName => SelectedPeer?.DisplayName ?? "No Peer";
    public string SelectedPeerTelemetry => SelectedPeer?.TelemetryLabel ?? "Add peer";
    public string SelectedPeerTooltip => SelectedPeer?.TelemetryTooltip ?? "Click to pair with a nearby or remote Teleport user";
    public IBrush SelectedPeerDotBrush => SelectedPeer?.StatusDotBrush ?? new SolidColorBrush(Color.Parse("#64748B"));
    public string RemoteBreadcrumb => string.IsNullOrEmpty(RemotePath) ? "/" : "/ " + RemotePath.Replace("/", " / ");
    public string LocalBreadcrumb
    {
        get
        {
            string baseName = string.IsNullOrWhiteSpace(LocalRootPath)
                ? "Share"
                : Path.GetFileName(LocalRootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrEmpty(LocalPath)
                ? baseName
                : $"{baseName} / {LocalPath.Replace("/", " / ")}";
        }
    }
    public string DropBannerText => SelectedPeer is not null
        ? $"Drop to Teleport → {SelectedPeer.DisplayName}"
        : "Pair with a peer first";

    public PortalViewModel(TeleportClient client, GlobalHotkeyService? hotkeys = null)
    {
        _client = client;
        _hotkeys = hotkeys;
        SettingsVm = new SettingsViewModel(_client, Peers, OnSettingsSaved, () => ActiveOverlay = PortalOverlayKind.None);
        PreviewVm = new FilePreviewViewModel(
            onClose: () => ActiveOverlay = PortalOverlayKind.None,
            onOpenExternal: OpenFileExternal,
            onRevealInFolder: RevealInExplorer,
            onSaveRemote: SaveRemoteFromPreviewAsync);

        ActiveTransfers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasActiveTransfers));
        Peers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasPeers));
        NearbyPeers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNearbyPeers));
        RemoteEntries.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRemoteEntries));
            OnPropertyChanged(nameof(ShowEmptyRemoteState));
        };

        WireEngineEvents();
    }

    public async Task InitializeAsync()
    {
        var self = await _client.GetSelfInfoAsync();
        SelfDisplayName = self.DisplayName;
        SelfEndpointId = self.EndpointId;
        IsStealthMode = self.StealthMode;

        _settings = await _client.GetSettingsAsync();
        ApplySettingsToUi(_settings);
        SettingsVm.LoadFrom(_settings, SelfEndpointId);

        if (_hotkeys is not null && !string.IsNullOrWhiteSpace(_settings.GlobalHotkey))
        {
            _hotkeys.Register(_settings.GlobalHotkey);
        }

        var peers = await _client.ListPeersAsync();
        Peers.Clear();
        foreach (var p in peers)
        {
            var vm = new PeerItemViewModel(p);
            Peers.Add(vm);
            RemoveFromNearby(p.EndpointId);
        }

        await RefreshLocalDirAsync();
        await RefreshInviteTicketAsync();

        if (Peers.Count > 0)
        {
            await SelectPeerAsync(Peers[0]);
        }
        else
        {
            ActiveOverlay = PortalOverlayKind.PeerSwitcher;
        }
    }

    private void WireEngineEvents()
    {
        _client.PeerConnected += (eid, tel) => Dispatcher.UIThread.Post(() =>
        {
            var p = Peers.FirstOrDefault(x => x.EndpointId == eid);
            p?.UpdateTelemetry(tel);
            if (SelectedPeer?.EndpointId == eid)
            {
                NotifySelectedPeerVisuals();
            }
        });

        _client.PeerDisconnected += eid => Dispatcher.UIThread.Post(() =>
        {
            var p = Peers.FirstOrDefault(x => x.EndpointId == eid);
            p?.UpdateTelemetry(new PathTelemetry(TeleportConnectionModes.Offline, null, null));
            if (SelectedPeer?.EndpointId == eid)
            {
                NotifySelectedPeerVisuals();
            }
        });

        _client.PeerUpdated += record => Dispatcher.UIThread.Post(() =>
        {
            var existing = Peers.FirstOrDefault(x => x.EndpointId == record.EndpointId);
            if (existing is not null)
            {
                existing.UpdateRecord(record);
            }
            else
            {
                var vm = new PeerItemViewModel(record);
                Peers.Add(vm);
                RemoveFromNearby(record.EndpointId);
                if (SelectedPeer is null)
                {
                    _ = SelectPeerAsync(vm);
                }
            }
            NotifySelectedPeerVisuals();
        });

        _client.PeerRemoved += eid => Dispatcher.UIThread.Post(() =>
        {
            var existing = Peers.FirstOrDefault(x => x.EndpointId == eid);
            if (existing is not null)
            {
                Peers.Remove(existing);
                if (SelectedPeer?.EndpointId == eid)
                {
                    SelectedPeer = Peers.FirstOrDefault();
                    if (SelectedPeer is not null) _ = SelectPeerAsync(SelectedPeer);
                    else { _allRemoteItems = []; RemoteEntries.Clear(); }
                }
            }
        });

        _client.NearbyPeerDiscovered += np => Dispatcher.UIThread.Post(() =>
        {
            if (Peers.Any(p => p.EndpointId == np.EndpointId))
            {
                RemoveFromNearby(np.EndpointId);
                return;
            }
            var existing = NearbyPeers.FirstOrDefault(x => x.EndpointId == np.EndpointId);
            if (existing is not null) NearbyPeers.Remove(existing);
            NearbyPeers.Add(np);
        });

        _client.NearbyPeerLost += eid => Dispatcher.UIThread.Post(() =>
        {
            var existing = NearbyPeers.FirstOrDefault(x => x.EndpointId == eid);
            if (existing is not null) NearbyPeers.Remove(existing);
        });

        _client.RemoteFsDeltaReceived += (eid, _delta) => Dispatcher.UIThread.Post(() =>
        {
            if (SelectedPeer?.EndpointId == eid)
            {
                _ = RefreshRemoteDirAsync();
            }
        });

        _client.LocalFsDeltaReceived += _delta => Dispatcher.UIThread.Post(() =>
        {
            _ = RefreshLocalDirAsync();
        });

        _client.RemoteStealthChanged += (eid, enabled) => Dispatcher.UIThread.Post(() =>
        {
            var p = Peers.FirstOrDefault(x => x.EndpointId == eid);
            if (p is not null) p.IsRemoteStealth = enabled;
            if (SelectedPeer?.EndpointId == eid)
            {
                ShowToast(enabled ? $"{p?.DisplayName} paused sharing" : $"{p?.DisplayName} resumed sharing");
                _ = RefreshRemoteDirAsync();
            }
        });

        _client.PairRequestReceived += req => Dispatcher.UIThread.Post(() =>
        {
            PendingPair = req;
            ApprovalFolderKind = "dedicated_subfolder";
            ApprovalPermission = TeleportPermissions.FullPortal;
            ActiveOverlay = PortalOverlayKind.PairApproval;
            if (_settings?.PlaySounds ?? true) PortalSoundNative.Play(PortalSoundKind.PairRequest);
            HasUnreadBadge = true;
            TrayStateChanged?.Invoke();
            ShowWindowRequested?.Invoke();
        });

        _client.TransferUpdated += prog => Dispatcher.UIThread.Post(() =>
        {
            var existing = ActiveTransfers.FirstOrDefault(t => t.TransferId == prog.TransferId);
            if (prog.State is "completed" or "failed" or "cancelled")
            {
                if (existing is not null) ActiveTransfers.Remove(existing);
                if (prog.State == "completed")
                {
                    if (_settings?.PlaySounds ?? true)
                    {
                        PortalSoundNative.Play(prog.Direction == "push" ? PortalSoundKind.Send : PortalSoundKind.Receive);
                    }
                    if (prog.Direction == "pull" && !IsWindowVisible && (_settings?.ShowTrayBadge ?? true))
                    {
                        HasUnreadBadge = true;
                        TrayStateChanged?.Invoke();
                    }
                    if (prog.Direction == "pull" && !string.IsNullOrWhiteSpace(prog.LocalPath) && File.Exists(prog.LocalPath))
                    {
                        LastReceivedFileName = Path.GetFileName(prog.LocalPath);
                        LastReceivedLocalPath = prog.LocalPath;
                        LastReceivedSizeLabel = FileItemViewModel.FormatBytes(prog.TotalBytes);
                        IsReceivedBannerVisible = true;
                        if (!IsSplitView && !IsLocalTabActive)
                        {
                            HasNewLocalBadge = true;
                        }
                    }
                    ShowToast($"{(prog.Direction == "push" ? "Sent" : "Received")} {Path.GetFileName(prog.RelPath)}");
                    _ = RefreshRemoteDirAsync();
                    _ = RefreshLocalDirAsync();
                }
                else if (prog.State == "failed")
                {
                    if (_settings?.PlaySounds ?? true) PortalSoundNative.Play(PortalSoundKind.Error);
                    ShowToast($"Transfer failed: {prog.Error ?? "error"}");
                }
            }
            else
            {
                if (existing is not null)
                {
                    existing.Update(prog);
                }
                else
                {
                    ActiveTransfers.Add(new TransferItemViewModel(prog));
                }
            }
        });
    }

    partial void OnActiveOverlayChanged(PortalOverlayKind value)
    {
        OnPropertyChanged(nameof(IsNoOverlayOpen));
        OnPropertyChanged(nameof(IsPeerSwitcherOpen));
        OnPropertyChanged(nameof(IsSettingsOpen));
        OnPropertyChanged(nameof(IsHistoryOpen));
        OnPropertyChanged(nameof(IsPairApprovalOpen));
        OnPropertyChanged(nameof(IsPreviewOpen));
    }

    private void RemoveFromNearby(string endpointId)
    {
        var existing = NearbyPeers.FirstOrDefault(x => x.EndpointId == endpointId);
        if (existing is not null) NearbyPeers.Remove(existing);
    }

    partial void OnSelectedPeerChanged(PeerItemViewModel? value)
    {
        NotifySelectedPeerVisuals();
        OnPropertyChanged(nameof(ShowNoPeerState));
        OnPropertyChanged(nameof(ShowEmptyRemoteState));
        OnPropertyChanged(nameof(DropBannerText));
        OnPropertyChanged(nameof(LocalTabTitle));
        OnPropertyChanged(nameof(RemoteTabTitle));
    }

    partial void OnLocalRootPathChanged(string value) => OnPropertyChanged(nameof(LocalBreadcrumb));

    partial void OnIsLocalTabActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLocalPane));
        OnPropertyChanged(nameof(ShowRemotePane));
        OnPropertyChanged(nameof(IsViewingRemoteTab));
        OnPropertyChanged(nameof(IsViewingLocalTab));
        if (value)
        {
            HasNewLocalBadge = false;
            _ = RefreshLocalDirAsync();
        }
    }

    partial void OnRemotePathChanged(string value)
    {
        OnPropertyChanged(nameof(RemoteBreadcrumb));
        OnPropertyChanged(nameof(CanNavigateRemoteUp));
    }

    partial void OnLocalPathChanged(string value)
    {
        OnPropertyChanged(nameof(LocalBreadcrumb));
        OnPropertyChanged(nameof(CanNavigateLocalUp));
    }

    partial void OnSearchFilterChanged(string value) => ApplyRemoteFilter();

    partial void OnIsSplitViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCompactTabs));
        OnPropertyChanged(nameof(ShowLocalPane));
        OnPropertyChanged(nameof(ShowRemotePane));
        LayoutRequested?.Invoke();
    }
    partial void OnIsAlwaysOnTopChanged(bool value) => LayoutRequested?.Invoke();
    partial void OnWindowOpacityChanged(double value) => LayoutRequested?.Invoke();
    partial void OnCornerAnchorChanged(string value) => LayoutRequested?.Invoke();

    partial void OnIsStealthModeChanged(bool value) => TrayStateChanged?.Invoke();

    private void NotifySelectedPeerVisuals()
    {
        OnPropertyChanged(nameof(SelectedPeerName));
        OnPropertyChanged(nameof(SelectedPeerTelemetry));
        OnPropertyChanged(nameof(SelectedPeerTooltip));
        OnPropertyChanged(nameof(SelectedPeerDotBrush));
    }

    private void ApplySettingsToUi(AppSettings s)
    {
        SelfDisplayName = s.DisplayName;
        IsAlwaysOnTop = s.AlwaysOnTop;
        IsStealthMode = s.StealthMode;
        WindowOpacity = Math.Clamp(s.WindowOpacity, 0.45, 1.0);
        CornerAnchor = s.CornerAnchor;
        PortalWidth = Math.Clamp(s.PortalWidth, 340, 900);
        PortalHeight = Math.Clamp(s.PortalHeight, 380, 950);
    }

    public async Task SavePortalSizeAsync(double compactWidth, double height)
    {
        if (_settings is null) return;
        double w = Math.Clamp(Math.Round(compactWidth), 340, 900);
        double h = Math.Clamp(Math.Round(height), 380, 950);
        if (Math.Abs(w - _settings.PortalWidth) < 2 && Math.Abs(h - _settings.PortalHeight) < 2) return;

        var updated = _settings with { PortalWidth = w, PortalHeight = h };
        _settings = updated;
        PortalWidth = w;
        PortalHeight = h;
        try
        {
            await _client.UpdateSettingsAsync(updated);
        }
        catch { }
    }

    private void OnSettingsSaved(AppSettings saved)
    {
        _settings = saved;
        ApplySettingsToUi(saved);
        if (_hotkeys is not null)
        {
            _hotkeys.Register(saved.GlobalHotkey);
        }
        ShowToast("Settings saved");
        LayoutRequested?.Invoke();
    }

    public async Task HandleIncomingUriAsync(string raw)
    {
        if (raw.StartsWith("teleport://pair/", StringComparison.OrdinalIgnoreCase))
        {
            PasteTicketText = raw;
            ActiveOverlay = PortalOverlayKind.PeerSwitcher;
            ShowWindowRequested?.Invoke();
            await Task.CompletedTask;
        }
        else if (raw == "SHOW")
        {
            ShowWindowRequested?.Invoke();
        }
    }

    public void ClearUnreadBadge()
    {
        if (HasUnreadBadge)
        {
            HasUnreadBadge = false;
            TrayStateChanged?.Invoke();
        }
    }

    [RelayCommand]
    public void TogglePeerSwitcher()
    {
        ActiveOverlay = ActiveOverlay == PortalOverlayKind.PeerSwitcher
            ? PortalOverlayKind.None
            : PortalOverlayKind.PeerSwitcher;
        if (IsPeerSwitcherOpen)
        {
            _ = RefreshInviteTicketAsync();
        }
    }

    [RelayCommand]
    public void ToggleSplitView() => IsSplitView = !IsSplitView;

    [RelayCommand]
    public void TogglePin() => IsAlwaysOnTop = !IsAlwaysOnTop;

    [RelayCommand]
    public async Task ToggleStealthAsync()
    {
        bool target = !IsStealthMode;
        try
        {
            await _client.SetStealthModeAsync(target);
            IsStealthMode = target;
            ShowToast(target ? "Stealth mode ON (sharing paused)" : "Stealth mode OFF (sharing active)");
        }
        catch (Exception ex)
        {
            ShowToast($"Stealth toggle failed: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task ToggleHistoryAsync()
    {
        if (ActiveOverlay == PortalOverlayKind.History)
        {
            ActiveOverlay = PortalOverlayKind.None;
            return;
        }
        ActiveOverlay = PortalOverlayKind.History;
        try
        {
            var items = await _client.GetTransferHistoryAsync(80);
            HistoryItems.Clear();
            foreach (var i in items) HistoryItems.Add(new HistoryItemViewModel(i));
        }
        catch (Exception ex)
        {
            ShowToast($"History error: {ex.Message}");
        }
    }

    [RelayCommand]
    public void OpenSettings()
    {
        if (ActiveOverlay == PortalOverlayKind.Settings)
        {
            ActiveOverlay = PortalOverlayKind.None;
            return;
        }
        if (_settings is not null)
        {
            SettingsVm.LoadFrom(_settings, SelfEndpointId);
        }
        ActiveOverlay = PortalOverlayKind.Settings;
    }

    [RelayCommand]
    public void CloseOverlay() => ActiveOverlay = PortalOverlayKind.None;

    [RelayCommand]
    public void HideToTray() => HideToTrayRequested?.Invoke();

    [RelayCommand]
    public void ShowRemoteTab() => IsLocalTabActive = false;

    [RelayCommand]
    public void ShowLocalTab() => IsLocalTabActive = true;

    [RelayCommand]
    public void DismissReceivedBanner() => IsReceivedBannerVisible = false;

    [RelayCommand]
    public void PreviewLastReceived()
    {
        if (!string.IsNullOrWhiteSpace(LastReceivedLocalPath))
        {
            PreviewLocalPath(LastReceivedLocalPath);
        }
    }

    [RelayCommand]
    public void OpenLastReceived()
    {
        if (!string.IsNullOrWhiteSpace(LastReceivedLocalPath))
        {
            OpenFileExternal(LastReceivedLocalPath);
        }
    }

    [RelayCommand]
    public void RevealLastReceived()
    {
        if (!string.IsNullOrWhiteSpace(LastReceivedLocalPath))
        {
            RevealInExplorer(LastReceivedLocalPath);
        }
    }

    [RelayCommand]
    public void OpenLocalShareFolder()
    {
        string path = !string.IsNullOrWhiteSpace(LocalRootPath)
            ? LocalRootPath
            : (_settings?.ShareRoot ?? "");
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"Cannot open folder: {ex.Message}");
        }
    }

    public void OpenFileExternal(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            ShowToast("File not found on disk");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(Path.GetFullPath(fullPath)) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"Cannot open file: {ex.Message}");
        }
    }

    public void RevealInExplorer(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            OpenLocalShareFolder();
            return;
        }
        try
        {
            string normalized = Path.GetFullPath(fullPath);
            if (File.Exists(normalized))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{normalized}\"") { UseShellExecute = true });
            }
            else
            {
                string? dir = Path.GetDirectoryName(normalized);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                }
                else
                {
                    OpenLocalShareFolder();
                }
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Cannot reveal file: {ex.Message}");
        }
    }

    public static bool IsImageMedia(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif";

    public static bool IsVideoMedia(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() is ".mp4" or ".mov" or ".mkv" or ".webm" or ".avi";

    public static bool IsAudioMedia(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() is ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" or ".aac";

    public static bool IsHoverPreviewMedia(string fileName) =>
        IsImageMedia(fileName) || IsVideoMedia(fileName) || IsAudioMedia(fileName);

    public string GetFullLocalPath(FileItemViewModel item) => ResolveFullLocalPath(item);

    public Stream? OpenRemoteStreamForPreview(FileItemViewModel item)
    {
        if (SelectedPeer is null || item.IsDir) return null;
        return _client.OpenPullStream(SelectedPeer.EndpointId, item.RelPath);
    }

    private string ResolveFullLocalPath(FileItemViewModel item)
    {
        string baseRoot = !string.IsNullOrWhiteSpace(LocalRootPath)
            ? LocalRootPath
            : (_settings?.ShareRoot ?? "");
        return Path.Combine(baseRoot, item.RelPath.Replace('/', Path.DirectorySeparatorChar));
    }

    public void PreviewLocalPath(string fullPath)
    {
        PreviewVm.ShowLocalFile(fullPath);
        ActiveOverlay = PortalOverlayKind.FilePreview;
    }

    [RelayCommand]
    public void PreviewLocalItem(FileItemViewModel item)
    {
        if (item.IsDir)
        {
            LocalPath = item.RelPath;
            _ = RefreshLocalDirAsync();
            return;
        }
        PreviewLocalPath(ResolveFullLocalPath(item));
    }

    [RelayCommand]
    public void OpenLocalItem(FileItemViewModel item)
    {
        if (item.IsDir)
        {
            LocalPath = item.RelPath;
            _ = RefreshLocalDirAsync();
            return;
        }
        OpenFileExternal(ResolveFullLocalPath(item));
    }

    [RelayCommand]
    public void RevealLocalItem(FileItemViewModel item) =>
        RevealInExplorer(ResolveFullLocalPath(item));

    [RelayCommand]
    public async Task PeekRemoteItemAsync(FileItemViewModel item)
    {
        if (SelectedPeer is null || item.IsDir) return;
        string peerId = SelectedPeer.EndpointId;
        ActiveOverlay = PortalOverlayKind.FilePreview;
        await PreviewVm.ShowRemotePeekAsync(item, () => _client.OpenPullStream(peerId, item.RelPath));
    }

    private async Task SaveRemoteFromPreviewAsync(FileItemViewModel item)
    {
        await QuickPullAsync(item);
        string destDir = !string.IsNullOrWhiteSpace(_settings?.PullDestination)
            ? _settings.PullDestination
            : (!string.IsNullOrWhiteSpace(LocalRootPath) ? LocalRootPath : (_settings?.ShareRoot ?? ""));
        string savedPath = Path.Combine(destDir, item.Name);
        if (File.Exists(savedPath))
        {
            PreviewVm.ShowLocalFile(savedPath);
        }
    }

    [RelayCommand]
    public void PreviewHistoryItem(HistoryItemViewModel item)
    {
        if (!string.IsNullOrWhiteSpace(item.LocalPath))
        {
            PreviewLocalPath(item.LocalPath);
        }
    }

    [RelayCommand]
    public void OpenHistoryItem(HistoryItemViewModel item)
    {
        if (!string.IsNullOrWhiteSpace(item.LocalPath))
        {
            OpenFileExternal(item.LocalPath);
        }
    }

    [RelayCommand]
    public void RevealHistoryItem(HistoryItemViewModel item)
    {
        if (!string.IsNullOrWhiteSpace(item.LocalPath))
        {
            RevealInExplorer(item.LocalPath);
        }
    }

    [RelayCommand]
    public async Task SelectPeerAsync(PeerItemViewModel peer)
    {
        SelectedPeer = peer;
        RemotePath = "";
        LocalPath = "";
        ActiveOverlay = PortalOverlayKind.None;

        await RefreshLocalDirAsync();

        try
        {
            var tel = await _client.GetPeerTelemetryAsync(peer.EndpointId);
            peer.UpdateTelemetry(tel);
            NotifySelectedPeerVisuals();
        }
        catch { }

        await RefreshRemoteDirAsync();

        try
        {
            await _client.SubscribeRemoteWatchAsync(peer.EndpointId);
        }
        catch { }
    }

    [RelayCommand]
    public async Task RefreshRemoteDirAsync()
    {
        if (SelectedPeer is null) return;
        IsLoadingRemote = true;
        RemoteError = null;
        OnPropertyChanged(nameof(ShowEmptyRemoteState));

        try
        {
            var listing = await _client.ListRemoteDirAsync(SelectedPeer.EndpointId, RemotePath);
            _allRemoteItems = listing.Entries.Select(e => new FileItemViewModel(e)).ToList();
            ApplyRemoteFilter();

            var tel = await _client.GetPeerTelemetryAsync(SelectedPeer.EndpointId);
            SelectedPeer.UpdateTelemetry(tel);
            NotifySelectedPeerVisuals();
        }
        catch (Exception ex)
        {
            _allRemoteItems = [];
            RemoteEntries.Clear();
            RemoteError = ex.Message;
        }
        finally
        {
            IsLoadingRemote = false;
            OnPropertyChanged(nameof(ShowEmptyRemoteState));
        }
    }

    private void ApplyRemoteFilter()
    {
        string q = SearchFilter.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allRemoteItems
            : _allRemoteItems.Where(i => i.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        RemoteEntries.Clear();
        foreach (var item in filtered) RemoteEntries.Add(item);

        if (SelectedPeer is not null)
        {
            StartRemoteThumbnailLoad(SelectedPeer.EndpointId, filtered);
        }
    }

    [RelayCommand]
    public async Task RefreshLocalDirAsync()
    {
        try
        {
            var listing = await _client.ListLocalDirAsync(LocalPath, SelectedPeer?.EndpointId);
            if (!string.IsNullOrWhiteSpace(listing.RootPath))
            {
                LocalRootPath = listing.RootPath;
            }
            var items = listing.Entries.Select(e => new FileItemViewModel(e)).ToList();
            LocalEntries.Clear();
            foreach (var item in items) LocalEntries.Add(item);
            StartLocalThumbnailLoad(items);
        }
        catch { }
    }

    private void StartLocalThumbnailLoad(List<FileItemViewModel> items)
    {
        _localThumbCts?.Cancel();
        _localThumbCts = new CancellationTokenSource();
        var token = _localThumbCts.Token;

        foreach (var item in items)
        {
            if (item.IsDir) continue;
            string fullPath = ResolveFullLocalPath(item);
            string key = $"local:{fullPath}:{item.ModifiedUnixMs}";

            if (TryGetCachedThumb(key, out var cached))
            {
                item.ThumbnailBitmap = cached;
                continue;
            }

            _ = Task.Run(async () =>
            {
                bool acquired = false;
                try
                {
                    await _thumbGate.WaitAsync(token);
                    acquired = true;
                    if (token.IsCancellationRequested || !File.Exists(fullPath)) return;

                    Bitmap? bmp = null;
                    if (IsImageMedia(item.Name))
                    {
                        byte[] bytes = File.ReadAllBytes(fullPath);
                        using var ms = new MemoryStream(bytes);
                        bmp = Bitmap.DecodeToWidth(ms, 180);
                    }
                    else
                    {
                        var thumb = ShellThumbnailNative.TryGetThumbnailBgra(fullPath, 180, 140, thumbnailOnly: false);
                        if (thumb is { Width: > 0, Height: > 0 } t)
                        {
                            bmp = BgraBitmapHelper.CreateWriteableBitmap(t.Width, t.Height, t.BgraPixels);
                        }
                    }

                    if (bmp is not null)
                    {
                        if (token.IsCancellationRequested)
                        {
                            bmp.Dispose();
                            return;
                        }
                        var captured = bmp;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!token.IsCancellationRequested)
                            {
                                PutCachedThumb(key, captured);
                                item.ThumbnailBitmap = captured;
                            }
                            else
                            {
                                captured.Dispose();
                            }
                        });
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    if (acquired) _thumbGate.Release();
                }
            }, token);
        }
    }

    private void StartRemoteThumbnailLoad(string peerId, List<FileItemViewModel> items)
    {
        _remoteThumbCts?.Cancel();
        _remoteThumbCts = new CancellationTokenSource();
        var token = _remoteThumbCts.Token;

        foreach (var item in items)
        {
            if (item.IsDir || !IsImageMedia(item.Name) || item.SizeBytes > MaxRemoteThumbImageBytes) continue;
            string key = $"remote:{peerId}:{item.RelPath}:{item.ModifiedUnixMs}";

            if (TryGetCachedThumb(key, out var cached))
            {
                item.ThumbnailBitmap = cached;
                continue;
            }

            _ = Task.Run(async () =>
            {
                bool acquired = false;
                try
                {
                    await _thumbGate.WaitAsync(token);
                    acquired = true;
                    if (token.IsCancellationRequested) return;

                    using var src = _client.OpenPullStream(peerId, item.RelPath);
                    using var ms = new MemoryStream();
                    byte[] buf = new byte[64 * 1024];
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        int n = await src.ReadAsync(buf, token);
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                    }
                    if (ms.Length == 0 || token.IsCancellationRequested) return;

                    ms.Position = 0;
                    var bmp = Bitmap.DecodeToWidth(ms, 180);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested)
                        {
                            PutCachedThumb(key, bmp);
                            item.ThumbnailBitmap = bmp;
                        }
                        else
                        {
                            bmp.Dispose();
                        }
                    });
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    if (acquired) _thumbGate.Release();
                }
            }, token);
        }
    }

    private bool TryGetCachedThumb(string key, out Bitmap? bitmap)
    {
        lock (_thumbCache)
        {
            if (_thumbCache.TryGetValue(key, out var found))
            {
                _thumbLru.Remove(key);
                _thumbLru.AddLast(key);
                bitmap = found;
                return true;
            }
        }
        bitmap = null;
        return false;
    }

    private void PutCachedThumb(string key, Bitmap bitmap)
    {
        lock (_thumbCache)
        {
            if (_thumbCache.ContainsKey(key))
            {
                _thumbLru.Remove(key);
            }
            _thumbCache[key] = bitmap;
            _thumbLru.AddLast(key);

            while (_thumbLru.Count > MaxThumbnailCache)
            {
                string oldestKey = _thumbLru.First!.Value;
                _thumbLru.RemoveFirst();
                if (_thumbCache.Remove(oldestKey, out var evicted) && !ReferenceEquals(evicted, bitmap))
                {
                    evicted.Dispose();
                }
            }
        }
    }

    [RelayCommand]
    public async Task NavigateRemoteUpAsync()
    {
        if (string.IsNullOrEmpty(RemotePath)) return;
        int idx = RemotePath.LastIndexOf('/');
        RemotePath = idx > 0 ? RemotePath[..idx] : "";
        await RefreshRemoteDirAsync();
    }

    [RelayCommand]
    public async Task NavigateLocalUpAsync()
    {
        if (string.IsNullOrEmpty(LocalPath)) return;
        int idx = LocalPath.LastIndexOf('/');
        LocalPath = idx > 0 ? LocalPath[..idx] : "";
        await RefreshLocalDirAsync();
    }

    public async Task ActivateRemoteItemAsync(FileItemViewModel item)
    {
        if (item.IsDir)
        {
            RemotePath = item.RelPath;
            await RefreshRemoteDirAsync();
        }
        else
        {
            await QuickPullAsync(item);
        }
    }

    public Task ActivateLocalItemAsync(FileItemViewModel item)
    {
        if (item.IsDir)
        {
            LocalPath = item.RelPath;
            return RefreshLocalDirAsync();
        }
        PreviewLocalItem(item);
        return Task.CompletedTask;
    }

    [RelayCommand]
    public async Task QuickPullAsync(FileItemViewModel item)
    {
        if (SelectedPeer is null || item.IsDir) return;
        string destDir = !string.IsNullOrWhiteSpace(_settings?.PullDestination)
            ? _settings.PullDestination
            : (!string.IsNullOrWhiteSpace(LocalRootPath) ? LocalRootPath : (_settings?.ShareRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));
        Directory.CreateDirectory(destDir);
        string destPath = Path.Combine(destDir, item.Name);

        try
        {
            ShowToast($"Pulling {item.Name}…");
            await _client.PullFileAsync(SelectedPeer.EndpointId, item.RelPath, destPath);
        }
        catch (Exception ex)
        {
            ShowToast($"Pull failed: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task QuickPushLocalAsync(FileItemViewModel localItem)
    {
        if (SelectedPeer is null) return;
        string fullPath = ResolveFullLocalPath(localItem);
        await HandleExternalDropAsync([fullPath], RemotePath);
    }

    // --- Selection, Multi-Select, Context Menus & Ctrl+V Paste-to-Teleport ---
    public void SelectItem(FileItemViewModel item, bool isRemote, bool toggleModifier, bool rangeModifier)
    {
        var list = isRemote ? RemoteEntries : LocalEntries;
        var anchor = isRemote ? _lastSelectedRemote : _lastSelectedLocal;

        if (rangeModifier && anchor is not null)
        {
            int a = list.IndexOf(anchor);
            int b = list.IndexOf(item);
            if (a >= 0 && b >= 0)
            {
                int start = Math.Min(a, b);
                int end = Math.Max(a, b);
                if (!toggleModifier)
                {
                    foreach (var x in list) x.IsSelected = false;
                }
                for (int i = start; i <= end; i++) list[i].IsSelected = true;
            }
        }
        else if (toggleModifier)
        {
            item.IsSelected = !item.IsSelected;
        }
        else
        {
            foreach (var x in list) x.IsSelected = ReferenceEquals(x, item);
        }

        if (isRemote) _lastSelectedRemote = item;
        else _lastSelectedLocal = item;
        UpdateSelectionCounts();
    }

    [RelayCommand]
    public void ClearSelection()
    {
        foreach (var x in LocalEntries) x.IsSelected = false;
        foreach (var x in RemoteEntries) x.IsSelected = false;
        UpdateSelectionCounts();
    }

    private void UpdateSelectionCounts()
    {
        SelectedLocalCount = LocalEntries.Count(x => x.IsSelected);
        SelectedRemoteCount = RemoteEntries.Count(x => x.IsSelected);
        OnPropertyChanged(nameof(HasMultiSelection));
        OnPropertyChanged(nameof(CanSendSelected));
        OnPropertyChanged(nameof(CanPullSelected));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    [RelayCommand]
    public async Task SendSelectedLocalAsync()
    {
        var selected = LocalEntries.Where(x => x.IsSelected).ToList();
        if (selected.Count == 0 || SelectedPeer is null) return;
        var paths = selected.Select(ResolveFullLocalPath).ToList();
        ShowToast($"Sending {paths.Count} item(s)…");
        await HandleExternalDropAsync(paths, RemotePath);
        ClearSelection();
    }

    [RelayCommand]
    public async Task PullSelectedRemoteAsync()
    {
        var selected = RemoteEntries.Where(x => x.IsSelected && x.IsFile).ToList();
        if (selected.Count == 0 || SelectedPeer is null) return;
        ShowToast($"Pulling {selected.Count} file(s)…");
        foreach (var item in selected)
        {
            await QuickPullAsync(item);
        }
        ClearSelection();
    }

    [RelayCommand]
    public void CopyLocalPath(FileItemViewModel item)
    {
        string path = ResolveFullLocalPath(item);
        CopyToClipboardRequested?.Invoke(path);
        ShowToast("Copied local path");
    }

    [RelayCommand]
    public async Task DeleteLocalItemAsync(FileItemViewModel item)
    {
        string path = ResolveFullLocalPath(item);
        try
        {
            if (item.IsDir && Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
            ShowToast($"Deleted {item.Name}");
            await RefreshLocalDirAsync();
            UpdateSelectionCounts();
        }
        catch (Exception ex)
        {
            ShowToast($"Delete failed: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task DeleteRemoteItemAsync(FileItemViewModel item)
    {
        if (SelectedPeer is null) return;
        try
        {
            await _client.DeleteRemoteEntryAsync(SelectedPeer.EndpointId, item.RelPath);
            ShowToast($"Deleted {item.Name} on peer");
            await RefreshRemoteDirAsync();
            UpdateSelectionCounts();
        }
        catch (Exception ex)
        {
            ShowToast($"Remote delete failed: {ex.Message}");
        }
    }

    public async Task HandleClipboardPasteAsync()
    {
        var payload = ClipboardNative.TryReadClipboard();
        if (payload is null || !payload.HasContent)
        {
            ShowToast("Clipboard is empty");
            return;
        }

        if (payload.Text is { } txt && txt.Trim().StartsWith("teleport://pair/", StringComparison.OrdinalIgnoreCase))
        {
            await HandleIncomingUriAsync(txt.Trim());
            return;
        }

        if (SelectedPeer is null)
        {
            ShowToast("Pair with a peer first");
            return;
        }

        if (payload.FilePaths is { Count: > 0 } files)
        {
            ShowToast($"Teleporting {files.Count} file(s) from clipboard…");
            await HandleExternalDropAsync(files, RemotePath);
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "TeleportClipboard");
        Directory.CreateDirectory(tempDir);

        if (payload.ImageBgra is { Width: > 0, Height: > 0 } img)
        {
            string fileName = $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png";
            string tempPath = Path.Combine(tempDir, fileName);
            try
            {
                using var wb = BgraBitmapHelper.CreateWriteableBitmap(img.Width, img.Height, img.Pixels);
                wb.Save(tempPath);
                ShowToast($"Teleporting {fileName}…");
                await HandleExternalDropAsync([tempPath], RemotePath);
            }
            catch (Exception ex)
            {
                ShowToast($"Screenshot paste failed: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(payload.Text))
        {
            string fileName = $"Clipboard_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
            string tempPath = Path.Combine(tempDir, fileName);
            try
            {
                await File.WriteAllTextAsync(tempPath, payload.Text);
                ShowToast($"Teleporting {fileName}…");
                await HandleExternalDropAsync([tempPath], RemotePath);
            }
            catch (Exception ex)
            {
                ShowToast($"Text paste failed: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }

    public async Task HandleExternalDropAsync(IEnumerable<string> paths, string? targetSubfolder = null)
    {
        if (SelectedPeer is null)
        {
            ShowToast("Select or pair a peer first");
            return;
        }
        string baseRel = (targetSubfolder ?? RemotePath).Trim('/');
        string peerId = SelectedPeer.EndpointId;

        foreach (string rawPath in paths)
        {
            if (File.Exists(rawPath))
            {
                string fileName = Path.GetFileName(rawPath);
                string remoteRel = string.IsNullOrEmpty(baseRel) ? fileName : $"{baseRel}/{fileName}";
                try
                {
                    await _client.PushFileAsync(peerId, rawPath, remoteRel);
                }
                catch (Exception ex)
                {
                    ShowToast($"Push failed: {ex.Message}");
                }
            }
            else if (Directory.Exists(rawPath))
            {
                string dirName = Path.GetFileName(rawPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string remoteDirBase = string.IsNullOrEmpty(baseRel) ? dirName : $"{baseRel}/{dirName}";
                try
                {
                    await _client.CreateRemoteDirAsync(peerId, remoteDirBase);
                }
                catch { }

                foreach (string file in Directory.EnumerateFiles(rawPath, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(rawPath, file).Replace('\\', '/');
                    string remoteRel = $"{remoteDirBase}/{rel}";
                    try
                    {
                        await _client.PushFileAsync(peerId, file, remoteRel);
                    }
                    catch (Exception ex)
                    {
                        ShowToast($"Push failed: {ex.Message}");
                    }
                }
            }
        }
    }

    /// <summary>
    /// Initiates a native Win32 OLE Virtual File Drag-Out using `IStream` so dragging
    /// any remote file onto Desktop, Explorer, or another app streams lazily on drop.
    /// </summary>
    public void StartDragOut(FileItemViewModel item)
    {
        if (SelectedPeer is null || item.IsDir) return;
        string peerId = SelectedPeer.EndpointId;

        var itemsToDrag = item.IsSelected
            ? RemoteEntries.Where(x => x.IsSelected && x.IsFile).ToList()
            : [item];
        if (itemsToDrag.Count == 0) itemsToDrag.Add(item);

        var descriptors = itemsToDrag.Select(f =>
        {
            string relPath = f.RelPath;
            var dt = f.ModifiedUnixMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)f.ModifiedUnixMs)
                : DateTimeOffset.UtcNow;
            return new VirtualFileDescriptor(
                f.Name,
                (long)f.SizeBytes,
                dt,
                () => _client.OpenPullStream(peerId, relPath));
        }).ToList();

        try
        {
            uint effect = OleVirtualFileDragOut.DoDragDrop(descriptors);
            if (effect != OleVirtualFileDragOut.DROPEFFECT_NONE)
            {
                ShowToast(descriptors.Count == 1
                    ? $"Teleported {descriptors[0].FileName}"
                    : $"Teleported {descriptors.Count} files");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Drag-out error: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task RefreshInviteTicketAsync()
    {
        try
        {
            var inv = await _client.CreateInviteTicketAsync();
            MyInviteTicket = inv.Ticket;
        }
        catch { }
    }

    [RelayCommand]
    public void CopyMyInvite()
    {
        if (!string.IsNullOrEmpty(MyInviteTicket))
        {
            CopyToClipboardRequested?.Invoke(MyInviteTicket);
            ShowToast("Invite code copied!");
        }
    }

    [RelayCommand]
    public async Task PairWithPasteTicketAsync()
    {
        string raw = PasteTicketText.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            ShowToast("Paste a teleport:// invite code first");
            return;
        }
        FolderMapping mapping = BuildMapping(PairFolderKind, "Peer", PairCustomPath);
        try
        {
            ShowToast("Connecting to peer…");
            var res = await _client.PairWithTicketAsync(raw, PairPermission, mapping);
            if (res.Accepted)
            {
                PasteTicketText = "";
                ShowToast($"Paired with {res.DisplayName} (SAS {res.SasCode})");
                var peers = await _client.ListPeersAsync();
                var added = peers.FirstOrDefault(p => p.EndpointId == res.EndpointId);
                if (added is not null)
                {
                    var vm = Peers.FirstOrDefault(p => p.EndpointId == added.EndpointId);
                    if (vm is null) { vm = new PeerItemViewModel(added); Peers.Add(vm); }
                    RemoveFromNearby(added.EndpointId);
                    await SelectPeerAsync(vm);
                }
            }
            else
            {
                ShowToast($"Pair declined: {res.Reason ?? "rejected"}");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Pair failed: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task PairWithNearbyAsync(NearbyPeer nearby)
    {
        FolderMapping mapping = BuildMapping(PairFolderKind, nearby.DisplayName, PairCustomPath);
        try
        {
            ShowToast($"Sending pair request to {nearby.DisplayName}…");
            var res = await _client.PairWithNearbyAsync(nearby, PairPermission, mapping);
            if (res.Accepted)
            {
                ShowToast($"Paired with {res.DisplayName}!");
            }
            else
            {
                ShowToast($"Declined: {res.Reason ?? "rejected"}");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Nearby pair error: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task AcceptPendingPairAsync()
    {
        if (PendingPair is null) return;
        var req = PendingPair;
        FolderMapping mapping = BuildMapping(ApprovalFolderKind, req.DisplayName, ApprovalCustomPath);
        try
        {
            await _client.AcceptPairAsync(req.EndpointId, ApprovalPermission, mapping);
            PendingPair = null;
            ActiveOverlay = PortalOverlayKind.None;
            ShowToast($"Paired with {req.DisplayName}");
        }
        catch (Exception ex)
        {
            ShowToast($"Accept failed: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task RejectPendingPairAsync()
    {
        if (PendingPair is null) return;
        var req = PendingPair;
        try
        {
            await _client.RejectPairAsync(req.EndpointId, "declined");
        }
        catch { }
        PendingPair = null;
        ActiveOverlay = PortalOverlayKind.None;
    }

    [RelayCommand]
    public async Task CancelTransferAsync(TransferItemViewModel tx)
    {
        try
        {
            await _client.CancelTransferAsync(tx.TransferId);
            ActiveTransfers.Remove(tx);
        }
        catch { }
    }

    private static FolderMapping BuildMapping(string kind, string peerName, string customPath) => kind switch
    {
        "shared_root" => FolderMapping.SharedRoot(),
        "custom_path" when !string.IsNullOrWhiteSpace(customPath) => FolderMapping.CustomPath(customPath.Trim()),
        _ => FolderMapping.DedicatedSubfolder(peerName)
    };

    public void ShowToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        StatusToastText = message;
        IsStatusToastVisible = true;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2600, token);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested) IsStatusToastVisible = false;
                });
            }
            catch (TaskCanceledException) { }
        });
    }

    public void Dispose()
    {
        _toastCts?.Cancel();
        _localThumbCts?.Cancel();
        _remoteThumbCts?.Cancel();
        lock (_thumbCache)
        {
            foreach (var bmp in _thumbCache.Values) bmp.Dispose();
            _thumbCache.Clear();
            _thumbLru.Clear();
        }
        _thumbGate.Dispose();
        PreviewVm.Dispose();
        _hotkeys?.Dispose();
        _client.Dispose();
    }
}
