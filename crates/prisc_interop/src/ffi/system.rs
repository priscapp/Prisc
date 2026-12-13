//! System preferences (README section 4.2).

use crate::error::Result;
use crate::ffi::status::{PRISC_OK, PRISC_S_NONE};
use crate::ffi::types::PriscString;
use crate::{panic, util};

/// Whether the user wants UI animations: Windows' "Animation effects"
/// (`SPI_GETCLIENTAREAANIMATION`; a failed query reads as enabled, as it did in C#), macOS'
/// inverse of Reduce Motion (`NSWorkspace.accessibilityDisplayShouldReduceMotion`). Always 1 on a
/// platform with neither setting. Writes 1 or 0 to `out_enabled`.
///
/// Status: `PRISC_OK`; `PRISC_E_INVALID_ARG` for a null `out_enabled`.
///
/// Thread: any thread.
#[no_mangle]
pub unsafe extern "C" fn prisc_system_animations_enabled(out_enabled: *mut u8) -> i32 {
    panic::guard("prisc_system_animations_enabled", || animations_enabled(out_enabled))
}

unsafe fn animations_enabled(out_enabled: *mut u8) -> Result {
    let out_enabled = util::out(out_enabled, "out_enabled")?;
    #[cfg(windows)]
    let enabled = crate::platform::windows::system::animations_enabled();
    #[cfg(target_os = "macos")]
    let enabled = crate::platform::macos::system::animations_enabled();
    #[cfg(not(any(windows, target_os = "macos")))]
    let enabled = true;
    *out_enabled = util::to_flag(enabled);
    Ok(PRISC_OK)
}

/// Where the system saves screenshots, as an absolute path in a mode 1 string in `out_path` (free
/// with `prisc_string_free`). Windows: the Screenshots known folder (`FOLDERID_Screenshots`, where
/// Win+PrtScn and the Snipping Tool save), wherever the user or OneDrive moved it, answered even
/// when the folder does not exist yet. macOS: the `location` the Screenshot app saves to
/// (`com.apple.screencapture`), with a leading `~` expanded, or the Desktop when it was never
/// changed. The empty string with `PRISC_S_NONE` on a platform with no such folder.
///
/// Status: `PRISC_OK`; `PRISC_S_NONE` on a platform with no screenshots folder (or a macOS
/// without a home directory); `PRISC_E_INVALID_ARG` for a null `out_path`; `PRISC_E_OS` with the
/// HRESULT when Windows could not resolve the known folder.
///
/// Thread: any thread.
#[no_mangle]
pub unsafe extern "C" fn prisc_system_screenshots_folder(out_path: *mut PriscString) -> i32 {
    panic::guard("prisc_system_screenshots_folder", || screenshots_folder(out_path))
}

unsafe fn screenshots_folder(out_path: *mut PriscString) -> Result {
    let out_path = util::out(out_path, "out_path")?;
    *out_path = PriscString::empty();
    #[cfg(windows)]
    let folder = Some(crate::platform::windows::system::screenshots_folder()?);
    #[cfg(target_os = "macos")]
    let folder = crate::platform::macos::system::screenshots_folder();
    #[cfg(not(any(windows, target_os = "macos")))]
    let folder: Option<String> = None;
    match folder {
        Some(folder) if !folder.is_empty() => {
            *out_path = PriscString::from_string(folder);
            Ok(PRISC_OK)
        }
        _ => Ok(PRISC_S_NONE),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ffi::status::PriscInteropStatus;

    #[test]
    fn the_answer_is_a_flag() {
        let mut enabled = 7u8;
        assert_eq!(unsafe { prisc_system_animations_enabled(&mut enabled) }, PRISC_OK);
        assert!(enabled <= 1, "{enabled}");
        if !cfg!(any(windows, target_os = "macos")) {
            assert_eq!(enabled, 1);
        }
    }

    #[test]
    fn a_null_out_is_invalid_arg() {
        assert_eq!(
            unsafe { prisc_system_animations_enabled(std::ptr::null_mut()) },
            PriscInteropStatus::InvalidArg as i32
        );
    }

    #[test]
    fn the_screenshots_folder_is_absolute_where_there_is_one() {
        let mut path = PriscString::empty();
        let status = unsafe { prisc_system_screenshots_folder(&mut path) };
        let text = unsafe { path.as_str() }.to_owned();
        unsafe { path.release() };
        if cfg!(any(windows, target_os = "macos")) {
            assert_eq!(status, PRISC_OK);
            assert!(std::path::Path::new(&text).is_absolute(), "{text}");
        } else {
            assert_eq!(status, PRISC_S_NONE);
            assert!(text.is_empty());
        }
    }

    #[test]
    fn a_null_screenshots_out_is_invalid_arg() {
        assert_eq!(
            unsafe { prisc_system_screenshots_folder(std::ptr::null_mut()) },
            PriscInteropStatus::InvalidArg as i32
        );
    }
}
