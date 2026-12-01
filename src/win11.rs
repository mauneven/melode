use crate::models::{MediaKeyEvent, PlaybackStatus, Track};
use std::ffi::c_void;
use std::time::Duration;
use tokio::sync::mpsc::UnboundedSender;

#[cfg(windows)]
use windows::Win32::{
    Foundation::{BOOL, HLOCAL, HWND, LocalFree},
    Graphics::Dwm::{
        DWMWA_SYSTEMBACKDROP_TYPE, DWMWA_USE_IMMERSIVE_DARK_MODE, DWMWA_WINDOW_CORNER_PREFERENCE,
        DWMWCP_ROUND, DwmExtendFrameIntoClientArea, DwmSetWindowAttribute,
    },
    Security::Cryptography::{CRYPT_INTEGER_BLOB, CryptProtectData, CryptUnprotectData},
    UI::Controls::MARGINS,
};

#[cfg(windows)]
pub fn apply_windows11_mica(hwnd_raw: isize) {
    let hwnd = HWND(hwnd_raw as *mut c_void);
    unsafe {
        // Enable dark mode titlebar & frame
        let dark_mode: BOOL = BOOL(1);
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_USE_IMMERSIVE_DARK_MODE,
            (&dark_mode as *const BOOL).cast(),
            std::mem::size_of::<BOOL>() as u32,
        );

        // Rounded corners (Windows 11)
        let corner_pref = DWMWCP_ROUND;
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_WINDOW_CORNER_PREFERENCE,
            std::ptr::from_ref(&corner_pref).cast(),
            std::mem::size_of_val(&corner_pref) as u32,
        );

        // Extend DWM glass frame into the entire client area so Mica shines through transparent regions
        let margins = MARGINS {
            cxLeftWidth: -1,
            cxRightWidth: -1,
            cyTopHeight: -1,
            cyBottomHeight: -1,
        };
        let _ = DwmExtendFrameIntoClientArea(hwnd, &margins);

        // Apply Windows 11 Mica Alt (4) or Mica MainWindow (2)
        // DWMSBT_TABBEDWINDOW = 4 (Mica Alt — richer translucent dark tint), fallback to 2 (Mica)
        let mica_alt: i32 = 4;
        if DwmSetWindowAttribute(
            hwnd,
            DWMWA_SYSTEMBACKDROP_TYPE,
            (&mica_alt as *const i32).cast(),
            std::mem::size_of::<i32>() as u32,
        )
        .is_err()
        {
            let mica_main: i32 = 2;
            let _ = DwmSetWindowAttribute(
                hwnd,
                DWMWA_SYSTEMBACKDROP_TYPE,
                (&mica_main as *const i32).cast(),
                std::mem::size_of::<i32>() as u32,
            );
        }
    }
}

#[cfg(not(windows))]
pub fn apply_windows11_mica(_hwnd_raw: isize) {}

#[cfg(windows)]
pub fn dpapi_encrypt(plaintext: &[u8]) -> Result<Vec<u8>, String> {
    if plaintext.is_empty() {
        return Ok(Vec::new());
    }
    let mut input = plaintext.to_vec();
    let in_blob = CRYPT_INTEGER_BLOB {
        cbData: input.len() as u32,
        pbData: input.as_mut_ptr(),
    };
    let mut out_blob = CRYPT_INTEGER_BLOB::default();
    unsafe {
        CryptProtectData(&in_blob, None, None, None, None, 0, &mut out_blob)
            .map_err(|e| format!("DPAPI encrypt failed: {e}"))?;
        let slice = std::slice::from_raw_parts(out_blob.pbData, out_blob.cbData as usize);
        let encrypted = slice.to_vec();
        let _ = LocalFree(HLOCAL(out_blob.pbData.cast()));
        Ok(encrypted)
    }
}

#[cfg(windows)]
pub fn dpapi_decrypt(ciphertext: &[u8]) -> Result<Vec<u8>, String> {
    if ciphertext.is_empty() {
        return Ok(Vec::new());
    }
    let mut input = ciphertext.to_vec();
    let in_blob = CRYPT_INTEGER_BLOB {
        cbData: input.len() as u32,
        pbData: input.as_mut_ptr(),
    };
    let mut out_blob = CRYPT_INTEGER_BLOB::default();
    unsafe {
        CryptUnprotectData(&in_blob, None, None, None, None, 0, &mut out_blob)
            .map_err(|e| format!("DPAPI decrypt failed: {e}"))?;
        let slice = std::slice::from_raw_parts(out_blob.pbData, out_blob.cbData as usize);
        let decrypted = slice.to_vec();
        let _ = LocalFree(HLOCAL(out_blob.pbData.cast()));
        Ok(decrypted)
    }
}

#[cfg(not(windows))]
pub fn dpapi_encrypt(plaintext: &[u8]) -> Result<Vec<u8>, String> {
    Ok(plaintext.to_vec())
}

#[cfg(not(windows))]
pub fn dpapi_decrypt(ciphertext: &[u8]) -> Result<Vec<u8>, String> {
    Ok(ciphertext.to_vec())
}

pub struct SmtcController {
    controls: Option<souvlaki::MediaControls>,
}

impl SmtcController {
    pub fn new(hwnd_raw: isize, tx: UnboundedSender<MediaKeyEvent>) -> Self {
        let config = souvlaki::PlatformConfig {
            dbus_name: "melos",
            display_name: "Melos",
            hwnd: Some(hwnd_raw as *mut c_void),
        };
        let mut controls = match souvlaki::MediaControls::new(config) {
            Ok(c) => Some(c),
            Err(_) => None,
        };
        if let Some(ctrl) = controls.as_mut() {
            let _ = ctrl.attach(move |event: souvlaki::MediaControlEvent| {
                let mapped = match event {
                    souvlaki::MediaControlEvent::Play => Some(MediaKeyEvent::Play),
                    souvlaki::MediaControlEvent::Pause => Some(MediaKeyEvent::Pause),
                    souvlaki::MediaControlEvent::Toggle => Some(MediaKeyEvent::Toggle),
                    souvlaki::MediaControlEvent::Next => Some(MediaKeyEvent::Next),
                    souvlaki::MediaControlEvent::Previous => Some(MediaKeyEvent::Previous),
                    souvlaki::MediaControlEvent::Stop => Some(MediaKeyEvent::Stop),
                    _ => None,
                };
                if let Some(ev) = mapped {
                    let _ = tx.send(ev);
                }
            });
        }
        Self { controls }
    }

    pub fn update_metadata(&mut self, track: &Track) {
        if let Some(ctrl) = self.controls.as_mut() {
            let duration = if track.duration_secs > 0.0 {
                Some(Duration::from_secs_f64(track.duration_secs))
            } else {
                None
            };
            let cover_url = if !track.high_res_thumbnail_url.is_empty() {
                Some(track.high_res_thumbnail_url.as_str())
            } else if !track.thumbnail_url.is_empty() {
                Some(track.thumbnail_url.as_str())
            } else {
                None
            };
            let _ = ctrl.set_metadata(souvlaki::MediaMetadata {
                title: Some(track.title.as_str()),
                artist: Some(track.artist.as_str()),
                album: track.album.as_deref(),
                duration,
                cover_url,
            });
        }
    }

    pub fn update_playback(&mut self, status: &PlaybackStatus, position_secs: f64) {
        if let Some(ctrl) = self.controls.as_mut() {
            let progress = Some(souvlaki::MediaPosition(Duration::from_secs_f64(
                position_secs.max(0.0),
            )));
            let pb = match status {
                PlaybackStatus::Playing => souvlaki::MediaPlayback::Playing { progress },
                PlaybackStatus::Paused | PlaybackStatus::Loading => {
                    souvlaki::MediaPlayback::Paused { progress }
                }
                PlaybackStatus::Stopped | PlaybackStatus::Error(_) => {
                    souvlaki::MediaPlayback::Stopped
                }
            };
            let _ = ctrl.set_playback(pb);
        }
    }
}
