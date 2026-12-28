use std::path::Path;
use std::time::{SystemTime, UNIX_EPOCH};

use anyhow::{Context, Result};
use iroh::{EndpointId, SecretKey};

const DPAPI_KEY_FILE: &str = "identity.dpapi";
const RAW_KEY_FILE: &str = "identity.key";

pub fn now_unix_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64
}

/// Load an existing Ed25519 secret key from `data_dir` or generate and persist a new one.
pub fn load_or_create_secret_key(data_dir: &Path, use_dpapi: bool) -> Result<SecretKey> {
    std::fs::create_dir_all(data_dir).context("create data_dir")?;

    let dpapi_path = data_dir.join(DPAPI_KEY_FILE);
    let raw_path = data_dir.join(RAW_KEY_FILE);

    if use_dpapi && cfg!(windows) {
        if dpapi_path.exists() {
            let encrypted = std::fs::read(&dpapi_path).context("read identity.dpapi")?;
            let plain = dpapi_unprotect(&encrypted).context("DPAPI decrypt identity")?;
            return key_from_slice(&plain);
        }
        let key = SecretKey::generate();
        let bytes = key.to_bytes();
        let encrypted = dpapi_protect(&bytes).context("DPAPI encrypt identity")?;
        write_atomic(&dpapi_path, &encrypted)?;
        Ok(key)
    } else {
        if raw_path.exists() {
            let plain = std::fs::read(&raw_path).context("read identity.key")?;
            return key_from_slice(&plain);
        }
        let key = SecretKey::generate();
        write_atomic(&raw_path, &key.to_bytes())?;
        Ok(key)
    }
}

fn key_from_slice(bytes: &[u8]) -> Result<SecretKey> {
    let arr: [u8; 32] = bytes
        .try_into()
        .map_err(|_| anyhow::anyhow!("invalid identity key length: {}", bytes.len()))?;
    Ok(SecretKey::from_bytes(&arr))
}

fn write_atomic(path: &Path, data: &[u8]) -> Result<()> {
    let tmp = path.with_extension("tmp");
    std::fs::write(&tmp, data).with_context(|| format!("write temp file {:?}", tmp))?;
    if path.exists() {
        let _ = std::fs::remove_file(path);
    }
    std::fs::rename(&tmp, path).with_context(|| format!("rename {:?} -> {:?}", tmp, path))?;
    Ok(())
}

/// Deterministic 6-digit Short Authentication String (SAS) shared by both peers during pairing.
pub fn compute_sas_code(id_a: &EndpointId, id_b: &EndpointId, secret: &str) -> String {
    let (first, second) = if id_a.as_bytes() <= id_b.as_bytes() {
        (id_a.as_bytes(), id_b.as_bytes())
    } else {
        (id_b.as_bytes(), id_a.as_bytes())
    };
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"teleport-sas-v1:");
    hasher.update(first);
    hasher.update(second);
    hasher.update(secret.as_bytes());
    let digest = hasher.finalize();
    let num = u32::from_be_bytes([
        digest.as_bytes()[0],
        digest.as_bytes()[1],
        digest.as_bytes()[2],
        digest.as_bytes()[3],
    ]) % 1_000_000;
    format!("{num:06}")
}

#[cfg(windows)]
pub fn dpapi_protect(plain: &[u8]) -> Result<Vec<u8>> {
    use windows_sys::Win32::Foundation::LocalFree;
    use windows_sys::Win32::Security::Cryptography::{
        CryptProtectData, CRYPTPROTECT_UI_FORBIDDEN, CRYPT_INTEGER_BLOB,
    };

    let mut in_buf = plain.to_vec();
    let in_blob = CRYPT_INTEGER_BLOB {
        cbData: in_buf.len() as u32,
        pbData: in_buf.as_mut_ptr(),
    };
    let mut out_blob = CRYPT_INTEGER_BLOB {
        cbData: 0,
        pbData: std::ptr::null_mut(),
    };

    let ok = unsafe {
        CryptProtectData(
            &in_blob,
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null_mut(),
            std::ptr::null(),
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut out_blob,
        )
    };
    if ok == 0 {
        anyhow::bail!("CryptProtectData failed");
    }
    let slice =
        unsafe { std::slice::from_raw_parts(out_blob.pbData, out_blob.cbData as usize) };
    let result = slice.to_vec();
    unsafe {
        LocalFree(out_blob.pbData as _);
    }
    Ok(result)
}

#[cfg(windows)]
pub fn dpapi_unprotect(cipher: &[u8]) -> Result<Vec<u8>> {
    use windows_sys::Win32::Foundation::LocalFree;
    use windows_sys::Win32::Security::Cryptography::{
        CryptUnprotectData, CRYPTPROTECT_UI_FORBIDDEN, CRYPT_INTEGER_BLOB,
    };

    let mut in_buf = cipher.to_vec();
    let in_blob = CRYPT_INTEGER_BLOB {
        cbData: in_buf.len() as u32,
        pbData: in_buf.as_mut_ptr(),
    };
    let mut out_blob = CRYPT_INTEGER_BLOB {
        cbData: 0,
        pbData: std::ptr::null_mut(),
    };

    let ok = unsafe {
        CryptUnprotectData(
            &in_blob,
            std::ptr::null_mut(),
            std::ptr::null(),
            std::ptr::null_mut(),
            std::ptr::null(),
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut out_blob,
        )
    };
    if ok == 0 {
        anyhow::bail!("CryptUnprotectData failed");
    }
    let slice =
        unsafe { std::slice::from_raw_parts(out_blob.pbData, out_blob.cbData as usize) };
    let result = slice.to_vec();
    unsafe {
        LocalFree(out_blob.pbData as _);
    }
    Ok(result)
}

#[cfg(not(windows))]
pub fn dpapi_protect(plain: &[u8]) -> Result<Vec<u8>> {
    Ok(plain.to_vec())
}

#[cfg(not(windows))]
pub fn dpapi_unprotect(cipher: &[u8]) -> Result<Vec<u8>> {
    Ok(cipher.to_vec())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dpapi_round_trip() {
        let secret = b"super-secret-ed25519-key-32bytes";
        let encrypted = dpapi_protect(secret).unwrap();
        #[cfg(windows)]
        assert_ne!(encrypted.as_slice(), secret.as_slice());
        let decrypted = dpapi_unprotect(&encrypted).unwrap();
        assert_eq!(decrypted.as_slice(), secret.as_slice());
    }

    #[test]
    fn load_or_create_persists_key() {
        let dir = tempfile::tempdir().unwrap();
        let k1 = load_or_create_secret_key(dir.path(), true).unwrap();
        let k2 = load_or_create_secret_key(dir.path(), true).unwrap();
        assert_eq!(k1.public(), k2.public());
        assert!(dir.path().join(DPAPI_KEY_FILE).exists());
    }

    #[test]
    fn sas_code_is_symmetric() {
        let a = SecretKey::generate().public();
        let b = SecretKey::generate().public();
        let s1 = compute_sas_code(&a, &b, "nonce-123");
        let s2 = compute_sas_code(&b, &a, "nonce-123");
        assert_eq!(s1, s2);
        assert_eq!(s1.len(), 6);
        assert!(s1.chars().all(|c| c.is_ascii_digit()));
    }
}
