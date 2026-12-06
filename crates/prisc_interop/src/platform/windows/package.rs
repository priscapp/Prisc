//! Windows halves of `prisc_package_*`: the current user's MSIX packages through
//! `Windows.Management.Deployment.PackageManager`, the API `Get-AppxPackage`, `Add-AppxPackage` and
//! `Remove-AppxPackage` wrap. The host used to spawn `powershell.exe` for these, which fails
//! outright where PowerShell is missing from PATH or blocked by policy, and costs a process start
//! per question on every app start.
//!
//! Deployment operations are asynchronous. Each one is waited for here with a deadline: the
//! deployment service can hang (a wedged AppX service, an app it waits to shut down), and the
//! callers (a background thread at startup, a Velopack hook that is killed after 15 s) must get an
//! answer, so an operation still running at the deadline is cancelled and reported as
//! `HRESULT_FROM_WIN32(ERROR_TIMEOUT)`.

use std::sync::Arc;
use std::time::{Duration, Instant};

use windows::Foundation::Uri;
use windows::Management::Deployment::{AddPackageOptions, DeploymentProgress, DeploymentResult, PackageManager, PackageTypes};
use windows::Win32::Foundation::{CloseHandle, ERROR_CANCELLED, ERROR_TIMEOUT, E_FAIL, HANDLE, RPC_S_CALLPENDING};
use windows::Win32::System::Com::{CoWaitForMultipleHandles, COWAIT_DEFAULT};
use windows::Win32::System::Threading::{CreateEventW, SetEvent};
use windows_core::{GUID, HRESULT, HSTRING, PCWSTR};
use windows_future::{AsyncOperationWithProgressCompletedHandler, AsyncStatus, IAsyncOperationWithProgress};

use crate::error::{Error, Result};
use crate::platform::windows::com::ScopedApartment;
use crate::platform::windows::os_error;

type DeploymentOperation = IAsyncOperationWithProgress<DeploymentResult, DeploymentProgress>;

/// How long a timed-out operation is given to settle after `Cancel`, so the answer reflects what
/// actually happened when the operation finished in that window, and the service is not left
/// mid-operation by a caller that went on to try again at once.
const CANCEL_GRACE: Duration = Duration::from_secs(5);

/// The highest version (`major.minor.build.revision`) of the current user's packages named `name`
/// (the identity name, matched case-insensitively as the deployment stack does), or `None` when
/// the user has none.
pub(crate) fn registered_version(name: &str) -> Result<Option<String>> {
    let _apartment = ScopedApartment::multithreaded()?;
    let mut best: Option<[u16; 4]> = None;
    for package in find_packages(name)? {
        let version = package
            .Id()
            .and_then(|id| id.Version())
            .map_err(|e| os_error(&e, "Package.Id.Version"))?;
        let version = [version.Major, version.Minor, version.Build, version.Revision];
        if best.is_none_or(|b| version > b) {
            best = Some(version);
        }
    }
    Ok(best.map(|[a, b, c, d]| format!("{a}.{b}.{c}.{d}")))
}

/// Registers the package at `msix_path` (an absolute path) for the current user, with its content
/// at the absolute directory `external_location` (a sparse package's ExternalLocation), and waits
/// for the deployment until `timeout`.
pub(crate) fn add(
    msix_path: &str,
    external_location: &str,
    force_app_shutdown: bool,
    force_update_from_any_version: bool,
    timeout: Duration,
) -> Result<()> {
    let deadline = Instant::now() + timeout;
    let _apartment = ScopedApartment::multithreaded()?;
    let manager = package_manager()?;
    // Uri accepts a plain DOS path and makes it a file URI itself (spaces escaped, `#` kept as
    // part of the path), so no hand-built file:/// form is needed
    let uri = |path: &str, what: &str| Uri::CreateUri(&HSTRING::from(path)).map_err(|e| os_error(&e, what));
    let package_uri = uri(msix_path, "Uri(msix_path)")?;
    let external_uri = uri(external_location, "Uri(external_location)")?;
    let options = AddPackageOptions::new().map_err(|e| os_error(&e, "AddPackageOptions"))?;
    let configure = || -> windows_core::Result<()> {
        options.SetExternalLocationUri(&external_uri)?;
        options.SetForceAppShutdown(force_app_shutdown)?;
        options.SetForceUpdateFromAnyVersion(force_update_from_any_version)
    };
    configure().map_err(|e| os_error(&e, "AddPackageOptions"))?;
    let operation = manager
        .AddPackageByUriAsync(&package_uri, &options)
        .map_err(|e| os_error(&e, "PackageManager.AddPackageByUriAsync"))?;
    // the file name only: the full path names the user's profile folder, and this text reaches
    // the host's error reports
    let file_name = std::path::Path::new(msix_path)
        .file_name()
        .map_or_else(|| msix_path.into(), |n| n.to_string_lossy());
    wait(&operation, deadline, &format!("Registering {file_name}"))
}

/// Removes every package of the current user named `name`, waiting for each removal until the one
/// shared `timeout`. Returns how many were removed: 0 when there were none, which is not an error.
pub(crate) fn remove(name: &str, timeout: Duration) -> Result<u32> {
    let deadline = Instant::now() + timeout;
    let _apartment = ScopedApartment::multithreaded()?;
    let manager = package_manager()?;
    let mut removed = 0;
    for package in find_packages(name)? {
        let full_name = package
            .Id()
            .and_then(|id| id.FullName())
            .map_err(|e| os_error(&e, "Package.Id.FullName"))?;
        let operation = manager
            .RemovePackageAsync(&full_name)
            .map_err(|e| os_error(&e, "PackageManager.RemovePackageAsync"))?;
        wait(&operation, deadline, &format!("Removing {full_name}"))?;
        removed += 1;
    }
    Ok(removed)
}

fn package_manager() -> Result<PackageManager> {
    PackageManager::new().map_err(|e| os_error(&e, "PackageManager"))
}

/// The current user's main packages named `name`. The empty user SID is "the current user" and,
/// unlike any other SID, needs no elevation; a sparse package is a main package. The identity
/// name is compared case-insensitively, as the deployment stack compares it.
fn find_packages(name: &str) -> Result<Vec<windows::ApplicationModel::Package>> {
    let packages = package_manager()?
        .FindPackagesByUserSecurityIdWithPackageTypes(&HSTRING::new(), PackageTypes::Main)
        .map_err(|e| os_error(&e, "PackageManager.FindPackagesByUserSecurityIdWithPackageTypes"))?;
    let mut matching = Vec::new();
    for package in packages {
        let id_name = package
            .Id()
            .and_then(|id| id.Name())
            .map_err(|e| os_error(&e, "Package.Id.Name"))?;
        if id_name
            .to_string_lossy()
            .eq_ignore_ascii_case(name)
        {
            matching.push(package);
        }
    }
    Ok(matching)
}

/// Waits for `operation` until `deadline` and turns its outcome into a result: a deployment
/// failure carries `DeploymentResult.ExtendedErrorCode` as its code and the service's
/// `ErrorText` (plus the activity id `Get-AppPackageLog -ActivityId` takes) in its message.
fn wait(operation: &DeploymentOperation, deadline: Instant, what: &str) -> Result<()> {
    let done = Arc::new(Event::new()?);
    let signal = Arc::clone(&done);
    // the handler runs on whatever thread completes the operation (it is agile), and runs at once
    // when the operation has already completed. It only sets the event, which cannot panic.
    let handler = AsyncOperationWithProgressCompletedHandler::new(move |_, _| {
        signal.set();
        Ok(())
    });
    operation
        .SetCompleted(&handler)
        .map_err(|e| os_error(&e, "IAsyncOperationWithProgress.Completed"))?;

    if !done.wait(deadline.saturating_duration_since(Instant::now()))? {
        let _ = operation.Cancel();
        // an operation that completed anyway inside the grace period is answered as it ended
        if !done.wait(CANCEL_GRACE)? || status(operation)? == AsyncStatus::Canceled {
            return Err(Error::os(
                hresult_code(ERROR_TIMEOUT.to_hresult()),
                format!(
                    "{what} did not finish in time and was cancelled (0x{:08X}).",
                    ERROR_TIMEOUT.to_hresult().0 as u32
                ),
            ));
        }
    }
    outcome(operation, what)
}

fn status(operation: &DeploymentOperation) -> Result<AsyncStatus> {
    operation
        .Status()
        .map_err(|e| os_error(&e, "IAsyncOperationWithProgress.Status"))
}

/// The result of a finished operation.
fn outcome(operation: &DeploymentOperation, what: &str) -> Result<()> {
    let status = status(operation)?;
    if status == AsyncStatus::Completed {
        return Ok(());
    }
    if status == AsyncStatus::Canceled {
        let hr = ERROR_CANCELLED.to_hresult();
        return Err(Error::os(
            hresult_code(hr),
            format!("{what} was cancelled (0x{:08X}).", hr.0 as u32),
        ));
    }

    // AsyncStatus::Error. The deployment operations still hand back their DeploymentResult on
    // failure, which carries the specific code and the service's explanation; ErrorCode alone is
    // often just the generic 0x80073CF9.
    let fallback = operation.ErrorCode().unwrap_or(E_FAIL);
    match operation.GetResults() {
        Ok(result) => {
            let code = result
                .ExtendedErrorCode()
                .ok()
                .filter(|code| code.is_err())
                .unwrap_or(fallback);
            let text = result
                .ErrorText()
                .map(|t| t.to_string())
                .unwrap_or_default();
            Err(deployment_error(code, what, &text, result.ActivityId().ok()))
        }
        Err(e) => Err(deployment_error(fallback, what, &e.message(), None)),
    }
}

/// `PRISC_E_OS` for a failed deployment: the HRESULT as the code, so the host can tell an
/// environment problem (access denied by policy, a broken deployment service) from its own bugs.
fn deployment_error(code: HRESULT, what: &str, text: &str, activity: Option<GUID>) -> Error {
    let text = text.trim();
    let mut message = format!("{what} failed (0x{:08X})", code.0 as u32);
    if !text.is_empty() {
        message.push_str(": ");
        message.push_str(text);
    }
    if let Some(activity) = activity.filter(|a| *a != GUID::zeroed()) {
        message.push_str(&format!(" (activity {activity:?})"));
    }
    Error::os(hresult_code(code), message)
}

fn hresult_code(hr: HRESULT) -> i64 {
    i64::from(hr.0)
}

/// A manual-reset event, shared by the waiter and the completion handler; closed when both have
/// let go, so a handler that fires after the waiter gave up never signals a closed handle.
struct Event(HANDLE);

// SAFETY: an event handle may be signalled, waited on and closed from any thread; the handle is
// only closed in Drop, once no clone of the Arc can still use it.
unsafe impl Send for Event {}
unsafe impl Sync for Event {}

impl Event {
    fn new() -> Result<Event> {
        // SAFETY: an unnamed manual-reset event with default security, initially unsignalled.
        unsafe { CreateEventW(None, true, false, PCWSTR::null()) }
            .map(Event)
            .map_err(|e| os_error(&e, "CreateEventW"))
    }

    fn set(&self) {
        // SAFETY: the handle is open while self is alive.
        let _ = unsafe { SetEvent(self.0) };
    }

    /// Whether the event was signalled within `timeout`. `CoWaitForMultipleHandles` rather than a
    /// plain wait: on a single-threaded apartment (a Velopack hook runs on the app's `[STAThread]`
    /// Main) it keeps servicing COM calls into that apartment while it blocks, and on the MTA it is
    /// a plain wait.
    fn wait(&self, timeout: Duration) -> Result<bool> {
        let ms = u32::try_from(timeout.as_millis()).unwrap_or(u32::MAX - 1);
        // SAFETY: the handle is open while self is alive; the slice lives for the call.
        match unsafe { CoWaitForMultipleHandles(COWAIT_DEFAULT.0 as u32, ms, &[self.0]) } {
            Ok(_) => Ok(true),
            Err(e) if e.code() == RPC_S_CALLPENDING => Ok(false),
            Err(e) => Err(os_error(&e, "CoWaitForMultipleHandles")),
        }
    }
}

impl Drop for Event {
    fn drop(&mut self) {
        // SAFETY: the handle was created by `new` and is closed exactly once, here.
        let _ = unsafe { CloseHandle(self.0) };
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_unknown_package_is_not_registered() {
        assert_eq!(registered_version("Prisc.Test.NoSuchPackage.6f1d").unwrap(), None);
    }

    #[test]
    fn removing_an_unknown_package_removes_nothing() {
        assert_eq!(remove("Prisc.Test.NoSuchPackage.6f1d", Duration::from_secs(5)).unwrap(), 0);
    }

    #[test]
    fn deployment_errors_carry_the_hresult_and_the_service_text() {
        let e = deployment_error(
            HRESULT(0x80073CF9u32 as i32),
            "Registering x.msix",
            " Deployment failed. \r\n",
            None,
        );
        assert_eq!(e.code, 0x80073CF9u32 as i32 as i64);
        assert_eq!(e.message, "Registering x.msix failed (0x80073CF9): Deployment failed.");
    }

    #[test]
    fn the_event_times_out_then_reports_a_signal() {
        let _apartment = ScopedApartment::multithreaded().unwrap();
        let event = Event::new().unwrap();
        assert!(!event
            .wait(Duration::from_millis(10))
            .unwrap());
        event.set();
        assert!(event
            .wait(Duration::from_millis(10))
            .unwrap());
    }

    /// Read-only: prints what the current user has registered under the shell extension's names.
    /// `cargo test -p prisc_interop -- --ignored --nocapture print_the_shell_extension_registrations`
    #[test]
    #[ignore = "reads this machine's package registrations; run by hand"]
    fn print_the_shell_extension_registrations() {
        for name in ["Prisc.ShellExtension", "Clowd.ShellExtension"] {
            let started = Instant::now();
            let version = registered_version(name);
            println!("{name}: {version:?} ({:?})", started.elapsed());
        }
    }
}
