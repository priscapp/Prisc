//! The current user's MSIX packages (Windows): the registered version of a package, registering
//! one with an external location (the shell extension's sparse package), and removing one. These
//! replace the host's `Get-AppxPackage` / `Add-AppxPackage` / `Remove-AppxPackage` PowerShell calls.
//!
//! Every failure of the deployment API itself is `PRISC_E_OS` with its HRESULT in
//! `prisc_last_error_code` (`DeploymentResult.ExtendedErrorCode` for a failed deployment, such as
//! 0x80070005 access denied, 0x80073CF9 install failed or 0x80073D02 in use) and the service's
//! `ErrorText` in the message; a deployment that outlives its timeout is cancelled and answers
//! `PRISC_E_OS` with `PRISC_PACKAGE_TIMEOUT_HRESULT`.

use crate::error::Error;
use crate::ffi::types::PriscString;
use crate::{panic, util};

#[cfg(windows)]
use crate::platform::windows::package as imp;

/// `HRESULT_FROM_WIN32(ERROR_TIMEOUT)`: the code a deployment answers when it did not finish
/// within its timeout and was cancelled. The host compares `prisc_last_error_code` against it.
pub const PRISC_PACKAGE_TIMEOUT_HRESULT: u32 = 0x8007_05B4;

/// Windows: the version (`major.minor.build.revision`) of the current user's package with the
/// UTF-8 identity name `name` (case-insensitive), the highest when several are registered, as a
/// mode 1 string in `out_version` (free with `prisc_string_free`); the empty string with
/// `PRISC_S_NONE` when there is none.
///
/// Status: `PRISC_OK`; `PRISC_S_NONE` when the package is not registered for this user;
/// `PRISC_E_INVALID_ARG` for a null output, a null name with a length, an empty name or bytes that
/// are not UTF-8; `PRISC_E_OS` with the HRESULT when the package list could not be read;
/// `PRISC_E_UNSUPPORTED` off Windows.
///
/// Thread: any thread; the crate scopes its own COM apartment for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn prisc_package_registered_version_windows(name: *const u8, name_len: usize, out_version: *mut PriscString) -> i32 {
    panic::guard("prisc_package_registered_version_windows", || {
        let out_version = util::out(out_version, "out_version")?;
        let name = package_name(name, name_len)?;
        *out_version = PriscString::empty();
        #[cfg(windows)]
        {
            match imp::registered_version(name)? {
                Some(version) => {
                    *out_version = PriscString::from_string(version);
                    Ok(crate::ffi::status::PRISC_OK)
                }
                None => Ok(crate::ffi::status::PRISC_S_NONE),
            }
        }
        #[cfg(not(windows))]
        {
            let _ = name;
            Err(Error::unsupported("MSIX packages exist only on Windows"))
        }
    })
}

/// Windows: registers the package at the UTF-8 absolute path `msix_path` for the current user,
/// with its content at the absolute directory `external_location` (`AddPackageByUriAsync` with
/// `AddPackageOptions.ExternalLocationUri`, what `Add-AppxPackage -ExternalLocation` does), and
/// waits for the deployment to finish. `force_app_shutdown` (0 or 1) shuts down processes using the
/// package (`-ForceApplicationShutdown`); `force_update_from_any_version` lets the version move
/// down as well as up (`-ForceUpdateFromAnyVersion`). A deployment still running after
/// `timeout_ms` is cancelled.
///
/// Status: `PRISC_OK` (registered); `PRISC_E_INVALID_ARG` for a null pointer with a length, an
/// empty or relative path, a NUL in either path, bytes that are not UTF-8 or a zero timeout;
/// `PRISC_E_OS` with the deployment HRESULT and the service's error text when the deployment
/// failed, or `PRISC_PACKAGE_TIMEOUT_HRESULT` when it timed out; `PRISC_E_UNSUPPORTED` off Windows.
///
/// Thread: any thread; the crate scopes its own COM apartment for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn prisc_package_add_windows(
    msix_path: *const u8,
    msix_path_len: usize,
    external_location: *const u8,
    external_location_len: usize,
    force_app_shutdown: u8,
    force_update_from_any_version: u8,
    timeout_ms: u32,
) -> i32 {
    panic::guard("prisc_package_add_windows", || {
        let msix_path = absolute_path(msix_path, msix_path_len, "msix_path")?;
        let external_location = absolute_path(external_location, external_location_len, "external_location")?;
        if timeout_ms == 0 {
            return Err(Error::invalid_arg("timeout_ms was 0"));
        }
        #[cfg(windows)]
        {
            imp::add(
                msix_path,
                external_location,
                util::flag(force_app_shutdown),
                util::flag(force_update_from_any_version),
                std::time::Duration::from_millis(u64::from(timeout_ms)),
            )?;
            Ok(crate::ffi::status::PRISC_OK)
        }
        #[cfg(not(windows))]
        {
            let _ = (msix_path, external_location, force_app_shutdown, force_update_from_any_version);
            Err(Error::unsupported("MSIX packages exist only on Windows"))
        }
    })
}

/// Windows: removes every package of the current user with the UTF-8 identity name `name`
/// (case-insensitive), what `Get-AppxPackage -Name <name> | Remove-AppxPackage` does, waiting for
/// each removal; all of them share the one `timeout_ms`, after which the running removal is
/// cancelled. `*out_removed` is how many were removed (written only on success): 0 when the user
/// had none, which is success.
///
/// Status: `PRISC_OK`; `PRISC_E_INVALID_ARG` for a null output, a null name with a length, an empty
/// name, bytes that are not UTF-8 or a zero timeout; `PRISC_E_OS` with the deployment HRESULT and
/// the service's error text when a removal failed, or `PRISC_PACKAGE_TIMEOUT_HRESULT` when it timed
/// out (the packages removed before it stay removed); `PRISC_E_UNSUPPORTED` off Windows.
///
/// Thread: any thread; the crate scopes its own COM apartment for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn prisc_package_remove_windows(name: *const u8, name_len: usize, timeout_ms: u32, out_removed: *mut u32) -> i32 {
    panic::guard("prisc_package_remove_windows", || {
        let out_removed = util::out(out_removed, "out_removed")?;
        let name = package_name(name, name_len)?;
        if timeout_ms == 0 {
            return Err(Error::invalid_arg("timeout_ms was 0"));
        }
        #[cfg(windows)]
        {
            *out_removed = imp::remove(name, std::time::Duration::from_millis(u64::from(timeout_ms)))?;
            Ok(crate::ffi::status::PRISC_OK)
        }
        #[cfg(not(windows))]
        {
            let _ = (name, out_removed);
            Err(Error::unsupported("MSIX packages exist only on Windows"))
        }
    })
}

/// A package identity name: UTF-8 and not empty (an empty name would match nothing, which would
/// read as "not registered" and hide the caller's bug).
unsafe fn package_name<'a>(name: *const u8, len: usize) -> Result<&'a str, Error> {
    let name = util::utf8(name, len, "name")?;
    if name.trim().is_empty() {
        return Err(Error::invalid_arg("name is empty"));
    }
    Ok(name)
}

/// A UTF-8 absolute path without NULs.
unsafe fn absolute_path<'a>(path: *const u8, len: usize, what: &str) -> Result<&'a str, Error> {
    let path = util::utf8(path, len, what)?;
    if path.contains('\0') {
        return Err(Error::invalid_arg(format!("{what} contains a NUL")));
    }
    if !std::path::Path::new(path).is_absolute() {
        return Err(Error::invalid_arg(format!("{what} is not an absolute path: {path}")));
    }
    Ok(path)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ffi::status::PriscInteropStatus as S;

    const MSIX: &str = if cfg!(windows) {
        r"C:\Prisc\current\PriscShellExt.msix"
    } else {
        "/opt/prisc/PriscShellExt.msix"
    };
    const ROOT: &str = if cfg!(windows) { r"C:\Prisc" } else { "/opt/prisc" };

    fn add(msix: &str, root: &str, timeout_ms: u32) -> i32 {
        unsafe { prisc_package_add_windows(msix.as_ptr(), msix.len(), root.as_ptr(), root.len(), 1, 0, timeout_ms) }
    }

    #[test]
    fn bad_arguments_are_invalid_arg() {
        let mut version = PriscString::empty();
        let mut removed = 7u32;
        let name = "Prisc.ShellExtension";
        assert_eq!(
            unsafe { prisc_package_registered_version_windows(name.as_ptr(), name.len(), std::ptr::null_mut()) },
            S::InvalidArg as i32
        );
        assert_eq!(
            unsafe { prisc_package_registered_version_windows(std::ptr::null(), 3, &mut version) },
            S::InvalidArg as i32
        );
        assert_eq!(
            unsafe { prisc_package_registered_version_windows(std::ptr::null(), 0, &mut version) },
            S::InvalidArg as i32
        );
        assert_eq!(
            unsafe { prisc_package_remove_windows(name.as_ptr(), name.len(), 1000, std::ptr::null_mut()) },
            S::InvalidArg as i32
        );
        assert_eq!(
            unsafe { prisc_package_remove_windows(name.as_ptr(), name.len(), 0, &mut removed) },
            S::InvalidArg as i32
        );
        assert_eq!(
            unsafe { prisc_package_remove_windows(" ".as_ptr(), 1, 1000, &mut removed) },
            S::InvalidArg as i32
        );
        assert_eq!(removed, 7, "a refused call writes nothing");

        assert_eq!(add("", ROOT, 1000), S::InvalidArg as i32);
        assert_eq!(add("PriscShellExt.msix", ROOT, 1000), S::InvalidArg as i32);
        assert_eq!(add(MSIX, "Prisc", 1000), S::InvalidArg as i32);
        assert_eq!(add(MSIX, &format!("{ROOT}\0"), 1000), S::InvalidArg as i32);
        assert_eq!(add(MSIX, ROOT, 0), S::InvalidArg as i32);
        let invalid = [0xFFu8, 0xFE];
        assert_eq!(
            unsafe { prisc_package_add_windows(invalid.as_ptr(), invalid.len(), ROOT.as_ptr(), ROOT.len(), 1, 0, 1000) },
            S::InvalidArg as i32
        );
    }

    #[test]
    fn an_unregistered_name_answers_none_and_removes_nothing() {
        let name = "Prisc.Test.NoSuchPackage.6f1d";
        let mut version = PriscString::empty();
        let mut removed = 7u32;
        let read = unsafe { prisc_package_registered_version_windows(name.as_ptr(), name.len(), &mut version) };
        let remove = unsafe { prisc_package_remove_windows(name.as_ptr(), name.len(), 5000, &mut removed) };
        if cfg!(windows) {
            assert_eq!(read, S::None as i32);
            assert_eq!(version.len, 0);
            assert_eq!(remove, S::Ok as i32);
            assert_eq!(removed, 0);
        } else {
            assert_eq!(read, S::Unsupported as i32);
            assert_eq!(remove, S::Unsupported as i32);
            assert_eq!(add(MSIX, ROOT, 1000), S::Unsupported as i32);
        }
    }
}
