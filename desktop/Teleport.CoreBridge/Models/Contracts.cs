using System.Text.Json.Serialization;

namespace Teleport.CoreBridge.Models;

public static class TeleportPermissions
{
    public const string FullPortal = "full_portal";
    public const string DropOnly = "drop_only";
    public const string ReadOnly = "read_only";
    public const string Blocked = "blocked";
}

public static class TeleportConflictPolicies
{
    public const string AutoRename = "auto_rename";
    public const string Overwrite = "overwrite";
    public const string Ask = "ask";
}

public static class TeleportConnectionModes
{
    public const string DirectLan = "direct_lan";
    public const string DirectWan = "direct_wan";
    public const string Relayed = "relayed";
    public const string Offline = "offline";
}

public sealed record FolderMapping(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("subfolder_name")] string? SubfolderName = null,
    [property: JsonPropertyName("path")] string? Path = null)
{
    public static FolderMapping SharedRoot() => new("shared_root");
    public static FolderMapping DedicatedSubfolder(string name) => new("dedicated_subfolder", SubfolderName: name);
    public static FolderMapping CustomPath(string path) => new("custom_path", Path: path);
}

public sealed record EngineConfig(
    [property: JsonPropertyName("data_dir")] string DataDir,
    [property: JsonPropertyName("share_dir")] string ShareDir,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("use_dpapi")] bool UseDpapi = true,
    [property: JsonPropertyName("local_only")] bool LocalOnly = false,
    [property: JsonPropertyName("auto_accept_pairs")] bool AutoAcceptPairs = false,
    [property: JsonPropertyName("enable_mdns")] bool? EnableMdns = null);

public sealed record SelfInfo(
    [property: JsonPropertyName("endpoint_id")] string EndpointId,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("share_root")] string ShareRoot,
    [property: JsonPropertyName("direct_addrs")] List<string> DirectAddrs,
    [property: JsonPropertyName("relay_url")] string? RelayUrl,
    [property: JsonPropertyName("stealth_mode")] bool StealthMode);

public sealed record PeerRecord(
    [property: JsonPropertyName("endpoint_id")] string EndpointId,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("handle")] string? Handle,
    [property: JsonPropertyName("directory_url")] string? DirectoryUrl,
    [property: JsonPropertyName("permission")] string Permission,
    [property: JsonPropertyName("folder_mapping")] FolderMapping FolderMapping,
    [property: JsonPropertyName("relay_url")] string? RelayUrl,
    [property: JsonPropertyName("direct_addrs")] List<string> DirectAddrs,
    [property: JsonPropertyName("created_unix_ms")] ulong CreatedUnixMs,
    [property: JsonPropertyName("last_seen_unix_ms")] ulong LastSeenUnixMs);

public sealed record DirEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("rel_path")] string RelPath,
    [property: JsonPropertyName("is_dir")] bool IsDir,
    [property: JsonPropertyName("size_bytes")] ulong SizeBytes,
    [property: JsonPropertyName("modified_unix_ms")] ulong ModifiedUnixMs);

public sealed record DirListingResult(
    [property: JsonPropertyName("rel_path")] string RelPath,
    [property: JsonPropertyName("entries")] List<DirEntry> Entries,
    [property: JsonPropertyName("root_path")] string? RootPath = null);

public sealed record FsDelta(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("rel_path")] string RelPath,
    [property: JsonPropertyName("entry")] DirEntry? Entry);

public sealed record PathTelemetry(
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("rtt_ms")] ulong? RttMs,
    [property: JsonPropertyName("remote_addr")] string? RemoteAddr);

public sealed record PairResult(
    [property: JsonPropertyName("accepted")] bool Accepted,
    [property: JsonPropertyName("endpoint_id")] string EndpointId,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("sas_code")] string SasCode,
    [property: JsonPropertyName("reason")] string? Reason);

public sealed record PendingPairRequest(
    [property: JsonPropertyName("endpoint_id")] string EndpointId,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("sas_code")] string SasCode,
    [property: JsonPropertyName("pair_secret")] string PairSecret,
    [property: JsonPropertyName("received_unix_ms")] ulong ReceivedUnixMs);

public sealed record NearbyPeer(
    [property: JsonPropertyName("endpoint_id")] string EndpointId,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("addrs")] List<string> Addrs);

public sealed record TransferProgress(
    [property: JsonPropertyName("transfer_id")] string TransferId,
    [property: JsonPropertyName("peer_id")] string PeerId,
    [property: JsonPropertyName("direction")] string Direction,
    [property: JsonPropertyName("rel_path")] string RelPath,
    [property: JsonPropertyName("bytes_done")] ulong BytesDone,
    [property: JsonPropertyName("total_bytes")] ulong TotalBytes,
    [property: JsonPropertyName("speed_bps")] ulong SpeedBps,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("local_path")] string? LocalPath = null);

public sealed record TransferHistoryRecord(
    [property: JsonPropertyName("transfer_id")] string TransferId,
    [property: JsonPropertyName("peer_id")] string PeerId,
    [property: JsonPropertyName("direction")] string Direction,
    [property: JsonPropertyName("rel_path")] string RelPath,
    [property: JsonPropertyName("total_bytes")] ulong TotalBytes,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("blake3_hash")] string? Blake3Hash,
    [property: JsonPropertyName("timestamp_unix_ms")] ulong TimestampUnixMs,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("local_path")] string? LocalPath = null);

public sealed record AppSettings(
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("launch_on_startup")] bool LaunchOnStartup,
    [property: JsonPropertyName("corner_anchor")] string CornerAnchor,
    [property: JsonPropertyName("always_on_top")] bool AlwaysOnTop,
    [property: JsonPropertyName("global_hotkey")] string GlobalHotkey,
    [property: JsonPropertyName("view_mode")] string ViewMode,
    [property: JsonPropertyName("window_opacity")] double WindowOpacity,
    [property: JsonPropertyName("share_root")] string ShareRoot,
    [property: JsonPropertyName("pull_destination")] string PullDestination,
    [property: JsonPropertyName("conflict_policy")] string ConflictPolicy,
    [property: JsonPropertyName("max_file_size_mb")] ulong MaxFileSizeMb,
    [property: JsonPropertyName("quota_mb")] ulong QuotaMb,
    [property: JsonPropertyName("auto_cleanup_days")] uint AutoCleanupDays,
    [property: JsonPropertyName("show_hidden_files")] bool ShowHiddenFiles,
    [property: JsonPropertyName("upload_limit_kbps")] ulong UploadLimitKbps,
    [property: JsonPropertyName("download_limit_kbps")] ulong DownloadLimitKbps,
    [property: JsonPropertyName("enable_mdns")] bool EnableMdns,
    [property: JsonPropertyName("allow_relay")] bool AllowRelay,
    [property: JsonPropertyName("custom_relay_url")] string? CustomRelayUrl,
    [property: JsonPropertyName("allow_delete")] bool AllowDelete,
    [property: JsonPropertyName("require_incoming_confirm")] bool RequireIncomingConfirm,
    [property: JsonPropertyName("blocked_extensions")] List<string> BlockedExtensions,
    [property: JsonPropertyName("stealth_mode")] bool StealthMode,
    [property: JsonPropertyName("play_sounds")] bool PlaySounds,
    [property: JsonPropertyName("show_toasts")] bool ShowToasts,
    [property: JsonPropertyName("show_tray_badge")] bool ShowTrayBadge,
    [property: JsonPropertyName("portal_width")] double PortalWidth = 380.0,
    [property: JsonPropertyName("portal_height")] double PortalHeight = 500.0,
    [property: JsonPropertyName("update_repo")] string UpdateRepo = "Cosmo697/teleport",
    [property: JsonPropertyName("enable_compression")] bool EnableCompression = true,
    [property: JsonPropertyName("directory_url")] string? DirectoryUrl = null,
    [property: JsonPropertyName("my_handle")] string? MyHandle = null);

public sealed record ThumbnailPayload(
    [property: JsonPropertyName("mime")] string Mime,
    [property: JsonPropertyName("data_b64")] string DataB64,
    [property: JsonPropertyName("width")] uint Width,
    [property: JsonPropertyName("height")] uint Height);

public sealed record BeamedTextMessage(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("peer_id")] string PeerId,
    [property: JsonPropertyName("peer_name")] string PeerName,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("timestamp_unix_ms")] ulong TimestampUnixMs);

public sealed record IncomingTransferPromptEvent(
    [property: JsonPropertyName("transfer_id")] string TransferId,
    [property: JsonPropertyName("peer_id")] string PeerId,
    [property: JsonPropertyName("peer_name")] string PeerName,
    [property: JsonPropertyName("rel_path")] string RelPath,
    [property: JsonPropertyName("total_bytes")] ulong TotalBytes);

public sealed record InviteTicketResponse(
    [property: JsonPropertyName("ticket")] string Ticket,
    [property: JsonPropertyName("endpoint_id")] string EndpointId,
    [property: JsonPropertyName("direct_addrs")] List<string> DirectAddrs);
