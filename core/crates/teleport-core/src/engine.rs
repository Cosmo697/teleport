use std::collections::{BTreeSet, HashMap};
use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use std::path::PathBuf;
use std::str::FromStr;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, RwLock};
use std::time::Duration;

use anyhow::{bail, Context, Result};
use base64::{engine::general_purpose::STANDARD as BASE64, Engine as _};
use iroh::address_lookup::MemoryLookup;
use iroh::endpoint::{presets, Connection, RecvStream, SendStream};
use iroh::{Endpoint, EndpointAddr, EndpointId, RelayMode, RelayUrl, TransportAddr};
use teleport_protocol::{
    read_frame, write_frame, AppSettings, ConnectionMode, ControlMsg, CoreCommand, CoreEvent,
    DiagnosticsReport, DiagnosticsTransferSummary, DirListingResult, EngineConfig, FolderMapping,
    Hello, InviteTicket, PairRequest, PairResponse, PairResult, PathTelemetry, PeerPermission,
    PeerRecord, PendingPairRequest, SelfInfo, StreamHeader, ThumbnailPayload, TransferDirection,
    TransferHistoryRecord, TransferState, PROTOCOL_VERSION, TELEPORT_ALPN,
};
use tokio::sync::{oneshot, Mutex as AsyncMutex};
use tracing::{debug, info, warn};
use uuid::Uuid;

use crate::discovery::MdnsDiscovery;
use crate::identity::{compute_sas_code, load_or_create_secret_key, now_unix_ms};
use crate::sandbox::{
    cleanup_expired_files, list_dir, resolve_jailed_path, resolve_peer_root, sanitize_folder_name,
};
use crate::storage::Store;
use crate::thumbnails::ThumbnailCache;
use crate::transfer::{
    open_pull_stream, pull_file_to_disk, receive_file, send_file, serve_pull, BandwidthLimiter,
    PullHandle,
};
use crate::watcher::ShareWatcher;

const MAX_BEAM_TEXT_BYTES: usize = 256 * 1024;

struct PendingApproval {
    request: PendingPairRequest,
    respond_tx: oneshot::Sender<Result<(PeerPermission, FolderMapping), String>>,
}

struct ControlSession {
    conn: Connection,
    send: AsyncMutex<SendStream>,
    pending_list: Mutex<HashMap<u64, oneshot::Sender<ControlMsg>>>,
    pending_simple: Mutex<HashMap<u64, oneshot::Sender<ControlMsg>>>,
    pending_thumb: Mutex<HashMap<u64, oneshot::Sender<ControlMsg>>>,
    next_req_id: AtomicU64,
    watch_subscribed: AtomicBool,
}

impl ControlSession {
    async fn send_msg(&self, msg: &ControlMsg) -> Result<()> {
        let mut send = self.send.lock().await;
        write_frame(&mut *send, msg).await?;
        Ok(())
    }
}

pub struct TeleportEngine {
    endpoint: Endpoint,
    memory_lookup: MemoryLookup,
    store: Arc<Store>,
    settings: RwLock<AppSettings>,
    config: EngineConfig,
    event_cb: Arc<dyn Fn(CoreEvent) + Send + Sync>,
    upload_limiter: BandwidthLimiter,
    download_limiter: BandwidthLimiter,
    active_invites: Mutex<HashMap<String, u64>>,
    pending_pairs: Mutex<HashMap<String, PendingApproval>>,
    connections: AsyncMutex<HashMap<EndpointId, Connection>>,
    control_sessions: AsyncMutex<HashMap<EndpointId, Arc<ControlSession>>>,
    active_cancels: Mutex<HashMap<String, Arc<AtomicBool>>>,
    pending_incoming_transfers: Arc<Mutex<HashMap<String, oneshot::Sender<bool>>>>,
    thumb_cache: Arc<ThumbnailCache>,
    watcher: Mutex<Option<ShareWatcher>>,
    mdns: Mutex<Option<MdnsDiscovery>>,
    shutdown_flag: AtomicBool,
}

impl TeleportEngine {
    pub async fn start(
        config: EngineConfig,
        event_cb: Arc<dyn Fn(CoreEvent) + Send + Sync>,
    ) -> Result<Arc<Self>> {
        let data_dir = PathBuf::from(&config.data_dir);
        let share_dir = PathBuf::from(&config.share_dir);
        std::fs::create_dir_all(&data_dir).context("create data_dir")?;
        std::fs::create_dir_all(&share_dir).context("create share_dir")?;

        let secret_key = load_or_create_secret_key(&data_dir, config.use_dpapi)?;
        let store = Arc::new(Store::open(&data_dir)?);
        let settings = store.load_settings(&config.share_dir, &config.display_name)?;

        let memory_lookup = MemoryLookup::new();

        // Preload known peer addresses into MemoryLookup
        if let Ok(peers) = store.list_peers() {
            for peer in peers {
                register_peer_addrs(&memory_lookup, &peer);
            }
        }

        let relay_mode = if config.local_only || !settings.allow_relay {
            RelayMode::Disabled
        } else if let Some(url_str) = settings
            .custom_relay_url
            .as_deref()
            .filter(|s| !s.trim().is_empty())
        {
            let url: RelayUrl = url_str
                .parse()
                .with_context(|| format!("invalid custom relay url: {url_str}"))?;
            RelayMode::custom([url])
        } else {
            RelayMode::Default
        };

        let endpoint = if config.local_only {
            Endpoint::builder(presets::Minimal)
                .secret_key(secret_key)
                .alpns(vec![TELEPORT_ALPN.to_vec()])
                .relay_mode(RelayMode::Disabled)
                .address_lookup(memory_lookup.clone())
                .bind()
                .await
                .context("bind local-only iroh endpoint")?
        } else {
            Endpoint::builder(presets::N0)
                .secret_key(secret_key)
                .alpns(vec![TELEPORT_ALPN.to_vec()])
                .relay_mode(relay_mode)
                .address_lookup(memory_lookup.clone())
                .bind()
                .await
                .context("bind iroh endpoint")?
        };

        let upload_limiter = BandwidthLimiter::new(settings.upload_limit_kbps);
        let download_limiter = BandwidthLimiter::new(settings.download_limit_kbps);

        let watcher = ShareWatcher::start(PathBuf::from(&settings.share_root)).ok();

        let mdns_enabled = config
            .enable_mdns
            .unwrap_or(!config.local_only && settings.enable_mdns);
        let mdns = if mdns_enabled {
            let udp_port = endpoint
                .bound_sockets()
                .first()
                .map(|s| s.port())
                .unwrap_or(0);
            if udp_port > 0 {
                match MdnsDiscovery::start(
                    endpoint.id(),
                    &settings.display_name,
                    udp_port,
                    memory_lookup.clone(),
                    event_cb.clone(),
                ) {
                    Ok(m) => Some(m),
                    Err(e) => {
                        warn!(error = %e, "mDNS discovery unavailable; continuing without LAN broadcast");
                        None
                    }
                }
            } else {
                None
            }
        } else {
            None
        };

        let engine = Arc::new(Self {
            endpoint,
            memory_lookup,
            store,
            settings: RwLock::new(settings.clone()),
            config,
            event_cb: event_cb.clone(),
            upload_limiter,
            download_limiter,
            active_invites: Mutex::new(HashMap::new()),
            pending_pairs: Mutex::new(HashMap::new()),
            connections: AsyncMutex::new(HashMap::new()),
            control_sessions: AsyncMutex::new(HashMap::new()),
            active_cancels: Mutex::new(HashMap::new()),
            pending_incoming_transfers: Arc::new(Mutex::new(HashMap::new())),
            thumb_cache: Arc::new(ThumbnailCache::new()),
            watcher: Mutex::new(watcher),
            mdns: Mutex::new(mdns),
            shutdown_flag: AtomicBool::new(false),
        });

        // Forward local share folder changes to UI
        if let Some(rx) = engine.watcher.lock().unwrap().as_ref().map(|w| w.subscribe()) {
            let cb = event_cb.clone();
            let mut rx = rx;
            tokio::spawn(async move {
                while let Ok(delta) = rx.recv().await {
                    cb(CoreEvent::LocalFsDelta { delta });
                }
            });
        }

        // Start incoming connection accept loop
        let accept_engine = engine.clone();
        tokio::spawn(async move {
            accept_engine.accept_loop().await;
        });

        // Periodic auto-cleanup loop for Share Folder TTL
        let cleanup_engine = engine.clone();
        tokio::spawn(async move {
            cleanup_engine.auto_cleanup_loop().await;
        });

        // Live peer presence & exponential backoff auto-reconnect loop
        if !engine.config.local_only {
            let presence_engine = engine.clone();
            tokio::spawn(async move {
                presence_engine.presence_loop().await;
            });
        }

        info!(
            endpoint_id = %engine.endpoint.id(),
            display_name = %settings.display_name,
            "TeleportEngine ready"
        );

        event_cb(CoreEvent::EngineReady {
            endpoint_id: engine.endpoint.id().to_string(),
            display_name: settings.display_name,
        });

        Ok(engine)
    }

    pub fn endpoint_id(&self) -> EndpointId {
        self.endpoint.id()
    }

    pub fn direct_addrs(&self) -> Vec<String> {
        let mut out = Vec::new();
        for sa in self.endpoint.bound_sockets() {
            if sa.ip().is_unspecified() {
                // Expose loopback for local connectivity alongside real interface addresses
                let loopback = match sa {
                    SocketAddr::V4(v4) => SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), v4.port()),
                    SocketAddr::V6(v6) => SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), v6.port()),
                };
                let s = loopback.to_string();
                if !out.contains(&s) {
                    out.push(s);
                }
            } else {
                let s = sa.to_string();
                if !out.contains(&s) {
                    out.push(s);
                }
            }
        }
        // Include any published iroh IP addresses
        let addr = self.endpoint.addr();
        for ta in addr.addrs {
            if let TransportAddr::Ip(sa) = ta {
                let s = sa.to_string();
                if !out.contains(&s) && !sa.ip().is_unspecified() {
                    out.push(s);
                }
            }
        }
        out
    }

    pub fn relay_url(&self) -> Option<String> {
        self.endpoint.addr().relay_urls().next().map(|u| u.to_string())
    }

    pub async fn shutdown(&self) {
        self.shutdown_flag.store(true, Ordering::Relaxed);
        if let Some(m) = self.mdns.lock().unwrap().take() {
            m.shutdown();
        }
        let conns: Vec<Connection> = {
            let mut map = self.connections.lock().await;
            map.drain().map(|(_, c)| c).collect()
        };
        for c in conns {
            c.close(0u32.into(), b"shutdown");
        }
        self.endpoint.close().await;
    }

    pub async fn execute_command(self: &Arc<Self>, cmd: CoreCommand) -> Result<serde_json::Value> {
        match cmd {
            CoreCommand::GetSelfInfo => {
                let s = self.settings.read().unwrap().clone();
                let info = SelfInfo {
                    endpoint_id: self.endpoint.id().to_string(),
                    display_name: s.display_name,
                    share_root: s.share_root,
                    direct_addrs: self.direct_addrs(),
                    relay_url: self.relay_url(),
                    stealth_mode: s.stealth_mode,
                };
                Ok(serde_json::to_value(info)?)
            }
            CoreCommand::GetSettings => {
                let s = self.settings.read().unwrap().clone();
                Ok(serde_json::to_value(s)?)
            }
            CoreCommand::UpdateSettings { settings } => {
                self.upload_limiter.set_limit_kbps(settings.upload_limit_kbps);
                self.download_limiter
                    .set_limit_kbps(settings.download_limit_kbps);
                let old_root = self.settings.read().unwrap().share_root.clone();
                let old_stealth = self.settings.read().unwrap().stealth_mode;

                self.store.save_settings(&settings)?;
                *self.settings.write().unwrap() = settings.clone();

                if settings.share_root != old_root && !settings.share_root.trim().is_empty() {
                    if let Ok(new_watcher) = ShareWatcher::start(PathBuf::from(&settings.share_root))
                    {
                        let rx = new_watcher.subscribe();
                        *self.watcher.lock().unwrap() = Some(new_watcher);
                        let cb = self.event_cb.clone();
                        let mut rx = rx;
                        tokio::spawn(async move {
                            while let Ok(delta) = rx.recv().await {
                                cb(CoreEvent::LocalFsDelta { delta });
                            }
                        });
                    }
                }

                if settings.stealth_mode != old_stealth {
                    self.broadcast_stealth(settings.stealth_mode).await;
                }

                Ok(serde_json::to_value(settings)?)
            }
            CoreCommand::SetStealthMode { enabled } => {
                let updated = {
                    let mut s = self.settings.write().unwrap();
                    s.stealth_mode = enabled;
                    s.clone()
                };
                self.store.save_settings(&updated)?;
                self.broadcast_stealth(enabled).await;
                Ok(serde_json::json!({ "stealth_mode": enabled }))
            }
            CoreCommand::ListPeers => {
                let peers = self.store.list_peers()?;
                Ok(serde_json::to_value(peers)?)
            }
            CoreCommand::RemovePeer { endpoint_id } => {
                let removed = self.store.remove_peer(&endpoint_id)?;
                if let Ok(id) = EndpointId::from_str(&endpoint_id) {
                    if let Some(conn) = self.connections.lock().await.remove(&id) {
                        conn.close(0u32.into(), b"peer removed");
                    }
                    self.control_sessions.lock().await.remove(&id);
                }
                if removed {
                    (self.event_cb)(CoreEvent::PeerRemoved { endpoint_id });
                }
                Ok(serde_json::json!({ "removed": removed }))
            }
            CoreCommand::UpdatePeer {
                endpoint_id,
                permission,
                folder_mapping,
                display_name,
            } => {
                let mut peer = self
                    .store
                    .get_peer(&endpoint_id)?
                    .context("peer not found")?;
                peer.permission = permission;
                peer.folder_mapping = folder_mapping;
                if let Some(name) = display_name {
                    peer.display_name = name;
                }
                self.store.upsert_peer(&peer)?;
                (self.event_cb)(CoreEvent::PeerUpdated { peer: peer.clone() });
                Ok(serde_json::to_value(peer)?)
            }
            CoreCommand::CreateInviteTicket => {
                let s = self.settings.read().unwrap().clone();
                let secret = Uuid::new_v4().simple().to_string();
                self.active_invites
                    .lock()
                    .unwrap()
                    .insert(secret.clone(), now_unix_ms());
                let ticket = InviteTicket {
                    endpoint_id: self.endpoint.id().to_string(),
                    relay_url: self.relay_url(),
                    direct_addrs: self.direct_addrs(),
                    display_name: s.display_name,
                    pair_secret: secret,
                };
                Ok(serde_json::json!({
                    "ticket": ticket.encode()?,
                    "endpoint_id": ticket.endpoint_id,
                    "direct_addrs": ticket.direct_addrs,
                }))
            }
            CoreCommand::PairWithTicket {
                ticket,
                permission,
                folder_mapping,
            } => {
                let parsed = InviteTicket::decode(&ticket)?;
                let res = self
                    .pair_with_ticket(parsed, permission, folder_mapping)
                    .await?;
                Ok(serde_json::to_value(res)?)
            }
            CoreCommand::AcceptPair {
                endpoint_id,
                permission,
                folder_mapping,
            } => {
                let pending = self
                    .pending_pairs
                    .lock()
                    .unwrap()
                    .remove(&endpoint_id)
                    .context("no pending pair request for this peer")?;
                let _ = pending
                    .respond_tx
                    .send(Ok((permission, folder_mapping)));
                Ok(serde_json::json!({ "accepted": true }))
            }
            CoreCommand::RejectPair {
                endpoint_id,
                reason,
            } => {
                let pending = self
                    .pending_pairs
                    .lock()
                    .unwrap()
                    .remove(&endpoint_id)
                    .context("no pending pair request for this peer")?;
                let _ = pending
                    .respond_tx
                    .send(Err(reason.unwrap_or_else(|| "rejected by user".into())));
                Ok(serde_json::json!({ "rejected": true }))
            }
            CoreCommand::GetPeerTelemetry { endpoint_id } => {
                let id = EndpointId::from_str(&endpoint_id).context("invalid endpoint_id")?;
                let telemetry = match self.connections.lock().await.get(&id) {
                    Some(c) if c.close_reason().is_none() => inspect_telemetry(c),
                    _ => PathTelemetry {
                        mode: ConnectionMode::Offline,
                        rtt_ms: None,
                        remote_addr: None,
                    },
                };
                Ok(serde_json::to_value(telemetry)?)
            }
            CoreCommand::ListLocalDir {
                rel_path,
                endpoint_id,
            } => {
                let s = self.settings.read().unwrap().clone();
                let root = if let Some(eid) = endpoint_id {
                    if let Some(peer) = self.store.get_peer(&eid)? {
                        resolve_peer_root(&PathBuf::from(&s.share_root), &peer.folder_mapping)?
                    } else {
                        PathBuf::from(&s.share_root)
                    }
                } else {
                    PathBuf::from(&s.share_root)
                };
                let entries = list_dir(&root, &rel_path, s.show_hidden_files)?;
                Ok(serde_json::to_value(DirListingResult {
                    rel_path,
                    entries,
                    root_path: root.to_string_lossy().to_string(),
                })?)
            }
            CoreCommand::ListRemoteDir {
                endpoint_id,
                rel_path,
            } => {
                let res = self.list_remote_dir(&endpoint_id, &rel_path).await?;
                Ok(serde_json::to_value(res)?)
            }
            CoreCommand::SubscribeRemoteWatch { endpoint_id } => {
                self.subscribe_remote_watch(&endpoint_id).await?;
                Ok(serde_json::json!({ "subscribed": true }))
            }
            CoreCommand::CreateRemoteDir {
                endpoint_id,
                rel_path,
            } => {
                let id = EndpointId::from_str(&endpoint_id).context("invalid endpoint_id")?;
                let session = self.ensure_control_session(&endpoint_id).await?;
                let req_id = session.next_req_id.fetch_add(1, Ordering::Relaxed);
                let (tx, rx) = oneshot::channel();
                session.pending_simple.lock().unwrap().insert(req_id, tx);
                if let Err(e) = session
                    .send_msg(&ControlMsg::CreateDirReq { req_id, rel_path })
                    .await
                {
                    self.control_sessions.lock().await.remove(&id);
                    return Err(e);
                }
                let resp = match tokio::time::timeout(Duration::from_secs(15), rx).await {
                    Ok(Ok(msg)) => msg,
                    Ok(Err(e)) => {
                        self.control_sessions.lock().await.remove(&id);
                        return Err(e.into());
                    }
                    Err(e) => {
                        self.control_sessions.lock().await.remove(&id);
                        return Err(e.into());
                    }
                };
                match resp {
                    ControlMsg::CreateDirResp { ok, error, .. } => {
                        if let Some(e) = error {
                            bail!(e);
                        }
                        Ok(serde_json::json!({ "ok": ok }))
                    }
                    _ => bail!("unexpected response to CreateDirReq"),
                }
            }
            CoreCommand::DeleteRemoteEntry {
                endpoint_id,
                rel_path,
            } => {
                let id = EndpointId::from_str(&endpoint_id).context("invalid endpoint_id")?;
                let session = self.ensure_control_session(&endpoint_id).await?;
                let req_id = session.next_req_id.fetch_add(1, Ordering::Relaxed);
                let (tx, rx) = oneshot::channel();
                session.pending_simple.lock().unwrap().insert(req_id, tx);
                if let Err(e) = session
                    .send_msg(&ControlMsg::DeleteReq { req_id, rel_path })
                    .await
                {
                    self.control_sessions.lock().await.remove(&id);
                    return Err(e);
                }
                let resp = match tokio::time::timeout(Duration::from_secs(15), rx).await {
                    Ok(Ok(msg)) => msg,
                    Ok(Err(e)) => {
                        self.control_sessions.lock().await.remove(&id);
                        return Err(e.into());
                    }
                    Err(e) => {
                        self.control_sessions.lock().await.remove(&id);
                        return Err(e.into());
                    }
                };
                match resp {
                    ControlMsg::DeleteResp { ok, error, .. } => {
                        if let Some(e) = error {
                            bail!(e);
                        }
                        Ok(serde_json::json!({ "ok": ok }))
                    }
                    _ => bail!("unexpected response to DeleteReq"),
                }
            }
            CoreCommand::PushFile {
                endpoint_id,
                local_path,
                remote_rel_path,
                transfer_id,
            } => {
                let tx_id = transfer_id.unwrap_or_else(|| Uuid::new_v4().to_string());
                let conn = self.ensure_connection(&endpoint_id).await?;
                let cancel = Arc::new(AtomicBool::new(false));
                self.active_cancels
                    .lock()
                    .unwrap()
                    .insert(tx_id.clone(), cancel.clone());
                let cb = self.event_cb.clone();
                let progress_cb = move |progress| cb(CoreEvent::TransferUpdated { progress });
                let enable_compression = self.settings.read().unwrap().enable_compression;
                let res = send_file(
                    &conn,
                    &endpoint_id,
                    tx_id.clone(),
                    &PathBuf::from(&local_path),
                    remote_rel_path.clone(),
                    enable_compression,
                    &self.upload_limiter,
                    cancel,
                    &progress_cb,
                )
                .await;
                self.active_cancels.lock().unwrap().remove(&tx_id);

                match res {
                    Ok((hash, total_bytes, resolved_rel_path)) => {
                        let _ = self.store.record_transfer(&TransferHistoryRecord {
                            transfer_id: tx_id.clone(),
                            peer_id: endpoint_id,
                            direction: TransferDirection::Push,
                            rel_path: resolved_rel_path.clone(),
                            total_bytes,
                            state: TransferState::Completed,
                            blake3_hash: Some(hash.clone()),
                            timestamp_unix_ms: now_unix_ms(),
                            error: None,
                            local_path: Some(local_path.clone()),
                        });
                        Ok(serde_json::json!({
                            "transfer_id": tx_id,
                            "blake3_hash": hash,
                            "total_bytes": total_bytes,
                            "resolved_rel_path": resolved_rel_path,
                        }))
                    }
                    Err(e) => {
                        let _ = self.store.record_transfer(&TransferHistoryRecord {
                            transfer_id: tx_id,
                            peer_id: endpoint_id,
                            direction: TransferDirection::Push,
                            rel_path: remote_rel_path,
                            total_bytes: 0,
                            state: TransferState::Failed,
                            blake3_hash: None,
                            timestamp_unix_ms: now_unix_ms(),
                            error: Some(e.to_string()),
                            local_path: Some(local_path),
                        });
                        Err(e)
                    }
                }
            }
            CoreCommand::PullFile {
                endpoint_id,
                remote_rel_path,
                local_dest_path,
                transfer_id,
            } => {
                let tx_id = transfer_id.unwrap_or_else(|| Uuid::new_v4().to_string());
                let conn = self.ensure_connection(&endpoint_id).await?;
                let cancel = Arc::new(AtomicBool::new(false));
                self.active_cancels
                    .lock()
                    .unwrap()
                    .insert(tx_id.clone(), cancel.clone());
                let cb = self.event_cb.clone();
                let progress_cb = move |progress| cb(CoreEvent::TransferUpdated { progress });
                let enable_compression = self.settings.read().unwrap().enable_compression;
                let res = pull_file_to_disk(
                    &conn,
                    &endpoint_id,
                    tx_id.clone(),
                    remote_rel_path.clone(),
                    &PathBuf::from(&local_dest_path),
                    enable_compression,
                    &self.download_limiter,
                    cancel,
                    &progress_cb,
                )
                .await;
                self.active_cancels.lock().unwrap().remove(&tx_id);

                match res {
                    Ok((hash, total_bytes)) => {
                        let _ = self.store.record_transfer(&TransferHistoryRecord {
                            transfer_id: tx_id.clone(),
                            peer_id: endpoint_id,
                            direction: TransferDirection::Pull,
                            rel_path: remote_rel_path,
                            total_bytes,
                            state: TransferState::Completed,
                            blake3_hash: Some(hash.clone()),
                            timestamp_unix_ms: now_unix_ms(),
                            error: None,
                            local_path: Some(local_dest_path.clone()),
                        });
                        Ok(serde_json::json!({
                            "transfer_id": tx_id,
                            "blake3_hash": hash,
                            "total_bytes": total_bytes,
                        }))
                    }
                    Err(e) => {
                        let _ = self.store.record_transfer(&TransferHistoryRecord {
                            transfer_id: tx_id,
                            peer_id: endpoint_id,
                            direction: TransferDirection::Pull,
                            rel_path: remote_rel_path,
                            total_bytes: 0,
                            state: TransferState::Failed,
                            blake3_hash: None,
                            timestamp_unix_ms: now_unix_ms(),
                            error: Some(e.to_string()),
                            local_path: Some(local_dest_path),
                        });
                        Err(e)
                    }
                }
            }
            CoreCommand::CancelTransfer { transfer_id } => {
                let cancelled = if let Some(flag) =
                    self.active_cancels.lock().unwrap().get(&transfer_id)
                {
                    flag.store(true, Ordering::Relaxed);
                    true
                } else {
                    false
                };
                Ok(serde_json::json!({ "cancelled": cancelled }))
            }
            CoreCommand::GetTransferHistory { limit } => {
                let history = self.store.list_transfer_history(limit)?;
                Ok(serde_json::to_value(history)?)
            }
            CoreCommand::ExportDiagnostics => {
                let report = self.build_diagnostics_report().await?;
                Ok(serde_json::to_value(report)?)
            }
            CoreCommand::GetRemoteThumbnail {
                endpoint_id,
                rel_path,
                max_px,
            } => {
                let payload = self
                    .get_remote_thumbnail(&endpoint_id, &rel_path, max_px)
                    .await?;
                Ok(serde_json::to_value(payload)?)
            }
            CoreCommand::BeamText { endpoint_id, text } => {
                if text.len() > MAX_BEAM_TEXT_BYTES {
                    bail!("beamed text exceeds 256 KB limit");
                }
                let sender_name = self.settings.read().unwrap().display_name.clone();
                let id = Uuid::new_v4().to_string();
                let ts = now_unix_ms();
                let session = self.ensure_control_session(&endpoint_id).await?;
                session
                    .send_msg(&ControlMsg::BeamText {
                        id: id.clone(),
                        text,
                        sender_name,
                        timestamp_unix_ms: ts,
                    })
                    .await?;
                Ok(serde_json::json!({ "id": id, "sent": true }))
            }
            CoreCommand::RespondIncomingTransfer {
                transfer_id,
                accept,
            } => {
                let responded = if let Some(tx) = self
                    .pending_incoming_transfers
                    .lock()
                    .unwrap()
                    .remove(&transfer_id)
                {
                    let _ = tx.send(accept);
                    true
                } else {
                    false
                };
                Ok(serde_json::json!({ "responded": responded }))
            }
            CoreCommand::ReconnectPeers => {
                let count = self.reconnect_all_peers().await;
                Ok(serde_json::json!({ "reconnected": count }))
            }
        }
    }

    async fn presence_loop(self: Arc<Self>) {
        let mut backoff: HashMap<String, (u64, u64)> = HashMap::new(); // (next_attempt_ms, delay_ms)
        tokio::time::sleep(Duration::from_secs(2)).await;
        loop {
            if self.shutdown_flag.load(Ordering::Relaxed) {
                break;
            }
            let now = now_unix_ms();
            let peers = self.store.list_peers().unwrap_or_default();
            for peer in peers {
                if peer.permission == PeerPermission::Blocked {
                    continue;
                }
                let Ok(eid) = EndpointId::from_str(&peer.endpoint_id) else {
                    continue;
                };
                let existing = self.connections.lock().await.get(&eid).cloned();
                if let Some(conn) = existing {
                    if conn.close_reason().is_none() {
                        let telemetry = inspect_telemetry(&conn);
                        (self.event_cb)(CoreEvent::PeerConnected {
                            endpoint_id: peer.endpoint_id.clone(),
                            telemetry,
                        });
                        backoff.remove(&peer.endpoint_id);
                        continue;
                    }
                }
                if let Some((next_ms, _)) = backoff.get(&peer.endpoint_id) {
                    if now < *next_ms {
                        continue;
                    }
                }
                let eng = self.clone();
                let pid = peer.endpoint_id.clone();
                let ok = tokio::time::timeout(
                    Duration::from_secs(5),
                    eng.ensure_connection(&pid),
                )
                .await
                .map(|r| r.is_ok())
                .unwrap_or(false);
                if ok {
                    backoff.remove(&peer.endpoint_id);
                } else {
                    let prev_delay = backoff.get(&peer.endpoint_id).map(|(_, d)| *d).unwrap_or(7_500);
                    let next_delay = (prev_delay * 2).clamp(15_000, 120_000);
                    backoff.insert(peer.endpoint_id, (now + next_delay, next_delay));
                }
            }
            tokio::time::sleep(Duration::from_secs(20)).await;
        }
    }

    async fn reconnect_all_peers(self: &Arc<Self>) -> usize {
        // Evict closed/stale connections first
        {
            let mut conns = self.connections.lock().await;
            let stale: Vec<EndpointId> = conns
                .iter()
                .filter(|(_, c)| c.close_reason().is_some())
                .map(|(k, _)| *k)
                .collect();
            for id in &stale {
                conns.remove(id);
            }
            let mut sessions = self.control_sessions.lock().await;
            for id in stale {
                sessions.remove(&id);
            }
        }
        let peers = self.store.list_peers().unwrap_or_default();
        let mut tasks = Vec::new();
        for peer in peers {
            if peer.permission == PeerPermission::Blocked {
                continue;
            }
            let eng = self.clone();
            tasks.push(tokio::spawn(async move {
                tokio::time::timeout(
                    Duration::from_secs(5),
                    eng.ensure_connection(&peer.endpoint_id),
                )
                .await
                .map(|r| r.is_ok())
                .unwrap_or(false)
            }));
        }
        let mut ok_count = 0usize;
        for t in tasks {
            if matches!(t.await, Ok(true)) {
                ok_count += 1;
            }
        }
        ok_count
    }

    async fn get_remote_thumbnail(
        self: &Arc<Self>,
        endpoint_id: &str,
        rel_path: &str,
        max_px: u32,
    ) -> Result<ThumbnailPayload> {
        let id = EndpointId::from_str(endpoint_id).context("invalid endpoint_id")?;
        let session = self.ensure_control_session(endpoint_id).await?;
        let req_id = session.next_req_id.fetch_add(1, Ordering::Relaxed);
        let (tx, rx) = oneshot::channel();
        session.pending_thumb.lock().unwrap().insert(req_id, tx);
        if let Err(e) = session
            .send_msg(&ControlMsg::GetThumbnailReq {
                req_id,
                rel_path: rel_path.to_string(),
                max_px: max_px.clamp(64, 512),
            })
            .await
        {
            self.control_sessions.lock().await.remove(&id);
            return Err(e);
        }
        let resp = match tokio::time::timeout(Duration::from_secs(10), rx).await {
            Ok(Ok(msg)) => msg,
            Ok(Err(e)) => {
                session.pending_thumb.lock().unwrap().remove(&req_id);
                return Err(e.into());
            }
            Err(e) => {
                session.pending_thumb.lock().unwrap().remove(&req_id);
                return Err(e.into());
            }
        };
        match resp {
            ControlMsg::GetThumbnailResp {
                mime,
                data_b64,
                width,
                height,
                error,
                ..
            } => {
                if let Some(err) = error {
                    bail!(err);
                }
                Ok(ThumbnailPayload {
                    mime,
                    data_b64,
                    width,
                    height,
                })
            }
            _ => bail!("unexpected response to GetThumbnailReq"),
        }
    }

    async fn auto_cleanup_loop(self: Arc<Self>) {
        loop {
            tokio::time::sleep(Duration::from_secs(3600)).await;
            if self.shutdown_flag.load(Ordering::Relaxed) {
                break;
            }
            let (days, share_root) = {
                let s = self.settings.read().unwrap();
                (s.auto_cleanup_days, s.share_root.clone())
            };
            if days > 0 && !share_root.trim().is_empty() {
                if let Ok(removed) = cleanup_expired_files(&PathBuf::from(&share_root), days) {
                    if removed > 0 {
                        info!(removed, days, "auto-cleanup removed expired share files");
                    }
                }
            }
        }
    }

    async fn build_diagnostics_report(&self) -> Result<DiagnosticsReport> {
        let s = self.settings.read().unwrap().clone();
        let peers = self.store.list_peers().unwrap_or_default();
        let connected_peer_count = self
            .connections
            .lock()
            .await
            .values()
            .filter(|c| c.close_reason().is_none())
            .count();
        let history = self.store.list_transfer_history(1000).unwrap_or_default();
        let completed = history
            .iter()
            .filter(|t| t.state == TransferState::Completed)
            .count();
        let failed = history
            .iter()
            .filter(|t| t.state == TransferState::Failed)
            .count();
        let full_id = self.endpoint.id().to_string();
        let endpoint_id_short: String = full_id.chars().take(12).collect();

        Ok(DiagnosticsReport {
            core_version: env!("CARGO_PKG_VERSION").to_string(),
            os: std::env::consts::OS.to_string(),
            arch: std::env::consts::ARCH.to_string(),
            endpoint_id_short,
            direct_addr_count: self.direct_addrs().len(),
            has_relay: self.relay_url().is_some(),
            stealth_mode: s.stealth_mode,
            allow_relay: s.allow_relay,
            enable_mdns: s.enable_mdns,
            peer_count: peers.len(),
            connected_peer_count,
            transfer_summary: DiagnosticsTransferSummary { completed, failed },
            generated_unix_ms: now_unix_ms(),
        })
    }

    /// Direct streaming pull handle used by `teleport-ffi` for Win32 OLE `IStream` drag-out.
    pub async fn open_pull(
        self: &Arc<Self>,
        endpoint_id: &str,
        remote_rel_path: &str,
        offset: u64,
    ) -> Result<PullHandle> {
        let conn = self.ensure_connection(endpoint_id).await?;
        let tx_id = Uuid::new_v4().to_string();
        open_pull_stream(&conn, tx_id, remote_rel_path.to_string(), offset).await
    }

    fn spawn_outbound_stream_loop(self: &Arc<Self>, conn: Connection) {
        let engine = self.clone();
        tokio::spawn(async move {
            let remote_id = conn.remote_id();
            let remote_id_str = remote_id.to_string();
            while let Ok((send, recv)) = conn.accept_bi().await {
                if engine.shutdown_flag.load(Ordering::Relaxed) {
                    break;
                }
                let eng = engine.clone();
                let conn_c = conn.clone();
                tokio::spawn(async move {
                    if let Err(e) = eng.handle_stream(conn_c, send, recv).await {
                        debug!(error = %e, "outbound-conn stream handler finished with error");
                    }
                });
            }
            let mut conns = engine.connections.lock().await;
            if conns
                .get(&remote_id)
                .map(|c| c.stable_id() == conn.stable_id())
                .unwrap_or(false)
            {
                conns.remove(&remote_id);
                drop(conns);
                engine.control_sessions.lock().await.remove(&remote_id);
                (engine.event_cb)(CoreEvent::PeerDisconnected {
                    endpoint_id: remote_id_str,
                });
            }
        });
    }

    async fn pair_with_ticket(
        self: &Arc<Self>,
        ticket: InviteTicket,
        permission: PeerPermission,
        folder_mapping: Option<FolderMapping>,
    ) -> Result<PairResult> {
        let remote_id = EndpointId::from_str(&ticket.endpoint_id)
            .context("invalid endpoint_id in invite ticket")?;

        let mut addrs = BTreeSet::new();
        if let Some(relay_str) = &ticket.relay_url {
            if let Ok(url) = relay_str.parse::<RelayUrl>() {
                addrs.insert(TransportAddr::Relay(url));
            }
        }
        for sa_str in &ticket.direct_addrs {
            if let Ok(sa) = sa_str.parse::<SocketAddr>() {
                addrs.insert(TransportAddr::Ip(sa));
            }
        }
        let endpoint_addr = EndpointAddr {
            id: remote_id,
            addrs,
        };
        self.memory_lookup.add_endpoint_info(endpoint_addr.clone());

        let conn = self
            .endpoint
            .connect(endpoint_addr, TELEPORT_ALPN)
            .await
            .context("connect to peer from invite ticket")?;

        let (mut send, mut recv) = conn.open_bi().await.context("open pair handshake stream")?;
        let display_name = self.settings.read().unwrap().display_name.clone();
        write_frame(
            &mut send,
            &StreamHeader::PairHandshake(PairRequest {
                display_name,
                pair_secret: ticket.pair_secret.clone(),
                protocol_version: PROTOCOL_VERSION,
            }),
        )
        .await?;
        send.finish()?;

        let resp: PairResponse = read_frame(&mut recv)
            .await?
            .context("remote closed pair handshake without response")?;

        if resp.accepted {
            let mapping = folder_mapping.unwrap_or_else(|| {
                let sub = sanitize_folder_name(&resp.display_name).unwrap_or_else(|_| "peer".into());
                FolderMapping::DedicatedSubfolder {
                    subfolder_name: sub,
                }
            });
            let now = now_unix_ms();
            let peer = PeerRecord {
                endpoint_id: remote_id.to_string(),
                display_name: resp.display_name.clone(),
                handle: None,
                directory_url: None,
                permission,
                folder_mapping: mapping,
                relay_url: ticket.relay_url,
                direct_addrs: ticket.direct_addrs,
                created_unix_ms: now,
                last_seen_unix_ms: now,
            };
            self.store.upsert_peer(&peer)?;
            self.connections.lock().await.insert(remote_id, conn.clone());
            self.spawn_outbound_stream_loop(conn.clone());
            let telemetry = inspect_telemetry(&conn);
            (self.event_cb)(CoreEvent::PeerUpdated { peer });
            (self.event_cb)(CoreEvent::PeerConnected {
                endpoint_id: remote_id.to_string(),
                telemetry,
            });
        }

        Ok(PairResult {
            accepted: resp.accepted,
            endpoint_id: remote_id.to_string(),
            display_name: resp.display_name,
            sas_code: resp.sas_code,
            reason: resp.reason,
        })
    }

    pub async fn ensure_connection(self: &Arc<Self>, endpoint_id: &str) -> Result<Connection> {
        let id = EndpointId::from_str(endpoint_id).context("invalid endpoint_id")?;
        if let Some(existing) = self.connections.lock().await.get(&id).cloned() {
            if existing.close_reason().is_none() {
                return Ok(existing);
            }
        }

        let peer = self
            .store
            .get_peer(endpoint_id)?
            .context("peer is not paired")?;
        register_peer_addrs(&self.memory_lookup, &peer);

        let mut addrs = BTreeSet::new();
        if let Some(relay_str) = &peer.relay_url {
            if let Ok(url) = relay_str.parse::<RelayUrl>() {
                addrs.insert(TransportAddr::Relay(url));
            }
        }
        for sa_str in &peer.direct_addrs {
            if let Ok(sa) = sa_str.parse::<SocketAddr>() {
                addrs.insert(TransportAddr::Ip(sa));
            }
        }

        let conn = self
            .endpoint
            .connect(EndpointAddr { id, addrs }, TELEPORT_ALPN)
            .await
            .context("connect to paired peer")?;
        self.connections.lock().await.insert(id, conn.clone());
        self.spawn_outbound_stream_loop(conn.clone());
        let _ = self.store.touch_peer_seen(endpoint_id, now_unix_ms());
        let telemetry = inspect_telemetry(&conn);
        (self.event_cb)(CoreEvent::PeerConnected {
            endpoint_id: endpoint_id.to_string(),
            telemetry,
        });
        Ok(conn)
    }

    async fn ensure_control_session(
        self: &Arc<Self>,
        endpoint_id: &str,
    ) -> Result<Arc<ControlSession>> {
        let id = EndpointId::from_str(endpoint_id).context("invalid endpoint_id")?;
        if let Some(existing) = self.control_sessions.lock().await.get(&id).cloned() {
            if existing.conn.close_reason().is_none() {
                return Ok(existing);
            }
            self.control_sessions.lock().await.remove(&id);
        }

        let conn = self.ensure_connection(endpoint_id).await?;
        let (mut send, recv) = conn.open_bi().await.context("open control stream")?;
        let display_name = self.settings.read().unwrap().display_name.clone();
        write_frame(
            &mut send,
            &StreamHeader::Control(Hello {
                protocol_version: PROTOCOL_VERSION,
                display_name,
                capabilities: vec!["watch".into(), "resume".into()],
            }),
        )
        .await?;

        let session = Arc::new(ControlSession {
            conn,
            send: AsyncMutex::new(send),
            pending_list: Mutex::new(HashMap::new()),
            pending_simple: Mutex::new(HashMap::new()),
            pending_thumb: Mutex::new(HashMap::new()),
            next_req_id: AtomicU64::new(1),
            watch_subscribed: AtomicBool::new(false),
        });
        self.control_sessions
            .lock()
            .await
            .insert(id, session.clone());

        let engine = self.clone();
        let peer_id_str = endpoint_id.to_string();
        let sess_reader = session.clone();
        tokio::spawn(async move {
            engine
                .control_reader_loop(id, peer_id_str, recv, sess_reader)
                .await;
            engine.control_sessions.lock().await.remove(&id);
        });

        Ok(session)
    }

    async fn list_remote_dir(
        self: &Arc<Self>,
        endpoint_id: &str,
        rel_path: &str,
    ) -> Result<DirListingResult> {
        let id = EndpointId::from_str(endpoint_id).context("invalid endpoint_id")?;
        let session = self.ensure_control_session(endpoint_id).await?;
        let req_id = session.next_req_id.fetch_add(1, Ordering::Relaxed);
        let (tx, rx) = oneshot::channel();
        session.pending_list.lock().unwrap().insert(req_id, tx);
        if let Err(e) = session
            .send_msg(&ControlMsg::ListDirReq {
                req_id,
                rel_path: rel_path.to_string(),
            })
            .await
        {
            self.control_sessions.lock().await.remove(&id);
            return Err(e);
        }
        let resp = match tokio::time::timeout(Duration::from_secs(15), rx).await {
            Ok(Ok(msg)) => msg,
            Ok(Err(e)) => {
                self.control_sessions.lock().await.remove(&id);
                return Err(e.into());
            }
            Err(e) => {
                self.control_sessions.lock().await.remove(&id);
                return Err(e.into());
            }
        };
        match resp {
            ControlMsg::ListDirResp {
                rel_path,
                entries,
                error,
                ..
            } => {
                if let Some(err) = error {
                    bail!(err);
                }
                Ok(DirListingResult {
                    rel_path,
                    entries,
                    root_path: String::new(),
                })
            }
            _ => bail!("unexpected response to ListDirReq"),
        }
    }

    async fn subscribe_remote_watch(self: &Arc<Self>, endpoint_id: &str) -> Result<()> {
        let session = self.ensure_control_session(endpoint_id).await?;
        if !session.watch_subscribed.swap(true, Ordering::Relaxed) {
            session.send_msg(&ControlMsg::SubscribeWatch).await?;
        }
        Ok(())
    }

    async fn broadcast_stealth(&self, enabled: bool) {
        let sessions: Vec<Arc<ControlSession>> = self
            .control_sessions
            .lock()
            .await
            .values()
            .cloned()
            .collect();
        for s in sessions {
            let _ = s.send_msg(&ControlMsg::StealthStatus { enabled }).await;
        }
    }

    async fn control_reader_loop(
        self: &Arc<Self>,
        _peer_id: EndpointId,
        peer_id_str: String,
        mut recv: RecvStream,
        session: Arc<ControlSession>,
    ) {
        loop {
            match read_frame::<_, ControlMsg>(&mut recv).await {
                Ok(Some(msg)) => match msg {
                    ControlMsg::ListDirResp { req_id, .. } => {
                        if let Some(tx) = session.pending_list.lock().unwrap().remove(&req_id) {
                            let _ = tx.send(msg);
                        }
                    }
                    ControlMsg::CreateDirResp { req_id, .. }
                    | ControlMsg::DeleteResp { req_id, .. } => {
                        if let Some(tx) = session.pending_simple.lock().unwrap().remove(&req_id) {
                            let _ = tx.send(msg);
                        }
                    }
                    ControlMsg::GetThumbnailResp { req_id, .. } => {
                        if let Some(tx) = session.pending_thumb.lock().unwrap().remove(&req_id) {
                            let _ = tx.send(msg);
                        }
                    }
                    ControlMsg::BeamText {
                        id,
                        text,
                        sender_name,
                        timestamp_unix_ms,
                    } => {
                        if text.len() <= MAX_BEAM_TEXT_BYTES {
                            (self.event_cb)(CoreEvent::TextBeamed {
                                id,
                                peer_id: peer_id_str.clone(),
                                peer_name: sender_name,
                                text,
                                timestamp_unix_ms,
                            });
                        }
                    }
                    ControlMsg::FsDeltaEvent(delta) => {
                        (self.event_cb)(CoreEvent::RemoteFsDelta {
                            endpoint_id: peer_id_str.clone(),
                            delta,
                        });
                    }
                    ControlMsg::StealthStatus { enabled } => {
                        (self.event_cb)(CoreEvent::RemoteStealthChanged {
                            endpoint_id: peer_id_str.clone(),
                            enabled,
                        });
                    }
                    ControlMsg::Ping { ts_ms } => {
                        let _ = session.send_msg(&ControlMsg::Pong { ts_ms }).await;
                    }
                    _ => {}
                },
                Ok(None) => break,
                Err(e) => {
                    debug!(peer = %peer_id_str, error = %e, "control reader ended");
                    break;
                }
            }
        }
        // Fail any pending requests immediately instead of waiting for timeout.
        session.pending_list.lock().unwrap().clear();
        session.pending_simple.lock().unwrap().clear();
        session.pending_thumb.lock().unwrap().clear();
    }

    async fn accept_loop(self: Arc<Self>) {
        while let Some(incoming) = self.endpoint.accept().await {
            if self.shutdown_flag.load(Ordering::Relaxed) {
                break;
            }
            let engine = self.clone();
            tokio::spawn(async move {
                let conn = match incoming.await {
                    Ok(c) => c,
                    Err(e) => {
                        debug!(error = %e, "incoming connection failed");
                        return;
                    }
                };
                engine.handle_connection(conn).await;
            });
        }
    }

    async fn handle_connection(self: Arc<Self>, conn: Connection) {
        let remote_id = conn.remote_id();
        let remote_id_str = remote_id.to_string();
        debug!(remote = %remote_id_str, "accepted QUIC connection");

        let is_paired = self
            .store
            .get_peer(&remote_id_str)
            .ok()
            .flatten()
            .map(|p| p.permission != PeerPermission::Blocked)
            .unwrap_or(false);

        if is_paired {
            self.connections.lock().await.insert(remote_id, conn.clone());
            let _ = self.store.touch_peer_seen(&remote_id_str, now_unix_ms());
            let telemetry = inspect_telemetry(&conn);
            (self.event_cb)(CoreEvent::PeerConnected {
                endpoint_id: remote_id_str.clone(),
                telemetry,
            });
        }

        while let Ok((send, recv)) = conn.accept_bi().await {
            let engine = self.clone();
            let conn_c = conn.clone();
            tokio::spawn(async move {
                if let Err(e) = engine.handle_stream(conn_c, send, recv).await {
                    debug!(error = %e, "stream handler finished with error");
                }
            });
        }

        if self.connections.lock().await.remove(&remote_id).is_some() {
            (self.event_cb)(CoreEvent::PeerDisconnected {
                endpoint_id: remote_id_str,
            });
        }
    }

    async fn handle_stream(
        self: Arc<Self>,
        conn: Connection,
        mut send: SendStream,
        mut recv: RecvStream,
    ) -> Result<()> {
        let Some(header): Option<StreamHeader> = read_frame(&mut recv).await? else {
            return Ok(());
        };

        let remote_id = conn.remote_id();
        let remote_id_str = remote_id.to_string();

        match header {
            StreamHeader::PairHandshake(req) => {
                self.handle_pair_handshake(conn, req, send).await
            }
            StreamHeader::Control(_hello) => {
                let peer = self
                    .store
                    .get_peer(&remote_id_str)?
                    .context("unpaired peer attempted control stream")?;
                if peer.permission == PeerPermission::Blocked {
                    bail!("peer is blocked");
                }
                self.serve_control_stream(peer, send, recv).await
            }
            StreamHeader::PushFile(offer) => {
                let peer = self
                    .store
                    .get_peer(&remote_id_str)?
                    .context("unpaired peer attempted push")?;
                let settings = self.settings.read().unwrap().clone();
                if settings.stealth_mode {
                    let _ = write_frame(
                        &mut send,
                        &teleport_protocol::PushReply {
                            accepted: false,
                            resume_offset: 0,
                            resolved_rel_path: offer.rel_path,
                            reason: Some("peer is in stealth mode".into()),
                            compression: None,
                        },
                    )
                    .await;
                    let _ = send.finish();
                    return Ok(());
                }
                let can_write = matches!(
                    peer.permission,
                    PeerPermission::FullPortal | PeerPermission::DropOnly
                );
                if can_write && settings.require_incoming_confirm {
                    let (tx, rx) = oneshot::channel::<bool>();
                    self.pending_incoming_transfers
                        .lock()
                        .unwrap()
                        .insert(offer.transfer_id.clone(), tx);
                    (self.event_cb)(CoreEvent::IncomingTransferPrompt {
                        transfer_id: offer.transfer_id.clone(),
                        peer_id: remote_id_str.clone(),
                        peer_name: peer.display_name.clone(),
                        rel_path: offer.rel_path.clone(),
                        total_bytes: offer.total_bytes,
                    });
                    let accepted = matches!(
                        tokio::time::timeout(Duration::from_secs(60), rx).await,
                        Ok(Ok(true))
                    );
                    self.pending_incoming_transfers
                        .lock()
                        .unwrap()
                        .remove(&offer.transfer_id);
                    if !accepted {
                        let _ = write_frame(
                            &mut send,
                            &teleport_protocol::PushReply {
                                accepted: false,
                                resume_offset: 0,
                                resolved_rel_path: offer.rel_path,
                                reason: Some("declined by recipient".into()),
                                compression: None,
                            },
                        )
                        .await;
                        let _ = send.finish();
                        return Ok(());
                    }
                }
                let peer_root = resolve_peer_root(
                    &PathBuf::from(&settings.share_root),
                    &peer.folder_mapping,
                )?;
                let cb = self.event_cb.clone();
                let progress_cb = move |progress| cb(CoreEvent::TransferUpdated { progress });
                let res = receive_file(
                    send,
                    recv,
                    &remote_id_str,
                    &peer_root,
                    offer.clone(),
                    &settings,
                    &self.download_limiter,
                    can_write,
                    &progress_cb,
                )
                .await;
                if let Ok((hash, total_bytes, resolved_rel_path, final_dest)) = &res {
                    let _ = self.store.record_transfer(&TransferHistoryRecord {
                        transfer_id: offer.transfer_id,
                        peer_id: remote_id_str,
                        direction: TransferDirection::Pull,
                        rel_path: resolved_rel_path.clone(),
                        total_bytes: *total_bytes,
                        state: TransferState::Completed,
                        blake3_hash: Some(hash.clone()),
                        timestamp_unix_ms: now_unix_ms(),
                        error: None,
                        local_path: Some(final_dest.to_string_lossy().to_string()),
                    });
                }
                res.map(|_| ())
            }
            StreamHeader::PullFile(req) => {
                let peer = self
                    .store
                    .get_peer(&remote_id_str)?
                    .context("unpaired peer attempted pull")?;
                let settings = self.settings.read().unwrap().clone();
                if settings.stealth_mode {
                    let _ = write_frame(
                        &mut send,
                        &teleport_protocol::PullReply {
                            accepted: false,
                            total_bytes: 0,
                            blake3_hash: None,
                            modified_unix_ms: 0,
                            reason: Some("peer is in stealth mode".into()),
                            compression: None,
                        },
                    )
                    .await;
                    let _ = send.finish();
                    return Ok(());
                }
                let can_read = matches!(
                    peer.permission,
                    PeerPermission::FullPortal | PeerPermission::ReadOnly
                );
                let peer_root = resolve_peer_root(
                    &PathBuf::from(&settings.share_root),
                    &peer.folder_mapping,
                )?;
                serve_pull(send, &peer_root, req, &self.upload_limiter, can_read).await
            }
        }
    }

    async fn handle_pair_handshake(
        &self,
        conn: Connection,
        req: PairRequest,
        mut send: SendStream,
    ) -> Result<()> {
        let remote_id = conn.remote_id();
        let remote_id_str = remote_id.to_string();
        let self_name = self.settings.read().unwrap().display_name.clone();
        let sas_code = compute_sas_code(&self.endpoint.id(), &remote_id, &req.pair_secret);

        let secret_matches = self
            .active_invites
            .lock()
            .unwrap()
            .remove(&req.pair_secret)
            .is_some();

        let decision = if secret_matches || self.config.auto_accept_pairs {
            let sub = sanitize_folder_name(&req.display_name).unwrap_or_else(|_| "peer".into());
            Ok((
                PeerPermission::FullPortal,
                FolderMapping::DedicatedSubfolder {
                    subfolder_name: sub,
                },
            ))
        } else {
            let (tx, rx) = oneshot::channel();
            let pending_req = PendingPairRequest {
                endpoint_id: remote_id_str.clone(),
                display_name: req.display_name.clone(),
                sas_code: sas_code.clone(),
                pair_secret: req.pair_secret.clone(),
                received_unix_ms: now_unix_ms(),
            };
            self.pending_pairs.lock().unwrap().insert(
                remote_id_str.clone(),
                PendingApproval {
                    request: pending_req.clone(),
                    respond_tx: tx,
                },
            );
            (self.event_cb)(CoreEvent::PairRequestReceived {
                request: pending_req,
            });
            match tokio::time::timeout(Duration::from_secs(120), rx).await {
                Ok(Ok(d)) => d,
                _ => {
                    self.pending_pairs.lock().unwrap().remove(&remote_id_str);
                    Err("pair request timed out".into())
                }
            }
        };

        match decision {
            Ok((permission, folder_mapping)) => {
                let now = now_unix_ms();
                let mut observed_direct_addrs = Vec::new();
                let mut observed_relay_url = None;
                for path in conn.paths().iter() {
                    match path.remote_addr() {
                        TransportAddr::Ip(sa) => {
                            let s = sa.to_string();
                            if !observed_direct_addrs.contains(&s) {
                                observed_direct_addrs.push(s);
                            }
                        }
                        TransportAddr::Relay(url) if observed_relay_url.is_none() => {
                            observed_relay_url = Some(url.to_string());
                        }
                        _ => {}
                    }
                }
                let peer = PeerRecord {
                    endpoint_id: remote_id_str.clone(),
                    display_name: req.display_name,
                    handle: None,
                    directory_url: None,
                    permission,
                    folder_mapping,
                    relay_url: observed_relay_url,
                    direct_addrs: observed_direct_addrs,
                    created_unix_ms: now,
                    last_seen_unix_ms: now,
                };
                self.store.upsert_peer(&peer)?;
                self.connections.lock().await.insert(remote_id, conn.clone());
                let telemetry = inspect_telemetry(&conn);
                write_frame(
                    &mut send,
                    &PairResponse {
                        accepted: true,
                        display_name: self_name,
                        sas_code,
                        reason: None,
                    },
                )
                .await?;
                send.finish()?;
                (self.event_cb)(CoreEvent::PeerUpdated { peer });
                (self.event_cb)(CoreEvent::PeerConnected {
                    endpoint_id: remote_id_str,
                    telemetry,
                });
            }
            Err(reason) => {
                write_frame(
                    &mut send,
                    &PairResponse {
                        accepted: false,
                        display_name: self_name,
                        sas_code,
                        reason: Some(reason),
                    },
                )
                .await?;
                send.finish()?;
            }
        }
        Ok(())
    }

    async fn serve_control_stream(
        self: &Arc<Self>,
        peer: PeerRecord,
        send: SendStream,
        mut recv: RecvStream,
    ) -> Result<()> {
        let send = Arc::new(AsyncMutex::new(send));
        let mut watch_task: Option<tokio::task::JoinHandle<()>> = None;

        while let Some(msg) = read_frame::<_, ControlMsg>(&mut recv).await? {
            // Reload live peer record on every control request so ACL changes take effect immediately.
            let Some(peer) = self.store.get_peer(&peer.endpoint_id).ok().flatten() else {
                break;
            };
            if peer.permission == PeerPermission::Blocked {
                break;
            }
            match msg {
                ControlMsg::ListDirReq { req_id, rel_path } => {
                    let settings = self.settings.read().unwrap().clone();
                    let resp = if settings.stealth_mode {
                        ControlMsg::ListDirResp {
                            req_id,
                            rel_path,
                            entries: Vec::new(),
                            error: Some("peer is in stealth mode".into()),
                        }
                    } else if peer.permission == PeerPermission::DropOnly {
                        ControlMsg::ListDirResp {
                            req_id,
                            rel_path,
                            entries: Vec::new(),
                            error: Some("drop-only peer cannot list files".into()),
                        }
                    } else {
                        match resolve_peer_root(
                            &PathBuf::from(&settings.share_root),
                            &peer.folder_mapping,
                        )
                        .and_then(|root| list_dir(&root, &rel_path, settings.show_hidden_files))
                        {
                            Ok(entries) => ControlMsg::ListDirResp {
                                req_id,
                                rel_path,
                                entries,
                                error: None,
                            },
                            Err(e) => ControlMsg::ListDirResp {
                                req_id,
                                rel_path,
                                entries: Vec::new(),
                                error: Some(e.to_string()),
                            },
                        }
                    };
                    let mut s = send.lock().await;
                    write_frame(&mut *s, &resp).await?;
                }
                ControlMsg::SubscribeWatch => {
                    if watch_task.is_none()
                        && matches!(
                            peer.permission,
                            PeerPermission::FullPortal | PeerPermission::ReadOnly
                        )
                    {
                        let settings = self.settings.read().unwrap().clone();
                        let share_root = PathBuf::from(&settings.share_root);
                        let peer_root =
                            resolve_peer_root(&share_root, &peer.folder_mapping).ok();
                        let sub_rx = self
                            .watcher
                            .lock()
                            .unwrap()
                            .as_ref()
                            .map(|w| w.subscribe());

                        if let (Some(mut rx), Some(peer_root)) = (sub_rx, peer_root) {
                            let send_bg = send.clone();
                            let canon_share =
                                std::fs::canonicalize(&share_root).unwrap_or(share_root);
                            let canon_peer =
                                std::fs::canonicalize(&peer_root).unwrap_or(peer_root.clone());
                            let prefix = canon_peer
                                .strip_prefix(&canon_share)
                                .ok()
                                .map(|p| {
                                    p.components()
                                        .map(|c| c.as_os_str().to_string_lossy().into_owned())
                                        .collect::<Vec<_>>()
                                        .join("/")
                                })
                                .unwrap_or_default();

                            watch_task = Some(tokio::spawn(async move {
                                while let Ok(mut delta) = rx.recv().await {
                                    // Filter and re-base delta to the peer's mapped root
                                    if !prefix.is_empty() {
                                        let pref_slash = format!("{prefix}/");
                                        if let Some(stripped) =
                                            delta.rel_path.strip_prefix(&pref_slash)
                                        {
                                            delta.rel_path = stripped.to_string();
                                            if let Some(entry) = delta.entry.as_mut() {
                                                entry.rel_path = delta.rel_path.clone();
                                            }
                                        } else {
                                            continue;
                                        }
                                    }
                                    let mut s = send_bg.lock().await;
                                    if write_frame(&mut *s, &ControlMsg::FsDeltaEvent(delta))
                                        .await
                                        .is_err()
                                    {
                                        break;
                                    }
                                }
                            }));
                        }
                    }
                }
                ControlMsg::CreateDirReq { req_id, rel_path } => {
                    let settings = self.settings.read().unwrap().clone();
                    let can_write = matches!(
                        peer.permission,
                        PeerPermission::FullPortal | PeerPermission::DropOnly
                    );
                    let resp = if !can_write || settings.stealth_mode {
                        ControlMsg::CreateDirResp {
                            req_id,
                            ok: false,
                            error: Some("permission denied".into()),
                        }
                    } else {
                        let res = resolve_peer_root(
                            &PathBuf::from(&settings.share_root),
                            &peer.folder_mapping,
                        )
                        .and_then(|root| resolve_jailed_path(&root, &rel_path))
                        .and_then(|p| {
                            std::fs::create_dir_all(p)?;
                            Ok(())
                        });
                        match res {
                            Ok(()) => ControlMsg::CreateDirResp {
                                req_id,
                                ok: true,
                                error: None,
                            },
                            Err(e) => ControlMsg::CreateDirResp {
                                req_id,
                                ok: false,
                                error: Some(e.to_string()),
                            },
                        }
                    };
                    let mut s = send.lock().await;
                    write_frame(&mut *s, &resp).await?;
                }
                ControlMsg::DeleteReq { req_id, rel_path } => {
                    let settings = self.settings.read().unwrap().clone();
                    let allowed = settings.allow_delete
                        && !settings.stealth_mode
                        && peer.permission == PeerPermission::FullPortal;
                    let resp = if !allowed {
                        ControlMsg::DeleteResp {
                            req_id,
                            ok: false,
                            error: Some("remote delete disabled or permission denied".into()),
                        }
                    } else {
                        let res = resolve_peer_root(
                            &PathBuf::from(&settings.share_root),
                            &peer.folder_mapping,
                        )
                        .and_then(|root| resolve_jailed_path(&root, &rel_path))
                        .and_then(|p| {
                            if p.is_dir() {
                                std::fs::remove_dir_all(p)?;
                            } else if p.is_file() {
                                std::fs::remove_file(p)?;
                            }
                            Ok(())
                        });
                        match res {
                            Ok(()) => ControlMsg::DeleteResp {
                                req_id,
                                ok: true,
                                error: None,
                            },
                            Err(e) => ControlMsg::DeleteResp {
                                req_id,
                                ok: false,
                                error: Some(e.to_string()),
                            },
                        }
                    };
                    let mut s = send.lock().await;
                    write_frame(&mut *s, &resp).await?;
                }
                ControlMsg::GetThumbnailReq {
                    req_id,
                    rel_path,
                    max_px,
                } => {
                    let settings = self.settings.read().unwrap().clone();
                    let resp = if settings.stealth_mode || peer.permission == PeerPermission::DropOnly
                    {
                        ControlMsg::GetThumbnailResp {
                            req_id,
                            mime: String::new(),
                            data_b64: String::new(),
                            width: 0,
                            height: 0,
                            error: Some("thumbnail permission denied".into()),
                        }
                    } else {
                        let resolved = resolve_peer_root(
                            &PathBuf::from(&settings.share_root),
                            &peer.folder_mapping,
                        )
                        .and_then(|root| resolve_jailed_path(&root, &rel_path));
                        match resolved {
                            Ok(full_path) => {
                                let cache = self.thumb_cache.clone();
                                let res = tokio::task::spawn_blocking(move || {
                                    cache.get_or_generate(&full_path, max_px)
                                })
                                .await;
                                match res {
                                    Ok(Ok((width, height, jpeg))) => ControlMsg::GetThumbnailResp {
                                        req_id,
                                        mime: "image/jpeg".into(),
                                        data_b64: BASE64.encode(jpeg),
                                        width,
                                        height,
                                        error: None,
                                    },
                                    Ok(Err(e)) => ControlMsg::GetThumbnailResp {
                                        req_id,
                                        mime: String::new(),
                                        data_b64: String::new(),
                                        width: 0,
                                        height: 0,
                                        error: Some(e.to_string()),
                                    },
                                    Err(e) => ControlMsg::GetThumbnailResp {
                                        req_id,
                                        mime: String::new(),
                                        data_b64: String::new(),
                                        width: 0,
                                        height: 0,
                                        error: Some(e.to_string()),
                                    },
                                }
                            }
                            Err(e) => ControlMsg::GetThumbnailResp {
                                req_id,
                                mime: String::new(),
                                data_b64: String::new(),
                                width: 0,
                                height: 0,
                                error: Some(e.to_string()),
                            },
                        }
                    };
                    let mut s = send.lock().await;
                    write_frame(&mut *s, &resp).await?;
                }
                ControlMsg::BeamText {
                    id,
                    text,
                    sender_name,
                    timestamp_unix_ms,
                } => {
                    if text.len() <= MAX_BEAM_TEXT_BYTES {
                        (self.event_cb)(CoreEvent::TextBeamed {
                            id,
                            peer_id: peer.endpoint_id.clone(),
                            peer_name: if sender_name.trim().is_empty() {
                                peer.display_name.clone()
                            } else {
                                sender_name
                            },
                            text,
                            timestamp_unix_ms,
                        });
                    }
                }
                ControlMsg::Ping { ts_ms } => {
                    let mut s = send.lock().await;
                    write_frame(&mut *s, &ControlMsg::Pong { ts_ms }).await?;
                }
                _ => {}
            }
        }

        if let Some(handle) = watch_task {
            handle.abort();
        }
        Ok(())
    }
}

fn register_peer_addrs(memory_lookup: &MemoryLookup, peer: &PeerRecord) {
    let Ok(id) = EndpointId::from_str(&peer.endpoint_id) else {
        return;
    };
    let mut addrs = BTreeSet::new();
    if let Some(relay_str) = &peer.relay_url {
        if let Ok(url) = relay_str.parse::<RelayUrl>() {
            addrs.insert(TransportAddr::Relay(url));
        }
    }
    for sa_str in &peer.direct_addrs {
        if let Ok(sa) = sa_str.parse::<SocketAddr>() {
            addrs.insert(TransportAddr::Ip(sa));
        }
    }
    if !addrs.is_empty() {
        memory_lookup.add_endpoint_info(EndpointAddr { id, addrs });
    }
}

fn is_lan_or_mesh_ip(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(v4) => {
            let octets = v4.octets();
            v4.is_loopback()
                || v4.is_private()
                || v4.is_link_local()
                // Tailscale / CGNAT range 100.64.0.0/10
                || (octets[0] == 100 && (64..=127).contains(&octets[1]))
        }
        IpAddr::V6(v6) => {
            v6.is_loopback()
                || v6.is_unique_local()
                || v6.is_unicast_link_local()
        }
    }
}

pub fn inspect_telemetry(conn: &Connection) -> PathTelemetry {
    if conn.close_reason().is_some() {
        return PathTelemetry {
            mode: ConnectionMode::Offline,
            rtt_ms: None,
            remote_addr: None,
        };
    }
    let paths = conn.paths();
    let selected = paths.iter().find(|p| p.is_selected()).or_else(|| paths.iter().next());
    if let Some(path) = selected {
        let rtt_ms = Some(path.rtt().as_millis() as u64);
        match path.remote_addr() {
            TransportAddr::Ip(sa) => {
                let mode = if is_lan_or_mesh_ip(sa.ip()) {
                    ConnectionMode::DirectLan
                } else {
                    ConnectionMode::DirectWan
                };
                PathTelemetry {
                    mode,
                    rtt_ms,
                    remote_addr: Some(sa.to_string()),
                }
            }
            TransportAddr::Relay(url) => PathTelemetry {
                mode: ConnectionMode::Relayed,
                rtt_ms,
                remote_addr: Some(url.to_string()),
            },
            other => PathTelemetry {
                mode: ConnectionMode::DirectWan,
                rtt_ms,
                remote_addr: Some(format!("{other:?}")),
            },
        }
    } else {
        PathTelemetry {
            mode: ConnectionMode::DirectWan,
            rtt_ms: None,
            remote_addr: None,
        }
    }
}

#[allow(dead_code)]
fn _unused_pending_request_field_check(p: &PendingApproval) -> &PendingPairRequest {
    &p.request
}
