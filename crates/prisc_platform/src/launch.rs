//! Starting a process without this process's MSIX package identity.
//!
//! On the Windows 11 builds this was measured on, a process that a packaged process creates from
//! inside the package's external location (the whole Prisc install root, so Prisc.Ui.exe
//! included) gets that package's identity too, and neither the desktop-app breakaway policy nor
//! which exe the manifest declares changes that (both were tried and shipped, priscapp/Prisc#83).
//! A packaged Prisc.Ui.exe gets the package's AUMID and logo on the taskbar: a blank button.
//! Two processes carry the identity: the shell extension's dllhost.exe surrogate, and Prisc.Ui
//! itself when the sparse package's file association (Open With) started it.
//!
//! What does work is having an unpackaged process do the launching: the desktop's shell view
//! lives in explorer.exe, and its automation object's `IShellDispatch2::ShellExecute` runs the
//! CreateProcess over there, so the app comes up exactly as it does from a shortcut. Raymond Chen
//! documents the walk from `IShellWindows` to that object (oldnewthing, 2013-11-18).
//!
//! - [`via_explorer`]: that launch. Reaching Explorer and asking it are separate failures
//!   ([`LaunchError`]): only the first proves nothing was launched.
//! - [`direct`]: `CreateProcessW` with the breakaway policy, for when Explorer cannot be reached.
//!   It does not shed the identity for an exe inside the external location (see above).
//! - [`push_quoted`], [`join_args`]: the CommandLineToArgvW quoting both take their arguments in.
//!
//! Every function exists on every OS; off Windows the launches answer
//! [`io::ErrorKind::Unsupported`] (there is no package identity to shed) and the quoting is plain
//! string work.

use std::fmt;
use std::io;
use std::path::Path;

/// Why [`via_explorer`] did not launch.
#[derive(Debug)]
pub enum LaunchError {
    /// There is no desktop shell view to talk to (Explorer not running or restarting, running as
    /// another user, or not Windows). Nothing was launched, so the caller may launch another way.
    Unreachable(io::Error),
    /// Explorer was asked and reported a failure. The error may have come back after Explorer
    /// already created the process, so launching again could start it twice.
    Execute(io::Error),
}

impl LaunchError {
    /// The underlying error, whichever stage failed.
    pub fn error(&self) -> &io::Error {
        match self {
            LaunchError::Unreachable(e) | LaunchError::Execute(e) => e,
        }
    }
}

impl fmt::Display for LaunchError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            LaunchError::Unreachable(e) => write!(f, "Explorer could not be reached: {e}"),
            LaunchError::Execute(e) => write!(f, "Explorer failed to launch: {e}"),
        }
    }
}

impl std::error::Error for LaunchError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        Some(self.error())
    }
}

/// Asks explorer.exe to run `exe` with `arguments` (the command-line tail, already quoted, see
/// [`join_args`]) from `cwd`, so the new process has Explorer's (absent) package identity rather
/// than ours. Returns as soon as Explorer has accepted the request; there is no handle to the
/// child. COM must be initialised on the calling thread (either apartment). OS errors carry the
/// HRESULT as their raw code.
pub fn via_explorer(exe: &Path, arguments: &str, cwd: &Path) -> Result<(), LaunchError> {
    imp::via_explorer(exe, arguments, cwd)
}

/// Creates `exe` directly, detached, with the command line `"<exe>" <arguments>` from `cwd`,
/// under `PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY = BREAKAWAY_ENABLE_PROCESS_TREE` (the
/// documented way to shed the identity, which in practice only holds for exes outside the
/// package's external location), then hands the child the foreground right (best-effort).
/// Returns the child's process id. OS errors carry the Win32 or HRESULT code as their raw code.
pub fn direct(exe: &Path, arguments: &str, cwd: &Path) -> io::Result<u32> {
    imp::direct(exe, arguments, cwd)
}

/// Appends `arg` to `line` quoted so that CommandLineToArgvW (and the CRT, and .NET) reproduce
/// it exactly: always in quotes; inside them a backslash run is literal unless it precedes a
/// quote, where 2n backslashes give n and a delimiting quote and 2n+1 give n and a literal quote.
pub fn push_quoted(arg: &str, line: &mut String) {
    line.push('"');
    let mut backslashes = 0;
    for ch in arg.chars() {
        match ch {
            '\\' => backslashes += 1,
            '"' => {
                line.extend(std::iter::repeat_n('\\', backslashes * 2 + 1));
                line.push('"');
                backslashes = 0;
            }
            _ => {
                line.extend(std::iter::repeat_n('\\', backslashes));
                line.push(ch);
                backslashes = 0;
            }
        }
    }
    // double a trailing backslash run so it cannot escape the closing quote
    line.extend(std::iter::repeat_n('\\', backslashes * 2));
    line.push('"');
}

/// `args` quoted with [`push_quoted`] and joined by single spaces: a command-line tail.
pub fn join_args<S: AsRef<str>>(args: &[S]) -> String {
    let mut line = String::new();
    for (i, arg) in args.iter().enumerate() {
        if i > 0 {
            line.push(' ');
        }
        push_quoted(arg.as_ref(), &mut line);
    }
    line
}

#[cfg(windows)]
mod imp {
    use std::ffi::c_void;
    use std::io;
    use std::path::Path;

    use windows::core::{Interface, BSTR, PCWSTR, PWSTR};
    use windows::Win32::Foundation::CloseHandle;
    use windows::Win32::System::Com::{CoCreateInstance, IDispatch, IServiceProvider, CLSCTX_LOCAL_SERVER};
    use windows::Win32::System::Threading::{
        CreateProcessW, DeleteProcThreadAttributeList, InitializeProcThreadAttributeList, UpdateProcThreadAttribute, DETACHED_PROCESS,
        EXTENDED_STARTUPINFO_PRESENT, LPPROC_THREAD_ATTRIBUTE_LIST, PROCESS_INFORMATION, PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY,
        STARTUPINFOEXW, STARTUPINFOW,
    };
    use windows::Win32::System::Variant::VARIANT;
    use windows::Win32::System::WindowsProgramming::PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_ENABLE_PROCESS_TREE;
    use windows::Win32::UI::Shell::{
        IShellBrowser, IShellDispatch2, IShellFolderViewDual, IShellView, IShellWindows, SID_STopLevelBrowser, ShellWindows,
        SVGIO_BACKGROUND, SWC_DESKTOP, SWFO_NEEDDISPATCH,
    };

    use super::LaunchError;

    // CSIDL_DESKTOP: the location FindWindowSW matches the desktop window against
    const CSIDL_DESKTOP: i32 = 0;

    fn os_error(e: windows::core::Error) -> io::Error {
        io::Error::from_raw_os_error(e.code().0)
    }

    fn to_wide(s: &str) -> Vec<u16> {
        s.encode_utf16()
            .chain(std::iter::once(0))
            .collect()
    }

    pub(super) fn via_explorer(exe: &Path, arguments: &str, cwd: &Path) -> Result<(), LaunchError> {
        let shell = desktop_shell().map_err(|e| LaunchError::Unreachable(os_error(e)))?;
        unsafe {
            shell.ShellExecute(
                &BSTR::from(exe.to_string_lossy().as_ref()),
                &VARIANT::from(arguments),
                &VARIANT::from(cwd.to_string_lossy().as_ref()),
                &VARIANT::from("open"),
                // SW_SHOWNORMAL
                &VARIANT::from(1i32),
            )
        }
        .map_err(|e| LaunchError::Execute(os_error(e)))
    }

    /// The desktop's `IShellDispatch2`, i.e. a proxy to an object inside explorer.exe.
    fn desktop_shell() -> windows::core::Result<IShellDispatch2> {
        unsafe {
            let shell_windows: IShellWindows = CoCreateInstance(&ShellWindows, None, CLSCTX_LOCAL_SERVER)?;
            let mut hwnd = 0i32;
            let desktop: IDispatch = shell_windows.FindWindowSW(
                &VARIANT::from(CSIDL_DESKTOP),
                &VARIANT::default(),
                SWC_DESKTOP,
                &mut hwnd,
                SWFO_NEEDDISPATCH,
            )?;
            let provider: IServiceProvider = desktop.cast()?;
            let browser: IShellBrowser = provider.QueryService(&SID_STopLevelBrowser)?;
            let view: IShellView = browser.QueryActiveShellView()?;
            let folder_view: IDispatch = view.GetItemObject(SVGIO_BACKGROUND)?;
            let folder_view: IShellFolderViewDual = folder_view.cast()?;
            folder_view.Application()?.cast()
        }
    }

    pub(super) fn direct(exe: &Path, arguments: &str, cwd: &Path) -> io::Result<u32> {
        let exe_text = exe.to_string_lossy();
        let exe_wide = to_wide(&exe_text);
        let cwd_wide = to_wide(&cwd.to_string_lossy());
        let mut line = String::new();
        super::push_quoted(&exe_text, &mut line);
        if !arguments.is_empty() {
            line.push(' ');
            line.push_str(arguments);
        }
        // CreateProcessW may scribble on the command line buffer, hence PWSTR/mut
        let mut cmd_wide = to_wide(&line);
        unsafe {
            let attributes = DesktopAppBreakaway::new().map_err(os_error)?;
            let startup = STARTUPINFOEXW {
                StartupInfo: STARTUPINFOW {
                    cb: std::mem::size_of::<STARTUPINFOEXW>() as u32,
                    ..Default::default()
                },
                lpAttributeList: attributes.list(),
            };
            let mut process = PROCESS_INFORMATION::default();
            CreateProcessW(
                PCWSTR(exe_wide.as_ptr()),
                Some(PWSTR(cmd_wide.as_mut_ptr())),
                None,
                None,
                false,
                DETACHED_PROCESS | EXTENDED_STARTUPINFO_PRESENT,
                None,
                PCWSTR(cwd_wide.as_ptr()),
                &startup.StartupInfo,
                &mut process,
            )
            .map_err(os_error)?;
            // hand the child our foreground rights so its window (or the one a running instance
            // raises for it) can come to the front; only works while we may set it ourselves
            let _ = crate::foreground::grant(Some(process.dwProcessId));
            let _ = CloseHandle(process.hProcess);
            let _ = CloseHandle(process.hThread);
            Ok(process.dwProcessId)
        }
    }

    /// A one-entry PROC_THREAD_ATTRIBUTE_LIST carrying PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY =
    /// BREAKAWAY_ENABLE_PROCESS_TREE. Owns the list's buffer and the policy value for as long as
    /// CreateProcessW may read them.
    struct DesktopAppBreakaway {
        buffer: Vec<u8>,
        // boxed so its address is stable: UpdateProcThreadAttribute stores the pointer, not the value
        policy: Box<u32>,
    }

    impl DesktopAppBreakaway {
        unsafe fn new() -> windows::core::Result<Self> {
            // first call only reports the buffer size (and fails with ERROR_INSUFFICIENT_BUFFER)
            let mut size = 0usize;
            let _ = InitializeProcThreadAttributeList(None, 1, None, &mut size);
            let mut buffer = vec![0u8; size];
            let list = LPPROC_THREAD_ATTRIBUTE_LIST(buffer.as_mut_ptr() as *mut c_void);
            InitializeProcThreadAttributeList(Some(list), 1, None, &mut size)?;
            let policy = Box::new(PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_ENABLE_PROCESS_TREE);
            let this = Self {
                buffer,
                policy,
            };
            // on failure Drop still deletes the initialized list
            UpdateProcThreadAttribute(
                this.list(),
                0,
                PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY as usize,
                Some(&*this.policy as *const u32 as *const c_void),
                std::mem::size_of::<u32>(),
                None,
                None,
            )?;
            Ok(this)
        }

        fn list(&self) -> LPPROC_THREAD_ATTRIBUTE_LIST {
            LPPROC_THREAD_ATTRIBUTE_LIST(self.buffer.as_ptr() as *mut c_void)
        }
    }

    impl Drop for DesktopAppBreakaway {
        fn drop(&mut self) {
            unsafe { DeleteProcThreadAttributeList(self.list()) };
        }
    }
}

#[cfg(not(windows))]
mod imp {
    use std::io;
    use std::path::Path;

    use super::LaunchError;

    fn unsupported() -> io::Error {
        io::Error::new(io::ErrorKind::Unsupported, "package identity exists only on Windows")
    }

    pub(super) fn via_explorer(_exe: &Path, _arguments: &str, _cwd: &Path) -> Result<(), LaunchError> {
        Err(LaunchError::Unreachable(unsupported()))
    }

    pub(super) fn direct(_exe: &Path, _arguments: &str, _cwd: &Path) -> io::Result<u32> {
        Err(unsupported())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn quoted(arg: &str) -> String {
        let mut line = String::new();
        push_quoted(arg, &mut line);
        line
    }

    #[test]
    fn quotes_every_argument() {
        assert_eq!(quoted("edit"), r#""edit""#);
        assert_eq!(quoted(r"C:\my files\a b.png"), r#""C:\my files\a b.png""#);
        assert_eq!(quoted(""), r#""""#);
    }

    #[test]
    fn escapes_quotes_and_the_backslashes_before_them() {
        assert_eq!(quoted(r#"he"llo"#), r#""he\"llo""#);
        assert_eq!(quoted(r#"a\"b"#), r#""a\\\"b""#);
        assert_eq!(quoted(r#"a\\"b"#), r#""a\\\\\"b""#);
    }

    #[test]
    fn doubles_a_trailing_backslash_run() {
        assert_eq!(quoted(r"C:\dir\"), r#""C:\dir\\""#);
        assert_eq!(quoted(r"C:\dir\\"), r#""C:\dir\\\\""#);
    }

    #[test]
    fn joins_with_single_spaces() {
        assert_eq!(join_args(&["edit", r"C:\a.png"]), r#""edit" "C:\a.png""#);
        assert_eq!(join_args::<&str>(&[]), "");
    }

    #[test]
    fn launches_are_unsupported_off_windows() {
        if cfg!(windows) {
            return;
        }
        let here = Path::new(".");
        assert_eq!(
            via_explorer(here, "", here)
                .unwrap_err()
                .error()
                .kind(),
            io::ErrorKind::Unsupported
        );
        assert_eq!(direct(here, "", here).unwrap_err().kind(), io::ErrorKind::Unsupported);
    }

    // CommandLineToArgvW is the parser Prisc.Ui (and every CRT) applies, so round-trip through it
    #[cfg(windows)]
    #[test]
    fn command_line_to_argv_reproduces_the_arguments() {
        use windows::core::PCWSTR;
        use windows::Win32::Foundation::{LocalFree, HLOCAL};
        use windows::Win32::UI::Shell::CommandLineToArgvW;

        let args = [
            "edit",
            r"C:\my files\a b.png",
            r#"he"llo"#,
            r#"a\\"b"#,
            r"C:\dir\",
            "",
            "\u{1D11E} x",
        ];
        // a leading exe token, since CommandLineToArgvW parses the first token by other rules
        let line = format!("exe {}", join_args(&args));
        let wide: Vec<u16> = line
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        let mut count = 0;
        let parsed: Vec<String> = unsafe {
            let argv = CommandLineToArgvW(PCWSTR(wide.as_ptr()), &mut count);
            assert!(!argv.is_null());
            let list = (0..count as usize)
                .map(|i| (*argv.add(i)).to_string().unwrap())
                .collect();
            let _ = LocalFree(Some(HLOCAL(argv as *mut _)));
            list
        };
        assert_eq!(parsed[1..], args);
    }
}
