use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::time::{Duration, UNIX_EPOCH};

use anyhow::{Context, Result};
use notify::{Event, EventKind, RecommendedWatcher, RecursiveMode, Watcher};
use teleport_protocol::{DirEntry, FsDelta, FsDeltaKind, TEMP_DIR_NAME};
use tokio::sync::{broadcast, mpsc};

use crate::sandbox::normalize_rel_path;

/// Debounced filesystem watcher for a Share Folder.
/// Emits `FsDelta` events over a broadcast channel, ignoring `.teleport-tmp`.
pub struct ShareWatcher {
    _watcher: RecommendedWatcher,
    tx: broadcast::Sender<FsDelta>,
}

impl ShareWatcher {
    pub fn start(root: PathBuf) -> Result<Self> {
        std::fs::create_dir_all(&root).with_context(|| format!("create watch root {:?}", root))?;
        let (tx, _) = broadcast::channel::<FsDelta>(256);
        let (raw_tx, mut raw_rx) = mpsc::unbounded_channel::<Event>();

        let mut watcher = notify::recommended_watcher(move |res: notify::Result<Event>| {
            if let Ok(event) = res {
                let _ = raw_tx.send(event);
            }
        })
        .context("create filesystem watcher")?;

        watcher
            .watch(&root, RecursiveMode::Recursive)
            .with_context(|| format!("watch directory {:?}", root))?;

        let tx_bg = tx.clone();
        let root_bg = root.clone();

        tokio::spawn(async move {
            let mut pending: HashMap<PathBuf, EventKind> = HashMap::new();
            let debounce = Duration::from_millis(150);

            loop {
                if pending.is_empty() {
                    let Some(ev) = raw_rx.recv().await else {
                        break;
                    };
                    queue_event(&mut pending, ev);
                } else {
                    match tokio::time::timeout(debounce, raw_rx.recv()).await {
                        Ok(Some(ev)) => {
                            queue_event(&mut pending, ev);
                        }
                        Ok(None) => break,
                        Err(_) => {
                            // Debounce window elapsed: flush deltas
                            for (path, kind) in pending.drain() {
                                if let Some(delta) = build_delta(&root_bg, &path, kind) {
                                    let _ = tx_bg.send(delta);
                                }
                            }
                        }
                    }
                }
            }
        });

        Ok(Self {
            _watcher: watcher,
            tx,
        })
    }

    pub fn subscribe(&self) -> broadcast::Receiver<FsDelta> {
        self.tx.subscribe()
    }
}

fn queue_event(pending: &mut HashMap<PathBuf, EventKind>, ev: Event) {
    if matches!(ev.kind, EventKind::Access(_) | EventKind::Other) {
        return;
    }
    for path in ev.paths {
        if path
            .components()
            .any(|c| c.as_os_str().to_string_lossy().eq_ignore_ascii_case(TEMP_DIR_NAME))
        {
            continue;
        }
        pending.insert(path, ev.kind);
    }
}

fn build_delta(root: &Path, path: &Path, kind: EventKind) -> Option<FsDelta> {
    // Compute relative path even when the file has already been deleted.
    let rel_path = normalize_rel_path(path, root).or_else(|| {
        let canon_root = std::fs::canonicalize(root).ok()?;
        let rel = path.strip_prefix(&canon_root).or_else(|_| path.strip_prefix(root)).ok()?;
        let mut parts = Vec::new();
        for c in rel.components() {
            let s = c.as_os_str().to_string_lossy();
            if s.eq_ignore_ascii_case(TEMP_DIR_NAME) {
                return None;
            }
            parts.push(s.into_owned());
        }
        Some(parts.join("/"))
    })?;

    if rel_path.is_empty() {
        return None;
    }

    if path.exists() {
        let meta = std::fs::metadata(path).ok()?;
        let name = path.file_name()?.to_string_lossy().to_string();
        let is_dir = meta.is_dir();
        let modified_unix_ms = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_millis() as u64)
            .unwrap_or(0);
        let delta_kind = match kind {
            EventKind::Create(_) => FsDeltaKind::Created,
            _ => FsDeltaKind::Modified,
        };
        Some(FsDelta {
            kind: delta_kind,
            rel_path: rel_path.clone(),
            entry: Some(DirEntry {
                name,
                rel_path,
                is_dir,
                size_bytes: if is_dir { 0 } else { meta.len() },
                modified_unix_ms,
            }),
        })
    } else {
        Some(FsDelta {
            kind: FsDeltaKind::Removed,
            rel_path,
            entry: None,
        })
    }
}
