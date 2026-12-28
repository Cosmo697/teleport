use std::path::{Component, Path, PathBuf};
use std::time::UNIX_EPOCH;

use anyhow::{bail, Context, Result};
use serde::{Deserialize, Serialize};
use teleport_protocol::{AppSettings, ConflictPolicy, DirEntry, FolderMapping, TEMP_DIR_NAME};

const RESERVED_WINDOWS_NAMES: &[&str] = &[
    "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8",
    "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
];

/// Compute and ensure the local filesystem root mapped for a given peer.
pub fn resolve_peer_root(share_root: &Path, mapping: &FolderMapping) -> Result<PathBuf> {
    std::fs::create_dir_all(share_root)
        .with_context(|| format!("create share_root {:?}", share_root))?;
    let root = match mapping {
        FolderMapping::SharedRoot => share_root.to_path_buf(),
        FolderMapping::DedicatedSubfolder { subfolder_name } => {
            let safe = sanitize_folder_name(subfolder_name)?;
            resolve_jailed_path(share_root, &safe)?
        }
        FolderMapping::CustomPath { path } => PathBuf::from(path),
    };
    std::fs::create_dir_all(&root).with_context(|| format!("create peer root {:?}", root))?;
    Ok(root)
}

pub fn sanitize_folder_name(name: &str) -> Result<String> {
    let cleaned: String = name
        .chars()
        .filter(|c| !c.is_control() && !matches!(c, '/' | '\\' | ':' | '*' | '?' | '"' | '<' | '>' | '|'))
        .collect();
    let trimmed = cleaned.trim().trim_end_matches(|c| c == '.' || c == ' ');
    if trimmed.is_empty() || is_reserved_windows_name(trimmed) {
        return Ok("peer".into());
    }
    Ok(trimmed.to_string())
}

/// Strictly jail a relative path inside `root`.
/// Rejects absolute paths, UNC, drive letters, `..`, NTFS ADS (`:`), reserved Windows names,
/// control chars, trailing dots/spaces, and symlinks/junctions escaping `root`.
pub fn resolve_jailed_path(root: &Path, rel_path: &str) -> Result<PathBuf> {
    if rel_path.chars().any(|c| c == '\0' || c.is_control()) {
        bail!("path contains control characters");
    }
    let normalized = rel_path.replace('\\', "/");
    if normalized.starts_with('/') || normalized.starts_with("//") {
        bail!("absolute or UNC path rejected");
    }
    if normalized.len() >= 2 && normalized.as_bytes()[1] == b':' {
        bail!("drive-prefixed path rejected");
    }

    let trimmed = normalized.trim_matches('/');
    let canonical_root = std::fs::canonicalize(root)
        .with_context(|| format!("canonicalize share root {:?}", root))?;

    if trimmed.is_empty() || trimmed == "." {
        return Ok(canonical_root);
    }

    let mut current = canonical_root.clone();
    for seg in trimmed.split('/') {
        if seg.is_empty() || seg == "." {
            continue;
        }
        if seg == ".." {
            bail!("parent directory traversal rejected");
        }
        if seg.contains(':') {
            bail!("colon / NTFS alternate data stream rejected");
        }
        if matches!(
            seg.chars().last(),
            Some('.') | Some(' ')
        ) {
            bail!("trailing dot or space in path segment rejected");
        }
        if seg
            .chars()
            .any(|c| matches!(c, '*' | '?' | '"' | '<' | '>' | '|'))
        {
            bail!("invalid filename character rejected");
        }
        if is_reserved_windows_name(seg) {
            bail!("reserved Windows device name rejected: {seg}");
        }
        if seg.eq_ignore_ascii_case(TEMP_DIR_NAME) {
            bail!("access to internal temp directory rejected");
        }

        current.push(seg);

        // If this segment exists on disk, canonicalize it and ensure it stays inside canonical_root.
        if let Ok(meta) = std::fs::symlink_metadata(&current) {
            if meta.file_type().is_symlink() {
                let target = std::fs::canonicalize(&current)
                    .context("cannot resolve symlink inside share root")?;
                if !target.starts_with(&canonical_root) {
                    bail!("symlink escape outside share root rejected");
                }
                current = target;
            } else {
                let canon = std::fs::canonicalize(&current)?;
                if !canon.starts_with(&canonical_root) {
                    bail!("path escape outside share root rejected");
                }
                current = canon;
            }
        }
    }

    // Final safety check on components
    if current
        .components()
        .any(|c| matches!(c, Component::ParentDir))
    {
        bail!("unresolved parent directory component");
    }
    if !current.starts_with(&canonical_root) {
        bail!("resolved path escaped share root");
    }
    Ok(current)
}

/// Normalize a relative path for wire/UI display (forward slashes, no leading slash).
pub fn normalize_rel_path(path: &Path, root: &Path) -> Option<String> {
    let canon_root = std::fs::canonicalize(root).ok()?;
    let canon_path = std::fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf());
    let rel = canon_path.strip_prefix(&canon_root).ok()?;
    let mut parts = Vec::new();
    for c in rel.components() {
        let s = c.as_os_str().to_string_lossy();
        if s.eq_ignore_ascii_case(TEMP_DIR_NAME) {
            return None;
        }
        parts.push(s.into_owned());
    }
    Some(parts.join("/"))
}

fn is_reserved_windows_name(name: &str) -> bool {
    let stem = name.split('.').next().unwrap_or(name).trim().to_ascii_uppercase();
    RESERVED_WINDOWS_NAMES.iter().any(|r| *r == stem)
}

pub fn list_dir(root: &Path, rel_path: &str, show_hidden: bool) -> Result<Vec<DirEntry>> {
    let dir = resolve_jailed_path(root, rel_path)?;
    if !dir.is_dir() {
        bail!("not a directory: {rel_path}");
    }

    let base_rel = rel_path.replace('\\', "/").trim_matches('/').to_string();
    let mut entries = Vec::new();

    for item in std::fs::read_dir(&dir)? {
        let item = item?;
        let name = item.file_name().to_string_lossy().to_string();
        if name.eq_ignore_ascii_case(TEMP_DIR_NAME) {
            continue;
        }
        if !show_hidden && name.starts_with('.') {
            continue;
        }
        let meta = match item.metadata() {
            Ok(m) => m,
            Err(_) => continue,
        };
        let child_rel = if base_rel.is_empty() {
            name.clone()
        } else {
            format!("{base_rel}/{name}")
        };
        let modified_unix_ms = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_millis() as u64)
            .unwrap_or(0);
        let is_dir = meta.is_dir();
        entries.push(DirEntry {
            name,
            rel_path: child_rel,
            is_dir,
            size_bytes: if is_dir { 0 } else { meta.len() },
            modified_unix_ms,
        });
    }

    entries.sort_by(|a, b| {
        b.is_dir
            .cmp(&a.is_dir)
            .then_with(|| a.name.to_ascii_lowercase().cmp(&b.name.to_ascii_lowercase()))
    });
    Ok(entries)
}

pub fn check_incoming_guardrails(
    root: &Path,
    rel_path: &str,
    total_bytes: u64,
    settings: &AppSettings,
) -> Result<()> {
    // Max single file size
    if settings.max_file_size_mb > 0 {
        let max_bytes = settings.max_file_size_mb * 1024 * 1024;
        if total_bytes > max_bytes {
            bail!(
                "file exceeds max size limit ({} MB)",
                settings.max_file_size_mb
            );
        }
    }

    // Blocked extensions
    if !settings.blocked_extensions.is_empty() {
        let ext = Path::new(rel_path)
            .extension()
            .and_then(|e| e.to_str())
            .map(|e| e.trim_start_matches('.').to_ascii_lowercase());
        if let Some(ext) = ext {
            if settings
                .blocked_extensions
                .iter()
                .any(|b| b.trim_start_matches('.').eq_ignore_ascii_case(&ext))
            {
                bail!("file extension '.{ext}' is blocked by security policy");
            }
        }
    }

    // Quota check
    if settings.quota_mb > 0 {
        let quota_bytes = settings.quota_mb * 1024 * 1024;
        let used = dir_size_bytes(root);
        if used.saturating_add(total_bytes) > quota_bytes {
            bail!(
                "share folder quota ({} MB) would be exceeded",
                settings.quota_mb
            );
        }
    }

    Ok(())
}

pub fn dir_size_bytes(root: &Path) -> u64 {
    let mut total = 0u64;
    let Ok(entries) = std::fs::read_dir(root) else {
        return 0;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        if name.to_string_lossy().eq_ignore_ascii_case(TEMP_DIR_NAME) {
            continue;
        }
        let Ok(meta) = entry.metadata() else {
            continue;
        };
        if meta.is_file() {
            total = total.saturating_add(meta.len());
        } else if meta.is_dir() {
            total = total.saturating_add(dir_size_bytes(&entry.path()));
        }
    }
    total
}

/// Apply conflict resolution policy and return the final destination path + resolved relative path.
pub fn resolve_conflict_path(
    root: &Path,
    rel_path: &str,
    policy: ConflictPolicy,
) -> Result<(PathBuf, String)> {
    let target = resolve_jailed_path(root, rel_path)?;
    if !target.exists() || policy == ConflictPolicy::Overwrite {
        return Ok((target, rel_path.replace('\\', "/").trim_matches('/').to_string()));
    }
    if policy == ConflictPolicy::Ask {
        bail!("file already exists and conflict policy requires confirmation: {rel_path}");
    }

    // AutoRename: append " (1)", " (2)", ...
    let normalized = rel_path.replace('\\', "/").trim_matches('/').to_string();
    let (parent_rel, file_name) = match normalized.rsplit_once('/') {
        Some((p, f)) => (Some(p), f),
        None => (None, normalized.as_str()),
    };
    let path_obj = Path::new(file_name);
    let stem = path_obj
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or(file_name);
    let ext = path_obj.extension().and_then(|e| e.to_str());

    for n in 1..10_000u32 {
        let candidate_name = match ext {
            Some(e) => format!("{stem} ({n}).{e}"),
            None => format!("{stem} ({n})"),
        };
        let candidate_rel = match parent_rel {
            Some(p) => format!("{p}/{candidate_name}"),
            None => candidate_name,
        };
        let candidate_path = resolve_jailed_path(root, &candidate_rel)?;
        if !candidate_path.exists() {
            return Ok((candidate_path, candidate_rel));
        }
    }
    bail!("could not find available filename for {rel_path}")
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PartMeta {
    pub transfer_id: String,
    pub rel_path: String,
    pub total_bytes: u64,
    pub expected_hash: Option<String>,
}

/// Manages `.teleport-tmp/<transfer_id>.part` + sidecar metadata for resumable atomic writes.
pub struct PartFilePaths {
    pub part_path: PathBuf,
    pub meta_path: PathBuf,
}

impl PartFilePaths {
    pub fn for_transfer(root: &Path, transfer_id: &str) -> Result<Self> {
        let safe_id: String = transfer_id
            .chars()
            .filter(|c| c.is_ascii_alphanumeric() || *c == '-' || *c == '_')
            .collect();
        if safe_id.is_empty() {
            bail!("invalid transfer_id");
        }
        let tmp_dir = root.join(TEMP_DIR_NAME);
        std::fs::create_dir_all(&tmp_dir)?;
        Ok(Self {
            part_path: tmp_dir.join(format!("{safe_id}.part")),
            meta_path: tmp_dir.join(format!("{safe_id}.meta.json")),
        })
    }

    /// Inspect any existing `.part` file for this transfer and return a valid resume offset.
    pub fn existing_resume_offset(&self, rel_path: &str, total_bytes: u64) -> u64 {
        if !self.part_path.exists() || !self.meta_path.exists() {
            return 0;
        }
        let Ok(raw) = std::fs::read_to_string(&self.meta_path) else {
            return 0;
        };
        let Ok(meta) = serde_json::from_str::<PartMeta>(&raw) else {
            return 0;
        };
        if meta.rel_path != rel_path || meta.total_bytes != total_bytes {
            return 0;
        }
        std::fs::metadata(&self.part_path)
            .map(|m| m.len().min(total_bytes))
            .unwrap_or(0)
    }

    pub fn write_meta(&self, meta: &PartMeta) -> Result<()> {
        let raw = serde_json::to_string(meta)?;
        std::fs::write(&self.meta_path, raw)?;
        Ok(())
    }

    pub fn commit(&self, final_dest: &Path) -> Result<()> {
        if let Some(parent) = final_dest.parent() {
            std::fs::create_dir_all(parent)?;
        }
        if final_dest.exists() {
            std::fs::remove_file(final_dest)?;
        }
        std::fs::rename(&self.part_path, final_dest)?;
        let _ = std::fs::remove_file(&self.meta_path);
        Ok(())
    }

    pub fn cleanup(&self) {
        let _ = std::fs::remove_file(&self.part_path);
        let _ = std::fs::remove_file(&self.meta_path);
    }
}

/// Delete regular files inside `root` older than `max_age_days` days (skips `.teleport-tmp`).
/// Returns the number of removed files.
pub fn cleanup_expired_files(root: &Path, max_age_days: u32) -> Result<u64> {
    if max_age_days == 0 {
        return Ok(0);
    }
    let max_age = std::time::Duration::from_secs(u64::from(max_age_days) * 86_400);
    cleanup_files_older_than(root, max_age)
}

/// Delete regular files inside `root` whose modified timestamp is older than `max_age`.
pub fn cleanup_files_older_than(root: &Path, max_age: std::time::Duration) -> Result<u64> {
    if !root.exists() {
        return Ok(0);
    }
    let cutoff = std::time::SystemTime::now()
        .checked_sub(max_age)
        .unwrap_or(UNIX_EPOCH);
    let mut deleted = 0u64;
    let Ok(entries) = std::fs::read_dir(root) else {
        return Ok(0);
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        if name.to_string_lossy().eq_ignore_ascii_case(TEMP_DIR_NAME) {
            continue;
        }
        let path = entry.path();
        let Ok(meta) = entry.metadata() else {
            continue;
        };
        if meta.is_dir() {
            deleted = deleted.saturating_add(cleanup_files_older_than(&path, max_age)?);
        } else if meta.is_file() {
            if let Ok(modified) = meta.modified() {
                if modified <= cutoff && std::fs::remove_file(&path).is_ok() {
                    deleted += 1;
                }
            }
        }
    }
    Ok(deleted)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn path_jailing_blocks_attacks() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path();

        // Valid paths
        assert!(resolve_jailed_path(root, "docs/hello.txt").is_ok());
        assert!(resolve_jailed_path(root, "").is_ok());
        assert!(resolve_jailed_path(root, "sub/nested/file.png").is_ok());

        // Attacks
        let bad = [
            "../secret.txt",
            "docs/../../secret.txt",
            "/etc/passwd",
            "\\\\server\\share\\file.txt",
            "C:\\Windows\\System32\\cmd.exe",
            "C:relative.txt",
            "file.txt:ads_stream",
            "dir/CON",
            "NUL.txt",
            "COM1.log",
            "trailing.",
            "trailing ",
            "bad\0name.txt",
            ".teleport-tmp/evil.part",
            "wild*card.txt",
        ];
        for p in bad {
            assert!(
                resolve_jailed_path(root, p).is_err(),
                "expected rejection for path: {p:?}"
            );
        }
    }

    #[cfg(unix)]
    #[test]
    fn symlink_escape_rejected() {
        let root = tempfile::tempdir().unwrap();
        let outside = tempfile::tempdir().unwrap();
        let link = root.path().join("escape");
        std::os::unix::fs::symlink(outside.path(), &link).unwrap();
        assert!(resolve_jailed_path(root.path(), "escape/secret.txt").is_err());
    }

    #[test]
    fn conflict_auto_rename_works() {
        let dir = tempfile::tempdir().unwrap();
        let f1 = dir.path().join("report.pdf");
        std::fs::write(&f1, b"v1").unwrap();

        let (dest, rel) =
            resolve_conflict_path(dir.path(), "report.pdf", ConflictPolicy::AutoRename).unwrap();
        assert_eq!(rel, "report (1).pdf");
        assert!(dest.ends_with("report (1).pdf"));

        std::fs::write(&dest, b"v2").unwrap();
        let (_dest2, rel2) =
            resolve_conflict_path(dir.path(), "report.pdf", ConflictPolicy::AutoRename).unwrap();
        assert_eq!(rel2, "report (2).pdf");
    }

    #[test]
    fn guardrails_enforce_size_ext_and_quota() {
        let dir = tempfile::tempdir().unwrap();
        std::fs::write(dir.path().join("existing.bin"), vec![0u8; 1024 * 1024]).unwrap();

        let mut settings = AppSettings::default();
        settings.blocked_extensions = vec!["exe".into(), ".bat".into()];
        settings.max_file_size_mb = 2;
        settings.quota_mb = 2;

        assert!(check_incoming_guardrails(dir.path(), "bad.exe", 10, &settings).is_err());
        assert!(check_incoming_guardrails(dir.path(), "script.BAT", 10, &settings).is_err());
        assert!(
            check_incoming_guardrails(dir.path(), "huge.bin", 3 * 1024 * 1024, &settings).is_err()
        );
        // Existing 1MB + incoming 1.5MB > 2MB quota
        assert!(
            check_incoming_guardrails(dir.path(), "ok.bin", 1536 * 1024, &settings).is_err()
        );
        assert!(
            check_incoming_guardrails(dir.path(), "small.txt", 512 * 1024, &settings).is_ok()
        );
    }

    #[test]
    fn auto_cleanup_removes_only_expired_files() {
        let dir = tempfile::tempdir().unwrap();
        let old_file = dir.path().join("old.txt");
        let fresh_file = dir.path().join("fresh.txt");
        let tmp_dir = dir.path().join(TEMP_DIR_NAME);
        std::fs::create_dir_all(&tmp_dir).unwrap();
        let tmp_file = tmp_dir.join("keep.part");

        std::fs::write(&old_file, b"old").unwrap();
        std::fs::write(&tmp_file, b"part").unwrap();
        std::thread::sleep(std::time::Duration::from_millis(80));
        std::fs::write(&fresh_file, b"fresh").unwrap();

        let removed =
            cleanup_files_older_than(dir.path(), std::time::Duration::from_millis(40)).unwrap();
        assert_eq!(removed, 1);
        assert!(!old_file.exists());
        assert!(fresh_file.exists());
        assert!(tmp_file.exists());
        assert_eq!(cleanup_expired_files(dir.path(), 0).unwrap(), 0);
    }
}
