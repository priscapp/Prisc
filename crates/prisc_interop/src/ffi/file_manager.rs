//! The OS file manager (README section 4.4): showing a file in its folder.

use std::io::ErrorKind;
use std::path::Path;

use crate::error::{Error, Result};
use crate::ffi::status::{PRISC_OK, PRISC_S_NONE};
use crate::{panic, util};

/// Shows the UTF-8 absolute path `path` (a file or a directory) in the OS file manager: its parent
/// folder open, the item selected.
/// - Windows: `SHOpenFolderAndSelectItems`, which brings an Explorer window already open on the
///   folder to the front and moves its selection, and opens a window only when there is none. When
///   the shell refuses, `explorer.exe /select` is started instead, which always opens a new one.
/// - macOS: `open -R` (Finder).
/// - Linux: `org.freedesktop.FileManager1.ShowItems` over D-Bus; without a file manager that
///   answers it, `xdg-open` on the parent folder, with nothing selected.
///
/// Can take seconds when the file manager is slow or the path is on a network drive, so a UI
/// thread should not wait for it.
///
/// Status: `PRISC_OK`; `PRISC_S_NONE` when nothing exists at `path` (nothing is opened);
/// `PRISC_E_INVALID_ARG` for a null pointer with a length, text that is not UTF-8, a NUL in `path`,
/// or an empty or relative path; `PRISC_E_OS` with the OS code when the file manager could not be
/// asked; `PRISC_E_UNSUPPORTED` on any other OS.
///
/// Thread: any thread; the crate scopes its own COM apartment for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn prisc_file_manager_reveal(path: *const u8, len: usize) -> i32 {
    panic::guard("prisc_file_manager_reveal", || reveal(util::utf8(path, len, "path")?))
}

fn reveal(path: &str) -> Result {
    if path.contains('\0') {
        return Err(Error::invalid_arg("path contains a NUL"));
    }
    let path = Path::new(path);
    if !path.is_absolute() {
        return Err(Error::invalid_arg(format!("path is not absolute: {}", path.display())));
    }
    // Only a definite "not there" stops here; whatever else went wrong is the file manager's to say.
    if matches!(path.symlink_metadata(), Err(e) if e.kind() == ErrorKind::NotFound) {
        return Ok(PRISC_S_NONE);
    }
    #[cfg(windows)]
    crate::platform::windows::file_manager::reveal(path)?;
    #[cfg(target_os = "macos")]
    crate::platform::macos::file_manager::reveal(path)?;
    #[cfg(target_os = "linux")]
    crate::platform::linux::file_manager::reveal(path)?;
    #[cfg(not(any(windows, target_os = "macos", target_os = "linux")))]
    return Err(Error::unsupported("no file manager integration on this OS"));
    #[cfg(any(windows, target_os = "macos", target_os = "linux"))]
    Ok(PRISC_OK)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ffi::status::PriscInteropStatus as S;

    fn call(path: &[u8]) -> i32 {
        unsafe { prisc_file_manager_reveal(path.as_ptr(), path.len()) }
    }

    #[test]
    fn bad_paths_are_invalid_arg() {
        assert_eq!(unsafe { prisc_file_manager_reveal(std::ptr::null(), 3) }, S::InvalidArg as i32);
        assert_eq!(call(b""), S::InvalidArg as i32);
        assert_eq!(call(b"video.mp4"), S::InvalidArg as i32);
        assert_eq!(call(b"/tmp\0/x"), S::InvalidArg as i32);
        assert_eq!(call(&[0xFF, 0xFE]), S::InvalidArg as i32);
    }

    // Revealing a real file would open a window on the machine running the tests.
    #[test]
    fn a_missing_file_opens_nothing() {
        let missing = std::env::temp_dir().join("prisc-reveal-no-such-file.mp4");
        assert_eq!(call(missing.to_str().unwrap().as_bytes()), PRISC_S_NONE);
    }
}
