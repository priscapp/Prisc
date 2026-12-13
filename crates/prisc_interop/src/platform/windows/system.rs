//! Windows: system preferences (`prisc_system_animations_enabled`) and the screenshots folder
//! (`prisc_system_screenshots_folder`).

use windows::core::BOOL;
use windows::Win32::System::Com::CoTaskMemFree;
use windows::Win32::UI::Shell::{FOLDERID_Screenshots, SHGetKnownFolderPath, KF_FLAG_DONT_VERIFY};
use windows::Win32::UI::WindowsAndMessaging::{SystemParametersInfoW, SPI_GETCLIENTAREAANIMATION, SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS};

/// Windows' "Animation effects" setting; a failed query reads as enabled.
pub(crate) fn animations_enabled() -> bool {
    let mut enabled = BOOL(1);
    let queried = unsafe {
        SystemParametersInfoW(
            SPI_GETCLIENTAREAANIMATION,
            0,
            Some((&mut enabled as *mut BOOL).cast()),
            SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS(0),
        )
    };
    queried.is_err() || enabled.as_bool()
}

/// The Screenshots known folder's path. `KF_FLAG_DONT_VERIFY` answers the path even when the
/// folder does not exist yet (nobody has pressed Win+PrtScn on this account), rather than failing.
pub(crate) fn screenshots_folder() -> crate::error::Result<String> {
    let path = unsafe { SHGetKnownFolderPath(&FOLDERID_Screenshots, KF_FLAG_DONT_VERIFY, None) }
        .map_err(|e| super::os_error(&e, "SHGetKnownFolderPath(FOLDERID_Screenshots)"))?;
    // the shell allocates the string with CoTaskMemAlloc and hands ownership to the caller.
    let text = unsafe { path.to_string() };
    unsafe { CoTaskMemFree(Some(path.0 as *const _)) };
    text.map_err(|_| crate::error::Error::os(0, "the Screenshots folder path is not valid UTF-16"))
}
