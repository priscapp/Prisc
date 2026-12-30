//! Linux half of `prisc_file_manager_reveal`.

use std::fmt::Write;
use std::os::unix::ffi::OsStrExt;
use std::path::Path;
use std::process::{Command, Stdio};

use crate::error::{Error, Result};

/// Selects `path` through the file manager's D-Bus interface, or opens its folder when no file
/// manager answers.
pub(crate) fn reveal(path: &Path) -> Result<()> {
    if show_items(path) {
        return Ok(());
    }
    // `/` has no parent and is its own folder
    let folder = path.parent().unwrap_or(path);
    // Not waited for: some openers stay up as long as the window they opened.
    Command::new("xdg-open")
        .arg(folder)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
        .map(drop)
        .map_err(|e| {
            Error::os(
                i64::from(e.raw_os_error().unwrap_or(0)),
                format!("xdg-open could not be started: {e}"),
            )
        })
}

/// `org.freedesktop.FileManager1.ShowItems`, through `dbus-send` rather than a D-Bus crate for the
/// sake of one call. False when it is not installed or no file manager replied.
fn show_items(path: &Path) -> bool {
    Command::new("dbus-send")
        .args([
            "--session",
            "--print-reply",
            "--reply-timeout=5000",
            "--dest=org.freedesktop.FileManager1",
            "/org/freedesktop/FileManager1",
            "org.freedesktop.FileManager1.ShowItems",
        ])
        .arg(format!("array:string:{}", file_uri(path)))
        .arg("string:")
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status()
        .is_ok_and(|status| status.success())
}

/// The `file://` URI of an absolute path. Everything but the unreserved characters and `/` is
/// escaped, which takes in the comma `dbus-send` splits an array at.
fn file_uri(path: &Path) -> String {
    let mut uri = String::from("file://");
    for &byte in path.as_os_str().as_bytes() {
        if byte.is_ascii_alphanumeric() || b"/-._~".contains(&byte) {
            uri.push(char::from(byte));
        } else {
            let _ = write!(uri, "%{byte:02X}");
        }
    }
    uri
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn uris_escape_what_a_path_may_hold() {
        assert_eq!(file_uri(Path::new("/home/a/clip-1_2.mp4")), "file:///home/a/clip-1_2.mp4");
        assert_eq!(file_uri(Path::new("/v/a, b%é#?.mp4")), "file:///v/a%2C%20b%25%C3%A9%23%3F.mp4");
    }
}
