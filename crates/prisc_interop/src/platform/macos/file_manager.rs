//! macOS half of `prisc_file_manager_reveal`.

use std::path::Path;
use std::process::{Command, Stdio};

use crate::error::{Error, Result};

/// Selects `path` in Finder through `open -R`, and waits for `open` to hand the request over.
pub(crate) fn reveal(path: &Path) -> Result<()> {
    let status = Command::new("/usr/bin/open")
        .arg("-R")
        .arg(path)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status()
        .map_err(|e| Error::os(i64::from(e.raw_os_error().unwrap_or(0)), format!("open could not be started: {e}")))?;
    if status.success() {
        Ok(())
    } else {
        Err(Error::os(
            i64::from(status.code().unwrap_or(0)),
            format!("open -R failed: {status}"),
        ))
    }
}
