use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant, UNIX_EPOCH};

use anyhow::{bail, Context, Result};
use flate2::read::DeflateDecoder;
use flate2::write::DeflateEncoder;
use flate2::Compression;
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

/// Returns true when the file extension typically benefits from fast on-the-fly deflate compression.
pub fn is_compressible_path(path: &str) -> bool {
    let ext = Path::new(path)
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();
    matches!(
        ext.as_str(),
        "txt"
            | "md"
            | "json"
            | "xml"
            | "yaml"
            | "yml"
            | "toml"
            | "csv"
            | "tsv"
            | "log"
            | "html"
            | "htm"
            | "css"
            | "js"
            | "ts"
            | "jsx"
            | "tsx"
            | "rs"
            | "cs"
            | "py"
            | "go"
            | "java"
            | "cpp"
            | "c"
            | "h"
            | "hpp"
            | "ps1"
            | "sh"
            | "bat"
            | "sql"
            | "svg"
            | "bmp"
            | "wav"
            | "tif"
            | "tiff"
            | "axaml"
            | "xaml"
            | "ini"
            | "cfg"
            | "conf"
    )
}

fn deflate_chunk(raw: &[u8]) -> Result<Vec<u8>> {
    let mut enc = DeflateEncoder::new(Vec::with_capacity(raw.len() / 2 + 16), Compression::fast());
    enc.write_all(raw)?;
    Ok(enc.finish()?)
}

fn inflate_chunk(compressed: &[u8]) -> Result<Vec<u8>> {
    let mut dec = DeflateDecoder::new(compressed);
    let mut out = Vec::with_capacity(compressed.len().saturating_mul(2).min(CHUNK_SIZE * 2));
    dec.read_to_end(&mut out)?;
    Ok(out)
}

async fn write_compressed_chunk(send: &mut SendStream, raw: &[u8]) -> Result<()> {
    let compressed = deflate_chunk(raw)?;
    let len = u32::try_from(compressed.len()).context("compressed chunk too large")?;
    send.write_all(&len.to_be_bytes()).await?;
    send.write_all(&compressed).await?;
    Ok(())
}

async fn read_compressed_chunk(recv: &mut RecvStream) -> Result<Option<Vec<u8>>> {
    let mut len_buf = [0u8; 4];
    match recv.read_exact(&mut len_buf).await {
        Ok(()) => {}
        Err(iroh::endpoint::ReadExactError::FinishedEarly(0)) => return Ok(None),
        Err(e) => return Err(e.into()),
    }
    let len = u32::from_be_bytes(len_buf) as usize;
    if len == 0 {
        return Ok(None);
    }
    if len > CHUNK_SIZE * 4 {
        bail!("compressed chunk exceeds safety limit: {len}");
    }
    let mut comp = vec![0u8; len];
    recv.read_exact(&mut comp).await?;
    Ok(Some(inflate_chunk(&comp)?))
}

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
    enable_compression: bool,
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
    let offer_comp = if enable_compression && total_bytes > 0 && is_compressible_path(&remote_rel_path) {
        Some("deflate".to_string())
    } else {
        None
    };
    let offer = PushOffer {
        transfer_id: transfer_id.clone(),
        rel_path: remote_rel_path.clone(),
        total_bytes,
        blake3_hash: Some(blake3_hash.clone()),
        modified_unix_ms,
        compression: offer_comp,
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

    let use_deflate = reply.compression.as_deref() == Some("deflate");
    let resume_offset = if use_deflate {
        0
    } else {
        reply.resume_offset.min(total_bytes)
    };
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
        if use_deflate {
            write_compressed_chunk(&mut send, &buf[..n]).await?;
        } else {
            send.write_all(&buf[..n]).await?;
        }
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

    if use_deflate {
        send.write_all(&0u32.to_be_bytes()).await?;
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
                compression: None,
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
                compression: None,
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
                compression: None,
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
                        compression: None,
                    },
                )
                .await;
                let _ = send.finish();
                return Err(e);
            }
        };

    let part_paths = PartFilePaths::for_transfer(peer_root, &offer.transfer_id)?;
    let resume_offset = part_paths.existing_resume_offset(&offer.rel_path, offer.total_bytes);
    let use_deflate = offer.compression.as_deref() == Some("deflate")
        && resume_offset == 0
        && settings.enable_compression;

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
            compression: if use_deflate {
                Some("deflate".into())
            } else {
                None
            },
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

    if use_deflate {
        while let Some(raw_chunk) = read_compressed_chunk(&mut recv).await? {
            if raw_chunk.is_empty() {
                continue;
            }
            limiter.wait_for_bytes(raw_chunk.len()).await;
            file.write_all(&raw_chunk).await?;
            received += raw_chunk.len() as u64;
            remaining = offer.total_bytes.saturating_sub(received);

            if last_emit.elapsed() >= Duration::from_millis(80) || remaining == 0 {
                let elapsed = started.elapsed().as_secs_f64().max(0.001);
                let speed_bps = (received as f64 / elapsed) as u64;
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
        if received != offer.total_bytes {
            bail!(
                "compressed stream ended at {received}/{} bytes",
                offer.total_bytes
            );
        }
    } else {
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
                compression: None,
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
                    compression: None,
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
                    compression: None,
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

    let use_deflate = req.accept_compression
        && req.offset == 0
        && total_bytes > 0
        && is_compressible_path(&req.rel_path);

    write_frame(
        &mut send,
        &PullReply {
            accepted: true,
            total_bytes,
            blake3_hash: None,
            modified_unix_ms,
            reason: None,
            compression: if use_deflate {
                Some("deflate".into())
            } else {
                None
            },
        },
    )
    .await?;

    let mut file = tokio::fs::File::open(&path).await?;
    let start_offset = if use_deflate {
        0
    } else {
        req.offset.min(total_bytes)
    };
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
        if use_deflate {
            write_compressed_chunk(&mut send, &buf[..n]).await?;
        } else {
            send.write_all(&buf[..n]).await?;
        }
    }
    if use_deflate {
        send.write_all(&0u32.to_be_bytes()).await?;
    }
    send.finish()?;
    Ok(())
}

/// Live streaming handle returned by `open_pull_stream` — usable both for disk pulls
/// and for Win32 OLE `IStream` virtual drag-out across FFI.
pub struct PullHandle {
    pub total_bytes: u64,
    pub modified_unix_ms: u64,
    pub compression: Option<String>,
    recv: RecvStream,
    bytes_read: u64,
    offset: u64,
    pending_raw: Vec<u8>,
    pending_pos: usize,
}

impl PullHandle {
    pub async fn read_chunk(&mut self, out: &mut [u8]) -> Result<usize> {
        if self.compression.as_deref() == Some("deflate") {
            if self.pending_pos >= self.pending_raw.len() {
                match read_compressed_chunk(&mut self.recv).await? {
                    Some(chunk) => {
                        self.pending_raw = chunk;
                        self.pending_pos = 0;
                    }
                    None => return Ok(0),
                }
            }
            let avail = self.pending_raw.len() - self.pending_pos;
            let n = out.len().min(avail);
            out[..n].copy_from_slice(&self.pending_raw[self.pending_pos..self.pending_pos + n]);
            self.pending_pos += n;
            self.bytes_read += n as u64;
            return Ok(n);
        }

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
    open_pull_stream_with_options(conn, transfer_id, remote_rel_path, offset, false).await
}

pub async fn open_pull_stream_with_options(
    conn: &Connection,
    transfer_id: String,
    remote_rel_path: String,
    offset: u64,
    accept_compression: bool,
) -> Result<PullHandle> {
    let (mut send, mut recv) = conn.open_bi().await.context("open pull bi stream")?;
    write_frame(
        &mut send,
        &StreamHeader::PullFile(PullRequest {
            transfer_id,
            rel_path: remote_rel_path,
            offset,
            accept_compression,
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
        compression: reply.compression,
        recv,
        bytes_read: 0,
        offset,
        pending_raw: Vec::new(),
        pending_pos: 0,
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
    enable_compression: bool,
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

    let want_comp = enable_compression && resume_offset == 0 && is_compressible_path(&remote_rel_path);
    let mut handle = open_pull_stream_with_options(
        conn,
        transfer_id.clone(),
        remote_rel_path.clone(),
        resume_offset,
        want_comp,
    )
    .await?;
    let total_bytes = handle.total_bytes;

    let actual_offset = if resume_offset > total_bytes || handle.compression.as_deref() == Some("deflate") {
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
        if actual_offset != resume_offset && handle.compression.is_none() {
            handle = open_pull_stream_with_options(
                conn,
                transfer_id.clone(),
                remote_rel_path.clone(),
                0,
                enable_compression && is_compressible_path(&remote_rel_path),
            )
            .await?;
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
