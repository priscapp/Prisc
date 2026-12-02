// Win11 "Upload with Prisc" / "Edit with Prisc" modern context-menu command: an IExplorerCommand
// COM server registered through a sparse MSIX package (see crates/prisc_shell_ext/msix). The
// DLL is loaded into dllhost.exe, so it does the absolute minimum — resolve
// Prisc.Ui.exe relative to its own location and spawn it (through Explorer, see
// prisc_platform::launch) with the selected paths.
// No logging, telemetry, or network in here.

// invoke's callers are all behind cfg(windows); elsewhere the module only exists
// so its unit tests still build and run on any platform
#![cfg_attr(not(windows), allow(dead_code))]

mod invoke;

#[cfg(windows)]
mod com_server;
