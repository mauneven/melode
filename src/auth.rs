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
    let json = serde_json::to_vec(session).map_err(|e| format!("Error serializando sesión: {e}"))?;
    let encrypted = dpapi_encrypt(&json)?;
    fs::write(path, encrypted).map_err(|e| format!("Error guardando sesión: {e}"))?;
    Ok(())
}

pub fn clear_saved_session() {
    if let Some(path) = session_file_path() {
        let _ = fs::remove_file(path);
    }
}

/// Computes YouTube Music's SAPISIDHASH Authorization header value.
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

/// Accepts raw Cookie string, `Cookie: ...` header line, or a pasted `curl` command from DevTools.
/// Returns `(normalized_cookie, sapisid)`.
pub fn parse_cookie_input(raw: &str) -> Result<(String, String), String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err("Pega tu encabezado Cookie o comando cURL de music.youtube.com".into());
    }

    let cookie_str = extract_cookie_from_input(trimmed);
    let sapisid = extract_cookie_value(&cookie_str, "__Secure-3PAPISID")
        .or_else(|| extract_cookie_value(&cookie_str, "SAPISID"))
        .or_else(|| extract_cookie_value(&cookie_str, "__Secure-1PAPISID"))
        .ok_or_else(|| {
            "No se encontró la cookie SAPISID / __Secure-3PAPISID. Asegúrate de haber iniciado sesión en music.youtube.com y copiar el encabezado Cookie completo."
                .to_string()
        })?;

    Ok((cookie_str, sapisid))
}

fn extract_cookie_from_input(input: &str) -> String {
    // Handle pasted `curl` commands (PowerShell / Bash) with -b '...' or -H 'cookie: ...'
    let lower = input.to_lowercase();
    if lower.starts_with("curl") || input.contains("cookie:") || input.contains("Cookie:") {
        for line in input.lines() {
            let l = line.trim();
            let ll = l.to_lowercase();
            if let Some(idx) = ll.find("cookie:") {
                let after = l[idx + "cookie:".len()..].trim();
                let cleaned = after
                    .trim_end_matches('^')
                    .trim_end_matches('\\')
                    .trim_end_matches('\'')
                    .trim_end_matches('"')
                    .trim();
                if cleaned.contains('=') {
                    return cleaned.to_string();
                }
            }
            if ll.starts_with("-b ") || ll.contains(" -b ") {
                if let Some(pos) = ll.find("-b ") {
                    let after = l[pos + 3..].trim();
                    let quote = after.chars().next();
                    if quote == Some('\'') || quote == Some('"') {
                        let q = quote.unwrap();
                        if let Some(end) = after[1..].find(q) {
                            return after[1..1 + end].to_string();
                        }
                    }
                }
            }
        }
    }

    input
        .trim_start_matches("Cookie:")
        .trim_start_matches("cookie:")
        .trim()
        .to_string()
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_raw_and_curl_cookies() {
        let raw = "VISITOR_INFO1_LIVE=abc; __Secure-3PAPISID=secret123/xyz; SID=foo";
        let (_, sapisid) = parse_cookie_input(raw).unwrap();
        assert_eq!(sapisid, "secret123/xyz");

        let curl = "curl 'https://music.youtube.com/youtubei/v1/browse' \\\n  -H 'cookie: SAPISID=my_tok/99; SID=bar' \\\n  -H 'origin: https://music.youtube.com'";
        let (_, sapisid2) = parse_cookie_input(curl).unwrap();
        assert_eq!(sapisid2, "my_tok/99");

        let hash = compute_sapisidhash("secret123/xyz");
        assert!(hash.starts_with("SAPISIDHASH "));
        assert!(hash.contains('_'));
    }
}
