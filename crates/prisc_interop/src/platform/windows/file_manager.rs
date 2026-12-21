//! Windows half of `prisc_file_manager_reveal`.

use std::ffi::OsString;
use std::os::windows::ffi::{OsStrExt, OsStringExt};
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::Command;

use windows::Win32::System::SystemInformation::GetSystemWindowsDirectoryW;
use windows::Win32::UI::Shell::Common::ITEMIDLIST;
use windows::Win32::UI::Shell::{ILFree, SHOpenFolderAndSelectItems, SHParseDisplayName};
use windows_core::PCWSTR;

use crate::error::Result;
use crate::ffi::log::{self, PriscInteropLogLevel};
use crate::platform::windows::com::ScopedApartment;
use crate::platform::windows::os_error;

/// Selects `path` in the Explorer window already open on its folder, or in a new one when there is
/// none. `explorer.exe /select` cannot do that (it opens a new window every time), so it is only
/// the fallback for a shell that refuses the call.
pub(crate) fn reveal(path: &Path) -> Result<()> {
    let Err(error) = select_in_shell(path) else {
        return Ok(());
    };
    log::emit(
        PriscInteropLogLevel::Warn,
        &format!("{}; starting explorer.exe /select instead", error.message),
    );
    // the shell's own error says more than a failure to start explorer.exe would
    start_explorer(path).map_err(|_| error)
}

fn select_in_shell(path: &Path) -> Result<()> {
    let _apartment = ScopedApartment::multithreaded()?;
    let item = ItemIdList::parse(path)?;
    // With no child items, the first argument is the item to select and its parent is what opens.
    // SAFETY: an absolute item ID list, alive for the call.
    unsafe { SHOpenFolderAndSelectItems(item.0, None, 0) }.map_err(|e| os_error(&e, "SHOpenFolderAndSelectItems"))
}

/// An absolute item ID list the shell allocated, freed on drop.
struct ItemIdList(*mut ITEMIDLIST);

impl ItemIdList {
    fn parse(path: &Path) -> Result<ItemIdList> {
        let wide: Vec<u16> = path
            .as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        let mut item = std::ptr::null_mut();
        // SAFETY: a NUL-terminated UTF-16 string and an out pointer, both alive for the call.
        unsafe { SHParseDisplayName(PCWSTR(wide.as_ptr()), None, &mut item, 0, None) }.map_err(|e| os_error(&e, "SHParseDisplayName"))?;
        Ok(ItemIdList(item))
    }
}

impl Drop for ItemIdList {
    fn drop(&mut self) {
        // SAFETY: allocated by SHParseDisplayName and freed only here.
        unsafe { ILFree(Some(self.0)) };
    }
}

fn start_explorer(path: &Path) -> std::io::Result<()> {
    let mut argument = OsString::from("/select,\"");
    argument.push(path);
    argument.push("\"");
    // raw: Explorer wants the quotes after the comma, where the standard quoting never puts them
    Command::new(windows_directory().join("explorer.exe"))
        .raw_arg(argument)
        .spawn()
        .map(drop)
}

/// The Windows directory, so `explorer.exe` never resolves through PATH; empty when Windows will
/// not say, which leaves the search to CreateProcess.
fn windows_directory() -> PathBuf {
    let mut buffer = [0u16; 260];
    // SAFETY: the buffer's length travels with it.
    let length = unsafe { GetSystemWindowsDirectoryW(Some(&mut buffer)) } as usize;
    PathBuf::from(OsString::from_wide(buffer.get(..length).unwrap_or_default()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_existing_path_parses_and_a_missing_one_reports_the_hresult() {
        let _apartment = ScopedApartment::multithreaded().unwrap();
        let temp = std::env::temp_dir();
        assert!(!ItemIdList::parse(&temp).unwrap().0.is_null());
        let missing = ItemIdList::parse(&temp.join("prisc-reveal-no-such-file.mp4"));
        assert_ne!(
            missing
                .err()
                .expect("a missing file has no item")
                .code,
            0
        );
    }

    #[test]
    fn explorer_is_in_the_windows_directory() {
        assert!(windows_directory()
            .join("explorer.exe")
            .is_file());
    }
}
