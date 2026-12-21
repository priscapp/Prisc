//! The OS halves of the exports. Every `#[cfg]` that gates an item lives here or below, never
//! under `src/ffi/` (csbindgen parses `src/ffi` and never evaluates cfg). A platform without the
//! concept is handled by the `#[cfg(not(...))]` block inside the export body, so there is no
//! "unsupported" tree here; `linux` holds only the exports that do something there.

#[cfg(target_os = "linux")]
pub(crate) mod linux;
#[cfg(target_os = "macos")]
pub(crate) mod macos;
#[cfg(windows)]
pub(crate) mod windows;
