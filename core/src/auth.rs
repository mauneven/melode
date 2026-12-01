use crate::models::AccountSession;
use crate::win11::{dpapi_decrypt, dpapi_encrypt};
use directories::ProjectDirs;
use sha1::{Digest, Sha1};
use std::fs;
use std::path::PathBuf;
use std::time::{SystemTime, UNIX_EPOCH};

const ORIGIN: &str = "https://music.youtube.com";

fn session_file_path() -> Option<PathBuf> {
    ProjectDirs::from("com", "melos", "Melos").map(|dirs| dirs.data_local_dir().join("session.dpapi"))
}

pub fn load_saved_session() -> Option<AccountSession> {
    let path = session_file_path()?;
    let encrypted = fs::read(path).ok()?;
    let decrypted = dpapi_decrypt(&encrypted).ok()?;
    serde_json::from_slice::<AccountSession>(&decrypted).ok()
}

pub fn save_session(session: &AccountSession) -> Result<(), String> {
    let path = session_file_path().ok_or("No se pudo obtener la carpeta local de datos")?;
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("Error creando directorio: {e}"))?;
    }
    let json =
        serde_json::to_vec(session).map_err(|e| format!("Error serializando sesión: {e}"))?;
    let encrypted = dpapi_encrypt(&json)?;
    fs::write(path, encrypted).map_err(|e| format!("Error guardando sesión: {e}"))?;
    Ok(())
}

pub fn clear_saved_session() {
    if let Some(path) = session_file_path() {
        let _ = fs::remove_file(path);
    }
}

pub fn compute_sapisidhash(sapisid: &str) -> String {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();
    let payload = format!("{now} {sapisid} {ORIGIN}");
    let mut hasher = Sha1::new();
    hasher.update(payload.as_bytes());
    let digest = hasher.finalize();
    let hex: String = digest.iter().map(|b| format!("{b:02x}")).collect();
    format!("SAPISIDHASH {now}_{hex}")
}

pub fn parse_cookie_header(cookie_str: &str) -> Result<(String, String), String> {
    let trimmed = cookie_str.trim();
    if trimmed.is_empty() {
        return Err("Cookies vacías".into());
    }
    let sapisid = extract_cookie_value(trimmed, "__Secure-3PAPISID")
        .or_else(|| extract_cookie_value(trimmed, "SAPISID"))
        .or_else(|| extract_cookie_value(trimmed, "__Secure-1PAPISID"))
        .ok_or("No se encontró la cookie de sesión de Google (SAPISID)")?;

    Ok((trimmed.to_string(), sapisid))
}

fn extract_cookie_value(cookie_header: &str, name: &str) -> Option<String> {
    for part in cookie_header.split(';') {
        let p = part.trim();
        if let Some((k, v)) = p.split_once('=') {
            if k.trim() == name {
                let val = v.trim();
                if !val.is_empty() {
                    return Some(val.to_string());
                }
            }
        }
    }
    None
}
