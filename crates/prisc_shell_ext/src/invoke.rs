//! Pure logic for the shell extension: locating Prisc.Ui.exe relative to the DLL,
//! splitting a selection across command lines and building each one, and deciding
//! what the menu shows. Kept free of Win32 calls so the functions can be
//! unit-tested on any platform.

use std::path::{Path, PathBuf};

// CommandLineToArgvW quoting, shared with Prisc.Ui's own unpackaged relaunch
use prisc_platform::launch::push_quoted;

pub const EXE_NAME: &str = "Prisc.Ui.exe";

/// The app's explicit CLI command for uploads (`Prisc.Ui.exe upload "path" ...`).
/// Bare paths still work over there as a legacy fallback, but every launch from
/// here names its command so the surface can grow more commands and options.
pub const UPLOAD_COMMAND: &str = "upload";

/// The app's CLI command that opens images in the editor (`Prisc.Ui.exe edit "path" ...`).
pub const EDIT_COMMAND: &str = "edit";

/// What the editors open, in the order the manifest's Open With associations list them:
/// images go to the image editor and videos, GIF included, to the video editor; the app picks
/// by extension. "Edit with Prisc" is offered only when every selected item is one of these.
pub const EDITABLE_EXTENSIONS: &[&str] = &[
    "png", "jpg", "jpeg", "webp", "bmp", "mp4", "m4v", "mov", "webm", "mkv", "avi", "gif",
];

/// Whether a file path names something the editors open, by its extension (any case).
pub fn is_editable(path: &str) -> bool {
    let name = path
        .rsplit(['\\', '/'])
        .next()
        .unwrap_or(path);
    match name.rsplit_once('.') {
        Some((stem, extension)) if !stem.is_empty() => EDITABLE_EXTENSIONS
            .iter()
            .any(|known| known.eq_ignore_ascii_case(extension)),
        _ => false,
    }
}

/// Whether an entry is turned on, from its `REG_DWORD` toggle under
/// `HKCU\Software\Prisc\ShellExt`: zero turns it off, any other value on, and a
/// missing (or unreadable) value means the entry's default.
pub fn is_shown(stored: Option<u32>, shown_by_default: bool) -> bool {
    stored.map_or(shown_by_default, |value| value != 0)
}

/// One thing the menu can do with the selection.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Entry {
    Upload,
    Edit,
}

/// How the one registered command presents itself.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Layout {
    /// Both entries are off: no menu item at all.
    Hidden,
    /// One entry is on: it is the menu item itself, at the top level.
    Single(Entry),
    /// Both are on: a "Prisc" submenu holding them.
    Flyout,
}

/// The layout for the two toggles. Only the toggles decide it, not the selection:
/// Explorer asks whether a command has subcommands (IExplorerCommand::GetFlags) without
/// passing the selection. So with both on, a selection Edit does not apply to gets the
/// submenu with Upload alone in it.
pub fn layout(upload: bool, edit: bool) -> Layout {
    match (upload, edit) {
        (false, false) => Layout::Hidden,
        (true, false) => Layout::Single(Entry::Upload),
        (false, true) => Layout::Single(Entry::Edit),
        (true, true) => Layout::Flyout,
    }
}

/// CreateProcessW rejects a command line of 32,767 UTF-16 units or more, so a big
/// enough selection has to be spread over several launches. Leave headroom below
/// the hard cap rather than sitting on it.
const COMMAND_LINE_BUDGET: usize = 32_000;

/// Locate Prisc.Ui.exe relative to the shell extension DLL. The installed layout
/// places the DLL at the Velopack root with the app under `current\`; the plain
/// sibling probe covers dev trees where everything sits in one directory.
pub fn resolve_exe(dll_path: &Path, exists: &dyn Fn(&Path) -> bool) -> Option<PathBuf> {
    let dir = dll_path.parent()?;
    let installed = dir.join("current").join(EXE_NAME);
    if exists(&installed) {
        return Some(installed);
    }
    let sibling = dir.join(EXE_NAME);
    if exists(&sibling) {
        return Some(sibling);
    }
    None
}

/// Split the selection into groups that each fit in one command line, preserving
/// order. The app coalesces the resulting launches back into a single batch, so the
/// only visible effect is that a huge selection still works. A path so long that it
/// cannot fit on a command line of its own is dropped — nothing can carry it.
pub fn chunk_paths(exe: &str, command: &str, paths: &[String]) -> Vec<Vec<String>> {
    let base = quoted_len_utf16(exe) + 1 + quoted_len_utf16(command);
    let mut chunks = Vec::new();
    let mut current: Vec<String> = Vec::new();
    let mut used = base;

    for path in paths {
        let cost = 1 + quoted_len_utf16(path); // separating space + the quoted path
        if base + cost > COMMAND_LINE_BUDGET {
            continue;
        }
        if used + cost > COMMAND_LINE_BUDGET {
            chunks.push(std::mem::take(&mut current));
            used = base;
        }
        used += cost;
        current.push(path.clone());
    }

    if !current.is_empty() {
        chunks.push(current);
    }
    chunks
}

/// Length in UTF-16 units of what `build_command_line` would emit for one argument,
/// measured by running the same quoting so the two can never disagree.
fn quoted_len_utf16(arg: &str) -> usize {
    let mut quoted = String::new();
    push_quoted(arg, &mut quoted);
    quoted.encode_utf16().count()
}

/// The full CreateProcessW command line a launch of `build_arguments` makes (Explorer's, or
/// `prisc_platform::launch::direct`'s): the quoted exe, a space, then the arguments. Only the
/// tests build it, to hold `chunk_paths` to the budget.
#[cfg(test)]
pub fn build_command_line(exe: &str, command: &str, args: &[String]) -> String {
    let mut line = String::new();
    push_quoted(exe, &mut line);
    line.push(' ');
    line.push_str(&build_arguments(command, args));
    line
}

/// The command line without its exe: what ShellExecute takes as the parameters
/// string. Quoted exactly like `build_command_line`, so the app's CommandLineToArgvW
/// sees the same arguments whichever way it was started.
pub fn build_arguments(command: &str, args: &[String]) -> String {
    let mut line = String::new();
    push_quoted(command, &mut line);
    for arg in args {
        line.push(' ');
        push_quoted(arg, &mut line);
    }
    line
}

#[cfg(test)]
mod tests {
    use super::*;

    fn args(list: &[&str]) -> Vec<String> {
        list.iter().map(|s| s.to_string()).collect()
    }

    #[test]
    fn names_the_upload_command_first() {
        let line = build_command_line(r"C:\app\Prisc.Ui.exe", UPLOAD_COMMAND, &args(&[r"C:\files\a.txt"]));
        assert_eq!(line, r#""C:\app\Prisc.Ui.exe" "upload" "C:\files\a.txt""#);
    }

    #[test]
    fn names_the_edit_command_first() {
        let line = build_command_line(r"C:\app\Prisc.Ui.exe", EDIT_COMMAND, &args(&[r"C:\files\a.png", r"C:\files\b.jpg"]));
        assert_eq!(line, r#""C:\app\Prisc.Ui.exe" "edit" "C:\files\a.png" "C:\files\b.jpg""#);
        assert_eq!(
            build_arguments(EDIT_COMMAND, &args(&[r"C:\files\a.png"])),
            r#""edit" "C:\files\a.png""#
        );
    }

    #[test]
    fn quotes_paths_with_spaces() {
        let line = build_command_line(
            r"C:\my apps\Prisc.Ui.exe",
            UPLOAD_COMMAND,
            &args(&[r"C:\my files\a b.txt", r"C:\other\c.png"]),
        );
        assert_eq!(line, r#""C:\my apps\Prisc.Ui.exe" "upload" "C:\my files\a b.txt" "C:\other\c.png""#);
    }

    #[test]
    fn doubles_trailing_backslashes() {
        let line = build_command_line("exe", UPLOAD_COMMAND, &args(&[r"C:\dir\"]));
        assert_eq!(line, r#""exe" "upload" "C:\dir\\""#);
        let line = build_command_line("exe", UPLOAD_COMMAND, &args(&[r"C:\dir\\"]));
        assert_eq!(line, r#""exe" "upload" "C:\dir\\\\""#);
    }

    #[test]
    fn escapes_embedded_quotes() {
        let line = build_command_line("exe", UPLOAD_COMMAND, &args(&[r#"he"llo"#]));
        assert_eq!(line, r#""exe" "upload" "he\"llo""#);
    }

    #[test]
    fn escapes_backslashes_before_quotes() {
        // one backslash + quote -> 2n+1 = 3 backslashes + quote
        let line = build_command_line("exe", UPLOAD_COMMAND, &args(&[r#"a\"b"#]));
        assert_eq!(line, r#""exe" "upload" "a\\\"b""#);
        // two backslashes + quote -> 5 backslashes + quote
        let line = build_command_line("exe", UPLOAD_COMMAND, &args(&[r#"a\\"b"#]));
        assert_eq!(line, r#""exe" "upload" "a\\\\\"b""#);
    }

    #[test]
    fn quotes_empty_argument() {
        let line = build_command_line("exe", UPLOAD_COMMAND, &args(&[""]));
        assert_eq!(line, r#""exe" "upload" """#);
    }

    const EXE: &str = r"C:\Program Files\Prisc\current\Prisc.Ui.exe";

    fn path_of_len(len: usize) -> String {
        format!(r"C:\{}", "a".repeat(len - 3))
    }

    fn command_line_len(chunk: &[String]) -> usize {
        build_command_line(EXE, UPLOAD_COMMAND, chunk)
            .encode_utf16()
            .count()
    }

    #[test]
    fn keeps_a_small_selection_in_one_chunk() {
        let paths = args(&[r"C:\files\a.txt", r"C:\files\b.txt", r"C:\files\c.txt"]);
        let chunks = chunk_paths(EXE, UPLOAD_COMMAND, &paths);
        assert_eq!(chunks, vec![paths]);
    }

    #[test]
    fn returns_no_chunks_for_an_empty_selection() {
        assert!(chunk_paths(EXE, UPLOAD_COMMAND, &[]).is_empty());
    }

    #[test]
    fn splits_a_large_selection_within_budget_and_in_order() {
        let paths: Vec<String> = (0..100)
            .map(|i| format!(r"C:\files\{i:0>995}.txt"))
            .collect();
        let chunks = chunk_paths(EXE, UPLOAD_COMMAND, &paths);

        assert!(chunks.len() > 1, "a 100 KB selection must span several command lines");
        for chunk in &chunks {
            assert!(!chunk.is_empty());
            assert!(command_line_len(chunk) <= COMMAND_LINE_BUDGET);
        }
        let flattened: Vec<String> = chunks.into_iter().flatten().collect();
        assert_eq!(flattened, paths);
    }

    #[test]
    fn packs_each_chunk_up_to_the_budget() {
        // one more path would not fit, so every chunk but the last must be full
        let paths: Vec<String> = (0..20).map(|_| path_of_len(4000)).collect();
        let chunks = chunk_paths(EXE, UPLOAD_COMMAND, &paths);
        let per_path = 1 + quoted_len_utf16(&paths[0]);

        assert!(chunks.len() > 1);
        for chunk in &chunks[..chunks.len() - 1] {
            assert!(command_line_len(chunk) + per_path > COMMAND_LINE_BUDGET);
        }
    }

    #[test]
    fn skips_a_path_that_cannot_fit_on_its_own() {
        let huge = path_of_len(COMMAND_LINE_BUDGET);
        let paths = args(&[r"C:\files\a.txt", huge.as_str(), r"C:\files\b.txt"]);
        let chunks = chunk_paths(EXE, UPLOAD_COMMAND, &paths);
        assert_eq!(chunks, vec![args(&[r"C:\files\a.txt", r"C:\files\b.txt"])]);
    }

    #[test]
    fn budgets_for_the_command_word() {
        // a path that only just fits beside "edit" must still fit, and the chunk's line stays in budget
        let base = quoted_len_utf16(EXE) + 1 + quoted_len_utf16(EDIT_COMMAND);
        let tight = path_of_len(COMMAND_LINE_BUDGET - base - 3);
        let chunks = chunk_paths(EXE, EDIT_COMMAND, std::slice::from_ref(&tight));
        assert_eq!(chunks, vec![vec![tight.clone()]]);
        assert_eq!(
            build_command_line(EXE, EDIT_COMMAND, &chunks[0])
                .encode_utf16()
                .count(),
            COMMAND_LINE_BUDGET
        );
        // a longer command word leaves less room, so the same path no longer fits
        assert!(chunk_paths(EXE, "edit-longer", &[tight]).is_empty());
    }

    #[test]
    fn a_stored_toggle_overrides_the_default() {
        assert!(!is_shown(Some(0), true));
        assert!(is_shown(Some(1), false));
        assert!(is_shown(Some(0xFFFF_FFFF), false));
    }

    #[test]
    fn a_missing_toggle_means_the_default() {
        assert!(is_shown(None, true));
        assert!(!is_shown(None, false));
    }

    #[test]
    fn one_toggle_on_is_a_top_level_entry_and_both_a_flyout() {
        assert_eq!(layout(false, false), Layout::Hidden);
        assert_eq!(layout(true, false), Layout::Single(Entry::Upload));
        assert_eq!(layout(false, true), Layout::Single(Entry::Edit));
        assert_eq!(layout(true, true), Layout::Flyout);
    }

    #[test]
    fn editable_files_are_matched_by_extension_in_any_case() {
        assert!(is_editable(r"C:\shots\a.png"));
        assert!(is_editable(r"C:\shots\clip.final.MP4"));
        assert!(is_editable(r"\\server\share\anim.Gif"));
        assert!(is_editable("relative/photo.jpeg"));
        assert!(!is_editable(r"C:\docs\notes.txt"));
        assert!(!is_editable(r"C:\docs\archive.png.zip"));
        assert!(!is_editable(r"C:\shots\png"));
        assert!(!is_editable(r"C:\shots\.png"));
        assert!(!is_editable(r"C:\folder.png\readme"));
        assert!(!is_editable(""));
    }

    #[test]
    fn measures_lengths_in_utf16_units() {
        // a surrogate pair is one char but two command-line units
        assert_eq!(quoted_len_utf16("\u{1D11E}"), 4);
    }

    #[test]
    fn resolves_installed_layout_first() {
        // installed layout: DLL at the Velopack root, exe under current\
        let dll = Path::new("root").join("PriscShellExt.dll");
        let installed = Path::new("root")
            .join("current")
            .join(EXE_NAME);
        let resolved = resolve_exe(&dll, &|p| p == installed);
        assert_eq!(resolved, Some(installed));
    }

    #[test]
    fn falls_back_to_sibling_exe() {
        let dll = Path::new("root").join("prisc_shell_ext.dll");
        let sibling = Path::new("root").join(EXE_NAME);
        let resolved = resolve_exe(&dll, &|p| p == sibling);
        assert_eq!(resolved, Some(sibling));
    }

    #[test]
    fn prefers_installed_over_sibling() {
        let dll = Path::new("root").join("PriscShellExt.dll");
        let installed = Path::new("root")
            .join("current")
            .join(EXE_NAME);
        let resolved = resolve_exe(&dll, &|_| true);
        assert_eq!(resolved, Some(installed));
    }

    #[test]
    fn resolves_to_none_when_exe_missing() {
        let dll = Path::new("root").join("PriscShellExt.dll");
        assert_eq!(resolve_exe(&dll, &|_| false), None);
    }
}
