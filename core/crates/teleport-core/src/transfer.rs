use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant, UNIX_EPOCH};

use anyhow::{bail, Context, Result};
use iroh::endpoint::{Connection, RecvStream, SendStream};
use teleport_protocol::{
    read_frame, write_frame, AppSettings, PullReply, PullRequest, PushOffer, PushReply,
    StreamHeader, TransferAck, TransferComplete, TransferDirection, TransferProgress,
    TransferState, CHUNK_SIZE,
};
use tokio::io::{AsyncReadExt, AsyncSeekExt, AsyncWriteExt};
use tokio::sync::Mutex;

use crate::sandbox::{
    check_incoming_guardrails, resolve_conflict_path, resolve_jailed_path, PartFilePaths, PartMeta,
};

/// Simple async token-bucket rate limiter supporting live reconfiguration (`0` = unlimited).
#[derive(Clone)]
pub struct BandwidthLimiter {
    limit_bps: Arc<AtomicU64>,
    state: Arc<Mutex<Instant>>,
}

impl BandwidthLimiter {
    pub fn new(limit_kbps: u64) -> Self {
        Self {
            limit_bps: Arc::new(AtomicU64::new(limit_kbps.saturating_mul(1024))),
            state: Arc::new(Mutex::new(Instant::now())),
        }
    }

    pub fn set_limit_kbps(&self, limit_kbps: u64) {
        self.limit_bps
            .store(limit_kbps.saturating_mul(1024), Ordering::Relaxed);
    }

    pub async fn wait_for_bytes(&self, bytes: usize) {
        let bps = self.limit_bps.load(Ordering::Relaxed);
        if bps == 0 || bytes == 0 {
            return;
        }
        let needed = Duration::from_secs_f64(bytes as f64 / bps as f64);
        let sleep_until = {
            let mut next_ready = self.state.lock().await;
            let now = Instant::now();
            if *next_ready < now {
                *next_ready = now;
            }
            *next_ready += needed;
            *next_ready
        };
        let now = Instant::now();
        if sleep_until > now {
            tokio::time::sleep(sleep_until - now).await;
        }
    }
}

/// Compute BLAKE3 hash of a local file asynchronously (blocking pool).
pub async fn hash_file_blake3(path: PathBuf) -> Result<String> {
    tokio::task::spawn_blocking(move || -> Result<String> {
        let mut file = std::fs::File::open(&path)?;
        let mut hasher = blake3::Hasher::new();
        let mut buf = vec![0u8; 256 * 1024];
        loop {
            let n = std::io::Read::read(&mut file, &mut buf)?;
            if n == 0 {
                break;
            }
            hasher.update(&buf[..n]);
        }
        Ok(hasher.finalize().to_hex().to_string())
    })
    .await?
}

/// Send a local file to a remote peer over a dedicated QUIC bidirectional stream.
#[allow(clippy::too_many_arguments)]
pub async fn send_file(
    conn: &Connection,
    peer_id: &str,
    transfer_id: String,
    local_path: &Path,
    remote_rel_path: String,
    limiter: &BandwidthLimiter,
    cancel: Arc<AtomicBool>,
    progress_cb: &(dyn Fn(TransferProgress) + Send + Sync),
) -> Result<(String, u64, String)> {
    let meta = tokio::fs::metadata(local_path)
        .await
        .with_context(|| format!("stat local file {:?}", local_path))?;
    if !meta.is_file() {
        bail!("source is not a regular file: {:?}", local_path);
    }
    let total_bytes = meta.len();
    let modified_unix_ms = meta
        .modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0);

    let blake3_hash = hash_file_blake3(local_path.to_path_buf()).await?;

    let (mut send, mut recv) = conn.open_bi().await.context("open push bi stream")?;
    let offer = PushOffer {
        transfer_id: transfer_id.clone(),
        rel_path: remote_rel_path.clone(),
        total_bytes,
        blake3_hash: Some(blake3_hash.clone()),
        modified_unix_ms,
    };
    write_frame(&mut send, &StreamHeader::PushFile(offer)).await?;

    let reply: PushReply = read_frame(&mut recv)
        .await?
        .context("remote closed stream before PushReply")?;
    if !reply.accepted {
        bail!(
            "remote rejected push: {}",
            reply.reason.unwrap_or_else(|| "unknown reason".into())
        );
    }

    let resume_offset = reply.resume_offset.min(total_bytes);
    let mut file = tokio::fs::File::open(local_path).await?;
    if resume_offset > 0 {
        file.seek(std::io::SeekFrom::Start(resume_offset)).await?;
    }

    let mut sent = resume_offset;
    let mut buf = vec![0u8; CHUNK_SIZE];
    let started = Instant::now();
    let mut last_emit = Instant::now() - Duration::from_secs(1);

    loop {
        if cancel.load(Ordering::Relaxed) {
            let _ = send.reset(1u32.into());
            bail!("transfer cancelled");
        }
        let n = file.read(&mut buf).await?;
        if n == 0 {
            break;
        }
        limiter.wait_for_bytes(n).await;
        send.write_all(&buf[..n]).await?;
        sent += n as u64;

        if last_emit.elapsed() >= Duration::from_millis(80) || sent == total_bytes {
            let elapsed = started.elapsed().as_secs_f64().max(0.001);
            let speed_bps = ((sent.saturating_sub(resume_offset)) as f64 / elapsed) as u64;
            progress_cb(TransferProgress {
                transfer_id: transfer_id.clone(),
                peer_id: peer_id.to_string(),
                direction: TransferDirection::Push,
                rel_path: reply.resolved_rel_path.clone(),
                bytes_done: sent,
                total_bytes,
                speed_bps,
                state: TransferState::Active,
                error: None,
                local_path: None,
            });
            last_emit = Instant::now();
        }
    }

    write_frame(
        &mut send,
        &TransferComplete {
            blake3_hash: blake3_hash.clone(),
            total_bytes,
        },
    )
    .await?;
    send.finish()?;

    let ack: TransferAck = read_frame(&mut recv)
        .await?
        .context("remote closed stream before TransferAck")?;
    if !ack.verified {
        bail!(
            "remote verification failed: {}",
            ack.error.unwrap_or_else(|| "hash mismatch".into())
        );
    }

    progress_cb(TransferProgress {
        transfer_id,
        peer_id: peer_id.to_string(),
        direction: TransferDirection::Push,
        rel_path: reply.resolved_rel_path.clone(),
        bytes_done: total_bytes,
        total_bytes,
        speed_bps: 0,
        state: TransferState::Completed,
        error: None,
        local_path: Some(local_path.to_string_lossy().to_string()),
    });

    Ok((blake3_hash, total_bytes, reply.resolved_rel_path))
}

/// Receive a pushed file into `peer_root` using atomic `.part` writes and resume offset.
#[allow(clippy::too_many_arguments)]
pub async fn receive_file(
    mut send: SendStream,
    mut recv: RecvStream,
    peer_id: &str,
    peer_root: &Path,
    offer: PushOffer,
    settings: &AppSettings,
    limiter: &BandwidthLimiter,
    can_write: bool,
    progress_cb: &(dyn Fn(TransferProgress) + Send + Sync),
) -> Result<(String, u64, String, PathBuf)> {
    if !can_write {
        let _ = write_frame(
            &mut send,
            &PushReply {
                accepted: false,
                resume_offset: 0,
                resolved_rel_path: offer.rel_path,
                reason: Some("permission denied: read-only peer".into()),
            },
        )
        .await;
        let _ = send.finish();
        bail!("incoming push rejected: read-only peer");
    }

    // Validate sandbox + guardrails
    if let Err(e) = resolve_jailed_path(peer_root, &offer.rel_path) {
        let _ = write_frame(
            &mut send,
            &PushReply {
                accepted: false,
                resume_offset: 0,
                resolved_rel_path: offer.rel_path,
                reason: Some(e.to_string()),
            },
        )
        .await;
        let _ = send.finish();
        return Err(e);
    }

    if let Err(e) =
        check_incoming_guardrails(peer_root, &offer.rel_path, offer.total_bytes, settings)
    {
        let _ = write_frame(
            &mut send,
            &PushReply {
                accepted: false,
                resume_offset: 0,
                resolved_rel_path: offer.rel_path,
                reason: Some(e.to_string()),
            },
        )
        .await;
        let _ = send.finish();
        return Err(e);
    }

    let (final_dest, resolved_rel_path) =
        match resolve_conflict_path(peer_root, &offer.rel_path, settings.conflict_policy) {
            Ok(pair) => pair,
            Err(e) => {
                let _ = write_frame(
                    &mut send,
                    &PushReply {
                        accepted: false,
                        resume_offset: 0,
                        resolved_rel_path: offer.rel_path,
                        reason: Some(e.to_string()),
                    },
                )
                .await;
                let _ = send.finish();
                return Err(e);
            }
        };

    let part_paths = PartFilePaths::for_transfer(peer_root, &offer.transfer_id)?;
    let resume_offset = part_paths.existing_resume_offset(&offer.rel_path, offer.total_bytes);

    part_paths.write_meta(&PartMeta {
        transfer_id: offer.transfer_id.clone(),
        rel_path: offer.rel_path.clone(),
        total_bytes: offer.total_bytes,
        expected_hash: offer.blake3_hash.clone(),
    })?;

    write_frame(
        &mut send,
        &PushReply {
            accepted: true,
            resume_offset,
            resolved_rel_path: resolved_rel_path.clone(),
            reason: None,
        },
    )
    .await?;

    let mut file = if resume_offset > 0 {
        let mut f = tokio::fs::OpenOptions::new()
            .create(true)
            .write(true)
            .open(&part_paths.part_path)
            .await?;
        f.seek(std::io::SeekFrom::Start(resume_offset)).await?;
        f
    } else {
        tokio::fs::File::create(&part_paths.part_path).await?
    };

    let mut received = resume_offset;
    let mut remaining = offer.total_bytes.saturating_sub(resume_offset);
    let mut buf = vec![0u8; CHUNK_SIZE];
    let started = Instant::now();
    let mut last_emit = Instant::now() - Duration::from_secs(1);

    while remaining > 0 {
        let to_read = (remaining as usize).min(buf.len());
        let n = recv.read(&mut buf[..to_read]).await?;
        let Some(n) = n else {
            bail!(
                "stream ended early at {received}/{} bytes (partial state kept for resume)",
                offer.total_bytes
            );
        };
        if n == 0 {
            bail!("unexpected zero-byte read before completion");
        }
        limiter.wait_for_bytes(n).await;
        file.write_all(&buf[..n]).await?;
        received += n as u64;
        remaining -= n as u64;

        if last_emit.elapsed() >= Duration::from_millis(80) || remaining == 0 {
            let elapsed = started.elapsed().as_secs_f64().max(0.001);
            let speed_bps = ((received.saturating_sub(resume_offset)) as f64 / elapsed) as u64;
            progress_cb(TransferProgress {
                transfer_id: offer.transfer_id.clone(),
                peer_id: peer_id.to_string(),
                direction: TransferDirection::Pull,
                rel_path: resolved_rel_path.clone(),
                bytes_done: received,
                total_bytes: offer.total_bytes,
                speed_bps,
                state: TransferState::Active,
                error: None,
                local_path: None,
            });
            last_emit = Instant::now();
        }
    }
    file.flush().await?;
    drop(file);

    let done: TransferComplete = read_frame(&mut recv)
        .await?
        .context("sender closed stream before TransferComplete")?;

    // Compute full BLAKE3 hash of the assembled `.part` file (covers resumed bytes too)
    let actual_hash = hash_file_blake3(part_paths.part_path.clone()).await?;
    let expected = offer.blake3_hash.as_deref().unwrap_or(&done.blake3_hash);
    if actual_hash != expected || done.total_bytes != offer.total_bytes {
        part_paths.cleanup();
        let _ = write_frame(
            &mut send,
            &TransferAck {
                verified: false,
                resolved_rel_path: None,
                error: Some("BLAKE3 integrity check failed".into()),
            },
        )
        .await;
        let _ = send.finish();
        bail!("BLAKE3 integrity check failed (expected {expected}, got {actual_hash})");
    }

    part_paths.commit(&final_dest)?;

    write_frame(
        &mut send,
        &TransferAck {
            verified: true,
            resolved_rel_path: Some(resolved_rel_path.clone()),
            error: None,
        },
    )
    .await?;
    let _ = send.finish();

    progress_cb(TransferProgress {
        transfer_id: offer.transfer_id,
        peer_id: peer_id.to_string(),
        direction: TransferDirection::Pull,
        rel_path: resolved_rel_path.clone(),
        bytes_done: offer.total_bytes,
        total_bytes: offer.total_bytes,
        speed_bps: 0,
        state: TransferState::Completed,
        error: None,
        local_path: Some(final_dest.to_string_lossy().to_string()),
    });

    Ok((actual_hash, offer.total_bytes, resolved_rel_path, final_dest))
}

/// Serve a pull request by streaming a jailed file from `peer_root`.
pub async fn serve_pull(
    mut send: SendStream,
    peer_root: &Path,
    req: PullRequest,
    limiter: &BandwidthLimiter,
    can_read: bool,
) -> Result<()> {
    if !can_read {
        let _ = write_frame(
            &mut send,
            &PullReply {
                accepted: false,
                total_bytes: 0,
                blake3_hash: None,
                modified_unix_ms: 0,
                reason: Some("permission denied: drop-only peer".into()),
            },
        )
        .await;
        let _ = send.finish();
        bail!("incoming pull rejected: drop-only peer");
    }

    let path = match resolve_jailed_path(peer_root, &req.rel_path) {
        Ok(p) => p,
        Err(e) => {
            let _ = write_frame(
                &mut send,
                &PullReply {
                    accepted: false,
                    total_bytes: 0,
                    blake3_hash: None,
                    modified_unix_ms: 0,
                    reason: Some(e.to_string()),
                },
            )
            .await;
            let _ = send.finish();
            return Err(e);
        }
    };

    let meta = match tokio::fs::metadata(&path).await {
        Ok(m) if m.is_file() => m,
        _ => {
            let _ = write_frame(
                &mut send,
                &PullReply {
                    accepted: false,
                    total_bytes: 0,
                    blake3_hash: None,
                    modified_unix_ms: 0,
                    reason: Some(format!("file not found: {}", req.rel_path)),
                },
            )
            .await;
            let _ = send.finish();
            bail!("requested pull file not found: {}", req.rel_path);
        }
    };

    let total_bytes = meta.len();
    let modified_unix_ms = meta
        .modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0);

    write_frame(
        &mut send,
        &PullReply {
            accepted: true,
            total_bytes,
            blake3_hash: None,
            modified_unix_ms,
            reason: None,
        },
    )
    .await?;

    let mut file = tokio::fs::File::open(&path).await?;
    let start_offset = req.offset.min(total_bytes);
    if start_offset > 0 {
        file.seek(std::io::SeekFrom::Start(start_offset)).await?;
    }

    let mut buf = vec![0u8; CHUNK_SIZE];
    loop {
        let n = file.read(&mut buf).await?;
        if n == 0 {
            break;
        }
        limiter.wait_for_bytes(n).await;
        send.write_all(&buf[..n]).await?;
    }
    send.finish()?;
    Ok(())
}

/// Live streaming handle returned by `open_pull_stream` — usable both for disk pulls
/// and for Win32 OLE `IStream` virtual drag-out across FFI.
pub struct PullHandle {
    pub total_bytes: u64,
    pub modified_unix_ms: u64,
    recv: RecvStream,
    bytes_read: u64,
    offset: u64,
}

impl PullHandle {
    pub async fn read_chunk(&mut self, out: &mut [u8]) -> Result<usize> {
        let remaining = self.total_bytes.saturating_sub(self.offset + self.bytes_read);
        if remaining == 0 {
            return Ok(0);
        }
        let max_len = out.len().min(remaining as usize);
        match self.recv.read(&mut out[..max_len]).await? {
            Some(n) => {
                self.bytes_read += n as u64;
                Ok(n)
            }
            None => Ok(0),
        }
    }
}

pub async fn open_pull_stream(
    conn: &Connection,
    transfer_id: String,
    remote_rel_path: String,
    offset: u64,
) -> Result<PullHandle> {
    let (mut send, mut recv) = conn.open_bi().await.context("open pull bi stream")?;
    write_frame(
        &mut send,
        &StreamHeader::PullFile(PullRequest {
            transfer_id,
            rel_path: remote_rel_path,
            offset,
        }),
    )
    .await?;
    send.finish()?;

    let reply: PullReply = read_frame(&mut recv)
        .await?
        .context("remote closed stream before PullReply")?;
    if !reply.accepted {
        bail!(
            "remote rejected pull: {}",
            reply.reason.unwrap_or_else(|| "unknown reason".into())
        );
    }

    Ok(PullHandle {
        total_bytes: reply.total_bytes,
        modified_unix_ms: reply.modified_unix_ms,
        recv,
        bytes_read: 0,
        offset,
    })
}

/// Pull a remote file straight to a local destination path with atomic `.part` commit and resume.
#[allow(clippy::too_many_arguments)]
pub async fn pull_file_to_disk(
    conn: &Connection,
    peer_id: &str,
    transfer_id: String,
    remote_rel_path: String,
    local_dest_path: &Path,
    limiter: &BandwidthLimiter,
    cancel: Arc<AtomicBool>,
    progress_cb: &(dyn Fn(TransferProgress) + Send + Sync),
) -> Result<(String, u64)> {
    let parent = local_dest_path
        .parent()
        .map(Path::to_path_buf)
        .unwrap_or_else(|| PathBuf::from("."));
    tokio::fs::create_dir_all(&parent).await?;

    let part_path = local_dest_path.with_extension("teleport.part");
    let resume_offset = tokio::fs::metadata(&part_path)
        .await
        .map(|m| m.len())
        .unwrap_or(0);

    let mut handle = open_pull_stream(
        conn,
        transfer_id.clone(),
        remote_rel_path.clone(),
        resume_offset,
    )
    .await?;
    let total_bytes = handle.total_bytes;

    let actual_offset = if resume_offset > total_bytes {
        0
    } else {
        resume_offset
    };

    let mut file = if actual_offset > 0 && resume_offset <= total_bytes {
        let mut f = tokio::fs::OpenOptions::new()
            .create(true)
            .write(true)
            .open(&part_path)
            .await?;
        f.seek(std::io::SeekFrom::Start(actual_offset)).await?;
        f
    } else {
        if actual_offset != resume_offset {
            handle = open_pull_stream(conn, transfer_id.clone(), remote_rel_path.clone(), 0).await?;
        }
        tokio::fs::File::create(&part_path).await?
    };

    let mut done = actual_offset;
    let mut buf = vec![0u8; CHUNK_SIZE];
    let started = Instant::now();
    let mut last_emit = Instant::now() - Duration::from_secs(1);

    loop {
        if cancel.load(Ordering::Relaxed) {
            bail!("transfer cancelled");
        }
        let n = handle.read_chunk(&mut buf).await?;
        if n == 0 {
            break;
        }
        limiter.wait_for_bytes(n).await;
        file.write_all(&buf[..n]).await?;
        done += n as u64;

        if last_emit.elapsed() >= Duration::from_millis(80) || done == total_bytes {
            let elapsed = started.elapsed().as_secs_f64().max(0.001);
            let speed_bps = ((done.saturating_sub(actual_offset)) as f64 / elapsed) as u64;
            progress_cb(TransferProgress {
                transfer_id: transfer_id.clone(),
                peer_id: peer_id.to_string(),
                direction: TransferDirection::Pull,
                rel_path: remote_rel_path.clone(),
                bytes_done: done,
                total_bytes,
                speed_bps,
                state: TransferState::Active,
                error: None,
                local_path: None,
            });
            last_emit = Instant::now();
        }
    }

    file.flush().await?;
    drop(file);

    if done < total_bytes {
        bail!("pull incomplete: received {done}/{total_bytes} bytes");
    }

    let hash = hash_file_blake3(part_path.clone()).await?;
    if local_dest_path.exists() {
        let _ = tokio::fs::remove_file(local_dest_path).await;
    }
    tokio::fs::rename(&part_path, local_dest_path).await?;

    progress_cb(TransferProgress {
        transfer_id,
        peer_id: peer_id.to_string(),
        direction: TransferDirection::Pull,
        rel_path: remote_rel_path,
        bytes_done: total_bytes,
        total_bytes,
        speed_bps: 0,
        state: TransferState::Completed,
        error: None,
        local_path: Some(local_dest_path.to_string_lossy().to_string()),
    });

    Ok((hash, total_bytes))
}
