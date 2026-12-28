using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Teleport.CoreBridge.Models;

namespace Teleport.App.ViewModels;

public sealed partial class PeerItemViewModel : ObservableObject
{
    public PeerRecord Record { get; private set; }
    public string EndpointId => Record.EndpointId;
    public string ShortId => EndpointId.Length > 10 ? EndpointId[..10] + "…" : EndpointId;

    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private string _permission = TeleportPermissions.FullPortal;
    [ObservableProperty] private string _connectionMode = TeleportConnectionModes.Offline;
    [ObservableProperty] private ulong? _rttMs;
    [ObservableProperty] private string? _remoteAddr;
    [ObservableProperty] private bool _isRemoteStealth;

    public PeerItemViewModel(PeerRecord record)
    {
        Record = record;
        DisplayName = record.DisplayName;
        Permission = record.Permission;
    }

    public void UpdateRecord(PeerRecord record)
    {
        Record = record;
        DisplayName = record.DisplayName;
        Permission = record.Permission;
        OnPropertyChanged(nameof(FolderSummary));
        OnPropertyChanged(nameof(PermissionLabel));
    }

    public void UpdateTelemetry(PathTelemetry tel)
    {
        ConnectionMode = tel.Mode;
        RttMs = tel.RttMs;
        RemoteAddr = tel.RemoteAddr;
        OnPropertyChanged(nameof(StatusDotBrush));
        OnPropertyChanged(nameof(TelemetryLabel));
        OnPropertyChanged(nameof(TelemetryTooltip));
    }

    public IBrush StatusDotBrush => ConnectionMode switch
    {
        TeleportConnectionModes.DirectLan or TeleportConnectionModes.DirectWan
            => new SolidColorBrush(Color.Parse("#10B981")),
        TeleportConnectionModes.Relayed
            => new SolidColorBrush(Color.Parse("#F59E0B")),
        _ => new SolidColorBrush(Color.Parse("#64748B"))
    };

    public string TelemetryLabel => ConnectionMode switch
    {
        TeleportConnectionModes.DirectLan => RttMs is { } ms ? $"LAN • {ms}ms" : "LAN Direct",
        TeleportConnectionModes.DirectWan => RttMs is { } ms ? $"Direct • {ms}ms" : "Direct WAN",
        TeleportConnectionModes.Relayed => RttMs is { } ms ? $"Relay • {ms}ms" : "Relayed",
        _ => "Offline"
    };

    public string TelemetryTooltip =>
        $"{DisplayName} ({ShortId})\nPath: {TelemetryLabel}" +
        (RemoteAddr is not null ? $"\nEndpoint: {RemoteAddr}" : "") +
        $"\nAccess: {PermissionLabel} • Folder: {FolderSummary}";

    public string PermissionLabel => Permission switch
    {
        TeleportPermissions.FullPortal => "Push + Pull",
        TeleportPermissions.DropOnly => "Drop-Only",
        TeleportPermissions.ReadOnly => "Read-Only",
        TeleportPermissions.Blocked => "Blocked",
        _ => Permission
    };

    public string FolderSummary => Record.FolderMapping.Kind switch
    {
        "dedicated_subfolder" => $"Subfolder: {Record.FolderMapping.SubfolderName}",
        "custom_path" => $"Custom: {Record.FolderMapping.Path}",
        _ => "Shared Root"
    };
}
