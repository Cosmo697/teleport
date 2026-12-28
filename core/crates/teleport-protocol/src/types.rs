use serde::{Deserialize, Serialize};

use crate::wire::{DirEntry, FsDelta};

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum PeerPermission {
    FullPortal,
    DropOnly,
    ReadOnly,
    Blocked,
}

impl Default for PeerPermission {
    fn default() -> Self {
        Self::FullPortal
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum FolderMapping {
    DedicatedSubfolder { subfolder_name: String },
    SharedRoot,
    CustomPath { path: String },
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum ConflictPolicy {
    AutoRename,
    Overwrite,
    Ask,
}

impl Default for ConflictPolicy {
    fn default() -> Self {
        Self::AutoRename
    }
}

/// Persistent peer record (pre-wired with optional `@handle` fields for v1.1).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PeerRecord {
    pub endpoint_id: String,
    pub display_name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub handle: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub directory_url: Option<String>,
    pub permission: PeerPermission,
    pub folder_mapping: FolderMapping,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub relay_url: Option<String>,
    #[serde(default)]
    pub direct_addrs: Vec<String>,
    pub created_unix_ms: u64,
    pub last_seen_unix_ms: u64,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum ConnectionMode {
    DirectLan,
    DirectWan,
    Relayed,
    Offline,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PathTelemetry {
    pub mode: ConnectionMode,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub rtt_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub remote_addr: Option<String>,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum TransferDirection {
    Push,
    Pull,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum TransferState {
    Queued,
    Active,
    Paused,
    Completed,
    Failed,
    Cancelled,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TransferProgress {
    pub transfer_id: String,
    pub peer_id: String,
    pub direction: TransferDirection,
    pub rel_path: String,
    pub bytes_done: u64,
    pub total_bytes: u64,
    pub speed_bps: u64,
    pub state: TransferState,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub local_path: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TransferHistoryRecord {
    pub transfer_id: String,
    pub peer_id: String,
    pub direction: TransferDirection,
    pub rel_path: String,
    pub total_bytes: u64,
    pub state: TransferState,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub blake3_hash: Option<String>,
    pub timestamp_unix_ms: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub local_path: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct NearbyPeer {
    pub endpoint_id: String,
    pub display_name: String,
    pub addrs: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PendingPairRequest {
    pub endpoint_id: String,
    pub display_name: String,
    pub sas_code: String,
    pub pair_secret: String,
    pub received_unix_ms: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct AppSettings {
    // General
    pub display_name: String,
    pub launch_on_startup: bool,
    pub corner_anchor: String,
    pub always_on_top: bool,
    pub global_hotkey: String,
    pub view_mode: String,
    pub window_opacity: f64,

    // Storage
    pub share_root: String,
    pub pull_destination: String,
    pub conflict_policy: ConflictPolicy,
    pub max_file_size_mb: u64,
    pub quota_mb: u64,
    pub auto_cleanup_days: u32,
    pub show_hidden_files: bool,

    // Network
    pub upload_limit_kbps: u64,
    pub download_limit_kbps: u64,
    pub enable_mdns: bool,
    pub allow_relay: bool,
    pub custom_relay_url: Option<String>,
    pub allow_delete: bool,

    // Security
    pub require_incoming_confirm: bool,
    pub blocked_extensions: Vec<String>,
    pub stealth_mode: bool,

    // Notifications
    pub play_sounds: bool,
    pub show_toasts: bool,
    pub show_tray_badge: bool,

    // Window & Updates (added in v0.3.0; serde default preserves old settings.json)
    pub portal_width: f64,
    pub portal_height: f64,
    pub update_repo: String,

    // v0.4.0 additions
    #[serde(default = "default_true")]
    pub enable_compression: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub directory_url: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub my_handle: Option<String>,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            display_name: "Teleport User".into(),
            launch_on_startup: false,
            corner_anchor: "bottom_right".into(),
            always_on_top: false,
            global_hotkey: "Ctrl+Shift+T".into(),
            view_mode: "list".into(),
            window_opacity: 0.85,

            share_root: String::new(),
            pull_destination: String::new(),
            conflict_policy: ConflictPolicy::AutoRename,
            max_file_size_mb: 0,
            quota_mb: 0,
            auto_cleanup_days: 0,
            show_hidden_files: false,

            upload_limit_kbps: 0,
            download_limit_kbps: 0,
            enable_mdns: true,
            allow_relay: true,
            custom_relay_url: None,
            allow_delete: false,

            require_incoming_confirm: false,
            blocked_extensions: Vec::new(),
            stealth_mode: false,

            play_sounds: true,
            show_toasts: true,
            show_tray_badge: true,

            portal_width: 380.0,
            portal_height: 500.0,
            update_repo: "Cosmo697/teleport".into(),

            enable_compression: true,
            directory_url: None,
            my_handle: None,
        }
    }
}

/// Configuration passed when starting the Teleport engine.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct EngineConfig {
    pub data_dir: String,
    pub share_dir: String,
    pub display_name: String,
    /// When true, encrypts the Ed25519 key with Windows DPAPI (`identity.dpapi`).
    #[serde(default = "default_true")]
    pub use_dpapi: bool,
    /// When true, uses `iroh::endpoint::presets::Minimal` with no external relays/DNS
    /// (for deterministic offline/loopback tests).
    #[serde(default)]
    pub local_only: bool,
    /// When true, automatically accepts incoming pair requests matching an active invite
    /// or from any peer (used in CLI/test harnesses).
    #[serde(default)]
    pub auto_accept_pairs: bool,
    /// Optional explicit enable/disable mDNS override. When `None`, follows `settings.enable_mdns`
    /// (and is forced off when `local_only` is true).
    #[serde(default)]
    pub enable_mdns: Option<bool>,
}

fn default_true() -> bool {
    true
}

/// Commands sent from C# UI / CLI into `TeleportEngine::execute_command`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum CoreCommand {
    GetSelfInfo,
    GetSettings,
    UpdateSettings {
        settings: AppSettings,
    },
    SetStealthMode {
        enabled: bool,
    },
    ListPeers,
    RemovePeer {
        endpoint_id: String,
    },
    UpdatePeer {
        endpoint_id: String,
        permission: PeerPermission,
        folder_mapping: FolderMapping,
        #[serde(default)]
        display_name: Option<String>,
    },
    CreateInviteTicket,
    PairWithTicket {
        ticket: String,
        #[serde(default)]
        permission: PeerPermission,
        #[serde(default)]
        folder_mapping: Option<FolderMapping>,
    },
    AcceptPair {
        endpoint_id: String,
        permission: PeerPermission,
        folder_mapping: FolderMapping,
    },
    RejectPair {
        endpoint_id: String,
        #[serde(default)]
        reason: Option<String>,
    },
    GetPeerTelemetry {
        endpoint_id: String,
    },
    ListLocalDir {
        rel_path: String,
        #[serde(default)]
        endpoint_id: Option<String>,
    },
    ListRemoteDir {
        endpoint_id: String,
        rel_path: String,
    },
    SubscribeRemoteWatch {
        endpoint_id: String,
    },
    CreateRemoteDir {
        endpoint_id: String,
        rel_path: String,
    },
    DeleteRemoteEntry {
        endpoint_id: String,
        rel_path: String,
    },
    PushFile {
        endpoint_id: String,
        local_path: String,
        remote_rel_path: String,
        #[serde(default)]
        transfer_id: Option<String>,
    },
    PullFile {
        endpoint_id: String,
        remote_rel_path: String,
        local_dest_path: String,
        #[serde(default)]
        transfer_id: Option<String>,
    },
    CancelTransfer {
        transfer_id: String,
    },
    GetTransferHistory {
        #[serde(default = "default_history_limit")]
        limit: u32,
    },
    ExportDiagnostics,
    GetRemoteThumbnail {
        endpoint_id: String,
        rel_path: String,
        #[serde(default = "default_thumb_px")]
        max_px: u32,
    },
    BeamText {
        endpoint_id: String,
        text: String,
    },
    RespondIncomingTransfer {
        transfer_id: String,
        accept: bool,
    },
    ReconnectPeers,
}

fn default_history_limit() -> u32 {
    100
}

fn default_thumb_px() -> u32 {
    256
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ThumbnailPayload {
    pub mime: String,
    pub data_b64: String,
    pub width: u32,
    pub height: u32,
}

/// Async events pushed from Rust engine to C# UI / CLI.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum CoreEvent {
    EngineReady {
        endpoint_id: String,
        display_name: String,
    },
    PeerConnected {
        endpoint_id: String,
        telemetry: PathTelemetry,
    },
    PeerDisconnected {
        endpoint_id: String,
    },
    PeerUpdated {
        peer: PeerRecord,
    },
    PeerRemoved {
        endpoint_id: String,
    },
    PairRequestReceived {
        request: PendingPairRequest,
    },
    NearbyPeerDiscovered {
        peer: NearbyPeer,
    },
    NearbyPeerLost {
        endpoint_id: String,
    },
    RemoteFsDelta {
        endpoint_id: String,
        delta: FsDelta,
    },
    LocalFsDelta {
        delta: FsDelta,
    },
    RemoteStealthChanged {
        endpoint_id: String,
        enabled: bool,
    },
    TransferUpdated {
        progress: TransferProgress,
    },
    TextBeamed {
        id: String,
        peer_id: String,
        peer_name: String,
        text: String,
        timestamp_unix_ms: u64,
    },
    IncomingTransferPrompt {
        transfer_id: String,
        peer_id: String,
        peer_name: String,
        rel_path: String,
        total_bytes: u64,
    },
    Error {
        message: String,
    },
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SelfInfo {
    pub endpoint_id: String,
    pub display_name: String,
    pub share_root: String,
    pub direct_addrs: Vec<String>,
    pub relay_url: Option<String>,
    pub stealth_mode: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DirListingResult {
    pub rel_path: String,
    pub entries: Vec<DirEntry>,
    #[serde(default)]
    pub root_path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PairResult {
    pub accepted: bool,
    pub endpoint_id: String,
    pub display_name: String,
    pub sas_code: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DiagnosticsTransferSummary {
    pub completed: usize,
    pub failed: usize,
}

/// Redacted diagnostics report safe to share for troubleshooting
/// (contains zero private keys, invite secrets, filenames, or peer paths).
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DiagnosticsReport {
    pub core_version: String,
    pub os: String,
    pub arch: String,
    pub endpoint_id_short: String,
    pub direct_addr_count: usize,
    pub has_relay: bool,
    pub stealth_mode: bool,
    pub allow_relay: bool,
    pub enable_mdns: bool,
    pub peer_count: usize,
    pub connected_peer_count: usize,
    pub transfer_summary: DiagnosticsTransferSummary,
    pub generated_unix_ms: u64,
}
