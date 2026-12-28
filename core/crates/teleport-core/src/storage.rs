use std::path::{Path, PathBuf};
use std::sync::Mutex;

use anyhow::{Context, Result};
use rusqlite::{params, Connection, OptionalExtension};
use teleport_protocol::{
    AppSettings, FolderMapping, PeerPermission, PeerRecord, TransferDirection,
    TransferHistoryRecord, TransferState,
};

const DB_FILE: &str = "teleport.db";
const SETTINGS_FILE: &str = "settings.json";

pub struct Store {
    conn: Mutex<Connection>,
    settings_path: PathBuf,
}

impl Store {
    pub fn open(data_dir: &Path) -> Result<Self> {
        std::fs::create_dir_all(data_dir).context("create data_dir for store")?;
        let db_path = data_dir.join(DB_FILE);
        let conn = Connection::open(&db_path)
            .with_context(|| format!("open sqlite db {:?}", db_path))?;

        conn.execute_batch(
            r#"
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;

            CREATE TABLE IF NOT EXISTS peers (
                endpoint_id       TEXT PRIMARY KEY,
                display_name      TEXT NOT NULL,
                handle            TEXT,
                directory_url     TEXT,
                permission        TEXT NOT NULL,
                folder_mapping    TEXT NOT NULL,
                relay_url         TEXT,
                direct_addrs      TEXT NOT NULL DEFAULT '[]',
                created_unix_ms   INTEGER NOT NULL,
                last_seen_unix_ms INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS transfers (
                transfer_id       TEXT PRIMARY KEY,
                peer_id           TEXT NOT NULL,
                direction         TEXT NOT NULL,
                rel_path          TEXT NOT NULL,
                total_bytes       INTEGER NOT NULL,
                state             TEXT NOT NULL,
                blake3_hash       TEXT,
                timestamp_unix_ms INTEGER NOT NULL,
                error             TEXT,
                local_path        TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_transfers_ts ON transfers(timestamp_unix_ms DESC);
            "#,
        )
        .context("initialize sqlite schema")?;

        // Safe migration for existing teleport.db files created before local_path was added.
        let _ = conn.execute("ALTER TABLE transfers ADD COLUMN local_path TEXT", []);

        Ok(Self {
            conn: Mutex::new(conn),
            settings_path: data_dir.join(SETTINGS_FILE),
        })
    }

    pub fn load_settings(&self, default_share_dir: &str, default_name: &str) -> Result<AppSettings> {
        let mut settings = if self.settings_path.exists() {
            let raw = std::fs::read_to_string(&self.settings_path).context("read settings.json")?;
            serde_json::from_str::<AppSettings>(&raw).unwrap_or_default()
        } else {
            let mut s = AppSettings::default();
            s.display_name = default_name.to_string();
            s.share_root = default_share_dir.to_string();
            s.pull_destination = default_share_dir.to_string();
            self.save_settings(&s)?;
            s
        };

        if settings.share_root.trim().is_empty() {
            settings.share_root = default_share_dir.to_string();
        }
        if settings.pull_destination.trim().is_empty() {
            settings.pull_destination = settings.share_root.clone();
        }
        if settings.display_name.trim().is_empty() {
            settings.display_name = default_name.to_string();
        }
        Ok(settings)
    }

    pub fn save_settings(&self, settings: &AppSettings) -> Result<()> {
        let json = serde_json::to_string_pretty(settings)?;
        let tmp = self.settings_path.with_extension("json.tmp");
        std::fs::write(&tmp, json).context("write temp settings.json")?;
        if self.settings_path.exists() {
            let _ = std::fs::remove_file(&self.settings_path);
        }
        std::fs::rename(&tmp, &self.settings_path).context("commit settings.json")?;
        Ok(())
    }

    pub fn upsert_peer(&self, peer: &PeerRecord) -> Result<()> {
        let conn = self.conn.lock().unwrap();
        let permission = serde_json::to_string(&peer.permission)?;
        let folder_mapping = serde_json::to_string(&peer.folder_mapping)?;
        let direct_addrs = serde_json::to_string(&peer.direct_addrs)?;

        conn.execute(
            r#"
            INSERT INTO peers (
                endpoint_id, display_name, handle, directory_url,
                permission, folder_mapping, relay_url, direct_addrs,
                created_unix_ms, last_seen_unix_ms
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)
            ON CONFLICT(endpoint_id) DO UPDATE SET
                display_name = excluded.display_name,
                handle = excluded.handle,
                directory_url = excluded.directory_url,
                permission = excluded.permission,
                folder_mapping = excluded.folder_mapping,
                relay_url = COALESCE(excluded.relay_url, peers.relay_url),
                direct_addrs = excluded.direct_addrs,
                last_seen_unix_ms = excluded.last_seen_unix_ms
            "#,
            params![
                peer.endpoint_id,
                peer.display_name,
                peer.handle,
                peer.directory_url,
                permission,
                folder_mapping,
                peer.relay_url,
                direct_addrs,
                peer.created_unix_ms as i64,
                peer.last_seen_unix_ms as i64,
            ],
        )?;
        Ok(())
    }

    pub fn get_peer(&self, endpoint_id: &str) -> Result<Option<PeerRecord>> {
        let conn = self.conn.lock().unwrap();
        conn.query_row(
            r#"
            SELECT endpoint_id, display_name, handle, directory_url,
                   permission, folder_mapping, relay_url, direct_addrs,
                   created_unix_ms, last_seen_unix_ms
            FROM peers WHERE endpoint_id = ?1
            "#,
            params![endpoint_id],
            row_to_peer,
        )
        .optional()
        .map_err(Into::into)
    }

    pub fn list_peers(&self) -> Result<Vec<PeerRecord>> {
        let conn = self.conn.lock().unwrap();
        let mut stmt = conn.prepare(
            r#"
            SELECT endpoint_id, display_name, handle, directory_url,
                   permission, folder_mapping, relay_url, direct_addrs,
                   created_unix_ms, last_seen_unix_ms
            FROM peers ORDER BY display_name COLLATE NOCASE ASC
            "#,
        )?;
        let rows = stmt.query_map([], row_to_peer)?;
        let mut out = Vec::new();
        for r in rows {
            out.push(r?);
        }
        Ok(out)
    }

    pub fn remove_peer(&self, endpoint_id: &str) -> Result<bool> {
        let conn = self.conn.lock().unwrap();
        let count = conn.execute("DELETE FROM peers WHERE endpoint_id = ?1", params![endpoint_id])?;
        Ok(count > 0)
    }

    pub fn touch_peer_seen(&self, endpoint_id: &str, ts_ms: u64) -> Result<()> {
        let conn = self.conn.lock().unwrap();
        conn.execute(
            "UPDATE peers SET last_seen_unix_ms = ?2 WHERE endpoint_id = ?1",
            params![endpoint_id, ts_ms as i64],
        )?;
        Ok(())
    }

    pub fn record_transfer(&self, rec: &TransferHistoryRecord) -> Result<()> {
        let conn = self.conn.lock().unwrap();
        let direction = serde_json::to_string(&rec.direction)?;
        let state = serde_json::to_string(&rec.state)?;
        conn.execute(
            r#"
            INSERT INTO transfers (
                transfer_id, peer_id, direction, rel_path, total_bytes,
                state, blake3_hash, timestamp_unix_ms, error, local_path
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)
            ON CONFLICT(transfer_id) DO UPDATE SET
                state = excluded.state,
                blake3_hash = COALESCE(excluded.blake3_hash, transfers.blake3_hash),
                timestamp_unix_ms = excluded.timestamp_unix_ms,
                error = excluded.error,
                local_path = COALESCE(excluded.local_path, transfers.local_path)
            "#,
            params![
                rec.transfer_id,
                rec.peer_id,
                direction,
                rec.rel_path,
                rec.total_bytes as i64,
                state,
                rec.blake3_hash,
                rec.timestamp_unix_ms as i64,
                rec.error,
                rec.local_path,
            ],
        )?;
        Ok(())
    }

    pub fn list_transfer_history(&self, limit: u32) -> Result<Vec<TransferHistoryRecord>> {
        let conn = self.conn.lock().unwrap();
        let mut stmt = conn.prepare(
            r#"
            SELECT transfer_id, peer_id, direction, rel_path, total_bytes,
                   state, blake3_hash, timestamp_unix_ms, error, local_path
            FROM transfers ORDER BY timestamp_unix_ms DESC LIMIT ?1
            "#,
        )?;
        let rows = stmt.query_map(params![limit.max(1).min(1000)], |row| {
            let dir_s: String = row.get(2)?;
            let state_s: String = row.get(5)?;
            let direction: TransferDirection =
                serde_json::from_str(&dir_s).unwrap_or(TransferDirection::Push);
            let state: TransferState =
                serde_json::from_str(&state_s).unwrap_or(TransferState::Completed);
            Ok(TransferHistoryRecord {
                transfer_id: row.get(0)?,
                peer_id: row.get(1)?,
                direction,
                rel_path: row.get(3)?,
                total_bytes: row.get::<_, i64>(4)? as u64,
                state,
                blake3_hash: row.get(6)?,
                timestamp_unix_ms: row.get::<_, i64>(7)? as u64,
                error: row.get(8)?,
                local_path: row.get(9)?,
            })
        })?;
        let mut out = Vec::new();
        for r in rows {
            out.push(r?);
        }
        Ok(out)
    }
}

fn row_to_peer(row: &rusqlite::Row<'_>) -> rusqlite::Result<PeerRecord> {
    let perm_s: String = row.get(4)?;
    let map_s: String = row.get(5)?;
    let addrs_s: String = row.get(7)?;
    let permission: PeerPermission =
        serde_json::from_str(&perm_s).unwrap_or(PeerPermission::FullPortal);
    let folder_mapping: FolderMapping = serde_json::from_str(&map_s).unwrap_or(
        FolderMapping::SharedRoot,
    );
    let direct_addrs: Vec<String> = serde_json::from_str(&addrs_s).unwrap_or_default();

    Ok(PeerRecord {
        endpoint_id: row.get(0)?,
        display_name: row.get(1)?,
        handle: row.get(2)?,
        directory_url: row.get(3)?,
        permission,
        folder_mapping,
        relay_url: row.get(6)?,
        direct_addrs,
        created_unix_ms: row.get::<_, i64>(8)? as u64,
        last_seen_unix_ms: row.get::<_, i64>(9)? as u64,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn peer_crud_and_handle_fields() {
        let dir = tempfile::tempdir().unwrap();
        let store = Store::open(dir.path()).unwrap();

        let peer = PeerRecord {
            endpoint_id: "peer-abc".into(),
            display_name: "Alex".into(),
            handle: Some("@alex".into()),
            directory_url: Some("https://dir.teleport.example".into()),
            permission: PeerPermission::FullPortal,
            folder_mapping: FolderMapping::DedicatedSubfolder {
                subfolder_name: "Alex".into(),
            },
            relay_url: Some("https://relay.example".into()),
            direct_addrs: vec!["192.168.1.50:4444".into()],
            created_unix_ms: 1000,
            last_seen_unix_ms: 2000,
        };
        store.upsert_peer(&peer).unwrap();

        let loaded = store.get_peer("peer-abc").unwrap().unwrap();
        assert_eq!(loaded, peer);
        assert_eq!(store.list_peers().unwrap().len(), 1);

        store
            .record_transfer(&TransferHistoryRecord {
                transfer_id: "tx-1".into(),
                peer_id: "peer-abc".into(),
                direction: TransferDirection::Push,
                rel_path: "hello.txt".into(),
                total_bytes: 123,
                state: TransferState::Completed,
                blake3_hash: Some("deadbeef".into()),
                timestamp_unix_ms: 3000,
                error: None,
                local_path: Some("C:\\Share\\hello.txt".into()),
            })
            .unwrap();
        let hist = store.list_transfer_history(10).unwrap();
        assert_eq!(hist.len(), 1);
        assert_eq!(hist[0].local_path.as_deref(), Some("C:\\Share\\hello.txt"));

        assert!(store.remove_peer("peer-abc").unwrap());
        assert!(store.get_peer("peer-abc").unwrap().is_none());
    }

    #[test]
    fn settings_persist_atomically() {
        let dir = tempfile::tempdir().unwrap();
        let store = Store::open(dir.path()).unwrap();
        let mut s = store.load_settings("C:\\Share", "Mike").unwrap();
        assert_eq!(s.display_name, "Mike");
        s.stealth_mode = true;
        s.upload_limit_kbps = 2048;
        store.save_settings(&s).unwrap();

        let s2 = store.load_settings("C:\\Share", "Fallback").unwrap();
        assert!(s2.stealth_mode);
        assert_eq!(s2.upload_limit_kbps, 2048);
    }
}
