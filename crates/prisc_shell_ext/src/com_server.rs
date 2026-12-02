//! COM plumbing for the IExplorerCommand handler. Explorer (or its dllhost.exe
//! surrogate, per the sparse package manifest) loads this DLL, asks
//! DllGetClassObject for the class factory of our one command, and calls Invoke
//! with the selected shell items. Every entry point catches panics — unwinding
//! across the COM boundary would abort the host process.
//!
//! The package registers a single command, because Windows 11 puts every package with more
//! than one registered command into a submenu named after the app (with the package logo, not
//! our icon), whatever the commands' GetState says. The command lays itself out from the two
//! toggles instead: with one entry on it is that entry, at the top level; with both on it is a
//! "Prisc" submenu (ECF_HASSUBCOMMANDS) that enumerates the two as subcommands.

use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicIsize, AtomicUsize, Ordering};

use prisc_platform::launch::{self, LaunchError};
use windows::core::{implement, w, IUnknown, Interface, Ref, BOOL, GUID, HRESULT, PCWSTR, PWSTR};
use windows::Win32::Foundation::{
    CLASS_E_CLASSNOTAVAILABLE, CLASS_E_NOAGGREGATION, ERROR_SUCCESS, E_FAIL, E_INVALIDARG, E_NOTIMPL, E_OUTOFMEMORY, E_POINTER, HMODULE,
    S_FALSE, S_OK,
};
use windows::Win32::System::Com::{CoTaskMemAlloc, CoTaskMemFree, IBindCtx, IClassFactory, IClassFactory_Impl};
use windows::Win32::System::LibraryLoader::{
    GetModuleFileNameW, GetModuleHandleExW, GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
};
use windows::Win32::System::Registry::{RegGetValueW, HKEY_CURRENT_USER, RRF_RT_REG_DWORD};
use windows::Win32::System::SystemServices::SFGAO_FOLDER;
use windows::Win32::UI::Shell::{
    IEnumExplorerCommand, IEnumExplorerCommand_Impl, IExplorerCommand, IExplorerCommand_Impl, IShellItemArray, ECF_DEFAULT,
    ECF_HASSUBCOMMANDS, ECS_ENABLED, ECS_HIDDEN, SIGDN_FILESYSPATH,
};

use crate::invoke::{self, Entry, Layout};

/// The one COM class the manifest registers (com:Class Id, and desktop5:Verb Clsid on every
/// file and folder). It was "Upload with Prisc"'s class before the menu had a second entry;
/// registered packages and the Windows 11 menu cache point at it, so it never changes.
const COMMAND_CLSID: GUID = GUID::from_u128(0x51c48f28_f0df_43ab_9815_0541be51dfd8);

/// desktop5:Verb Id of the command in the manifest; only the tests read it.
#[cfg_attr(not(test), allow(dead_code))]
const MANIFEST_VERB_ID: &str = "Prisc";

/// The submenu's title, when both entries are on.
const FLYOUT_TITLE: &str = "Prisc";

/// What one entry is called, launches and is toggled by.
struct EntryInfo {
    // GetCanonicalName of the entry as a subcommand; never registered with COM
    canonical_name: GUID,
    title: &'static str,
    // the Prisc.Ui.exe CLI command it launches
    command: &'static str,
    // REG_DWORD under PREFERENCES_KEY that turns it on (nonzero) or off (0)
    toggle: PCWSTR,
    // whether it is on when the toggle is missing or unreadable
    shown_by_default: bool,
    // offered only when every selected item is something the editors open
    editable_only: bool,
}

// PCWSTR is a raw pointer; these all point at 'static w!() literals
unsafe impl Sync for EntryInfo {}

/// "Upload with Prisc" on every file and folder; on unless the app turned it off, since it
/// predates the toggle.
static UPLOAD: EntryInfo = EntryInfo {
    canonical_name: GUID::from_u128(0xa95970a7_4f1f_4442_8e23_3e68c66df5c6),
    title: "Upload with Prisc",
    command: invoke::UPLOAD_COMMAND,
    toggle: w!("UploadVerb"),
    shown_by_default: true,
    editable_only: false,
};

/// "Edit with Prisc" on the images and videos the editors open (the app picks the image or
/// video editor by extension); off until the app turns it on. Its canonical name is the CLSID
/// it was registered under while it was a command of its own.
static EDIT: EntryInfo = EntryInfo {
    canonical_name: GUID::from_u128(0x1b5a2dbb_9213_4453_8fc7_6b14f3c23ea5),
    title: "Edit with Prisc",
    command: invoke::EDIT_COMMAND,
    toggle: w!("EditVerb"),
    shown_by_default: false,
    editable_only: true,
};

/// The submenu's entries, in menu order.
static SUBCOMMANDS: [Entry; 2] = [Entry::Upload, Entry::Edit];

/// Written by Prisc.Ui's settings; read on every call so a toggle applies the next time a
/// menu opens.
const PREFERENCES_KEY: PCWSTR = w!("Software\\Prisc\\ShellExt");

fn info(entry: Entry) -> &'static EntryInfo {
    match entry {
        Entry::Upload => &UPLOAD,
        Entry::Edit => &EDIT,
    }
}

impl EntryInfo {
    /// One registry value read — no caching (toggles apply at once) and no file system.
    /// Any failure (no key, no value, wrong type) means the default.
    fn is_on(&self) -> bool {
        invoke::is_shown(read_user_dword(PREFERENCES_KEY, self.toggle), self.shown_by_default)
    }

    /// Whether it applies to the selection: everything for Upload; for Edit, a selection of
    /// files the editors open. Names and attributes only, never the file contents.
    fn applies_to(&self, items: Option<&IShellItemArray>) -> bool {
        !self.editable_only || items.is_some_and(all_editable)
    }
}

/// The command's layout for the toggles as they are right now.
fn current_layout() -> Layout {
    invoke::layout(UPLOAD.is_on(), EDIT.is_on())
}

/// A REG_DWORD under HKCU, or None when the key or value is missing, of another type, or
/// unreadable.
fn read_user_dword(key: PCWSTR, value_name: PCWSTR) -> Option<u32> {
    let mut value = 0u32;
    let mut size = std::mem::size_of::<u32>() as u32;
    let status = unsafe {
        RegGetValueW(
            HKEY_CURRENT_USER,
            key,
            value_name,
            RRF_RT_REG_DWORD,
            None,
            Some(&mut value as *mut u32 as *mut c_void),
            Some(&mut size),
        )
    };
    (status == ERROR_SUCCESS).then_some(value)
}

// live COM objects plus IClassFactory::LockServer locks; DllCanUnloadNow answers
// S_OK only when this is zero
static SERVER_LOCKS: AtomicIsize = AtomicIsize::new(0);

// data anchor inside this module's image, used to recover our own HMODULE
static MODULE_ANCHOR: u8 = 0;

fn guard<T>(body: impl FnOnce() -> windows::core::Result<T>) -> windows::core::Result<T> {
    catch_unwind(AssertUnwindSafe(body)).unwrap_or_else(|_| Err(E_FAIL.into()))
}

/// Copy a string into a CoTaskMem allocation; the shell frees the returned PWSTR.
fn co_task_wide(s: &str) -> windows::core::Result<PWSTR> {
    let wide: Vec<u16> = s
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();
    unsafe {
        let dest = CoTaskMemAlloc(wide.len() * std::mem::size_of::<u16>()) as *mut u16;
        if dest.is_null() {
            return Err(E_OUTOFMEMORY.into());
        }
        std::ptr::copy_nonoverlapping(wide.as_ptr(), dest, wide.len());
        Ok(PWSTR(dest))
    }
}

/// Full path of this DLL, recovered from an address within its image.
fn dll_path() -> Option<PathBuf> {
    unsafe {
        let mut module = HMODULE::default();
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            PCWSTR(&MODULE_ANCHOR as *const u8 as *const u16),
            &mut module,
        )
        .ok()?;
        let mut buffer = vec![0u16; 4096];
        let len = GetModuleFileNameW(Some(module), &mut buffer) as usize;
        if len == 0 || len >= buffer.len() {
            return None;
        }
        Some(PathBuf::from(String::from_utf16_lossy(&buffer[..len])))
    }
}

fn resolve_exe() -> Option<PathBuf> {
    invoke::resolve_exe(&dll_path()?, &|p: &Path| p.is_file())
}

fn collect_fs_paths(items: &IShellItemArray) -> windows::core::Result<Vec<String>> {
    let mut paths = Vec::new();
    unsafe {
        let count = items.GetCount()?;
        for index in 0..count {
            let Ok(item) = items.GetItemAt(index) else {
                continue;
            };
            // virtual items with no filesystem path fail here — skip them
            let Ok(pwstr) = item.GetDisplayName(SIGDN_FILESYSPATH) else {
                continue;
            };
            let path = pwstr.to_string();
            CoTaskMemFree(Some(pwstr.as_ptr() as *const c_void));
            if let Ok(path) = path {
                paths.push(path);
            }
        }
    }
    Ok(paths)
}

/// Spawn the app fire-and-forget: it forwards the paths to any running instance
/// itself (single-instance mutex + named pipe), so we never wait on the child.
///
/// Explorer does the launching (`prisc_platform::launch`): a process this surrogate creates
/// inside the install root inherits the package identity no matter what, and a packaged
/// Prisc.Ui.exe gets the package's AUMID/logo on the taskbar - a blank button
/// (priscapp/Prisc#83). Only when Explorer cannot be *reached* do we fall back to launching
/// directly: once ShellExecute has been asked, an error may arrive after Explorer already
/// created the process, and launching again would run the same selection twice.
fn spawn_detached(exe: &Path, command: &str, paths: &[String]) -> windows::core::Result<()> {
    let cwd = exe.parent().unwrap_or(Path::new("."));
    let arguments = invoke::build_arguments(command, paths);
    match launch::via_explorer(exe, &arguments, cwd) {
        Ok(()) => Ok(()),
        Err(LaunchError::Unreachable(_)) => launch::direct(exe, &arguments, cwd)
            .map(|_| ())
            .map_err(com_error),
        Err(LaunchError::Execute(error)) => Err(com_error(error)),
    }
}

/// `prisc_platform::launch` reports the HRESULT or Win32 code as the raw OS error.
fn com_error(error: std::io::Error) -> windows::core::Error {
    match error.raw_os_error() {
        Some(code) if code < 0 => windows::core::Error::from_hresult(HRESULT(code)),
        Some(code) => windows::core::Error::from_hresult(HRESULT::from_win32(code as u32)),
        None => windows::core::Error::from_hresult(E_FAIL),
    }
}

/// Whether every selected item is a file the editors open, by extension. An empty selection,
/// a folder (one named like a picture included) or an item with no file system path is not.
fn all_editable(items: &IShellItemArray) -> bool {
    unsafe {
        let Ok(count) = items.GetCount() else {
            return false;
        };
        count > 0
            && (0..count).all(|index| {
                let Ok(item) = items.GetItemAt(index) else {
                    return false;
                };
                if item
                    .GetAttributes(SFGAO_FOLDER)
                    .map_or(true, |attributes| attributes.0 & SFGAO_FOLDER.0 != 0)
                {
                    return false;
                }
                let Ok(pwstr) = item.GetDisplayName(SIGDN_FILESYSPATH) else {
                    return false;
                };
                let path = pwstr.to_string();
                CoTaskMemFree(Some(pwstr.as_ptr() as *const c_void));
                path.is_ok_and(|path| invoke::is_editable(&path))
            })
    }
}

/// Runs one entry's CLI command on the selection.
fn launch_entry(entry: &EntryInfo, items: &IShellItemArray) -> windows::core::Result<()> {
    let paths = collect_fs_paths(items)?;
    if paths.is_empty() {
        return Ok(());
    }
    let exe = resolve_exe().ok_or_else(|| windows::core::Error::from_hresult(E_FAIL))?;
    // a selection can outgrow a single command line, so it may take several
    // launches; the app debounces them back into one batch
    let mut spawned = false;
    let mut first_error = None;
    for chunk in invoke::chunk_paths(&exe.to_string_lossy(), entry.command, &paths) {
        match spawn_detached(&exe, entry.command, &chunk) {
            Ok(()) => spawned = true,
            Err(error) => first_error = first_error.or(Some(error)),
        }
    }
    match first_error {
        Some(error) if !spawned => Err(error),
        _ => Ok(()),
    }
}

/// What a command object stands for.
#[derive(Clone, Copy)]
enum Role {
    /// The registered command, laid out by the toggles (`invoke::layout`).
    Root,
    /// One entry of the root's submenu.
    Sub(Entry),
}

#[implement(IExplorerCommand)]
struct ExplorerCommand {
    role: Role,
}

impl ExplorerCommand {
    fn new(role: Role) -> Self {
        SERVER_LOCKS.fetch_add(1, Ordering::SeqCst);
        ExplorerCommand {
            role,
        }
    }

    /// The entry this command is right now: a subcommand's own, or the root's while only one
    /// entry is on. None for the root as a submenu (or with both entries off).
    fn entry(&self) -> Option<Entry> {
        match self.role {
            Role::Root => match current_layout() {
                Layout::Single(entry) => Some(entry),
                Layout::Hidden | Layout::Flyout => None,
            },
            Role::Sub(entry) => Some(entry),
        }
    }
}

impl Drop for ExplorerCommand {
    fn drop(&mut self) {
        SERVER_LOCKS.fetch_sub(1, Ordering::SeqCst);
    }
}

#[allow(non_snake_case)]
impl IExplorerCommand_Impl for ExplorerCommand_Impl {
    fn GetTitle(&self, _psiitemarray: Ref<IShellItemArray>) -> windows::core::Result<PWSTR> {
        guard(|| {
            co_task_wide(
                self.entry()
                    .map_or(FLYOUT_TITLE, |entry| info(entry).title),
            )
        })
    }

    fn GetIcon(&self, _psiitemarray: Ref<IShellItemArray>) -> windows::core::Result<PWSTR> {
        // the app's own multi-size icon, for the submenu too: Windows draws the flyout it makes
        // for a package with several commands from the package logo instead
        guard(|| {
            let exe = resolve_exe().ok_or_else(|| windows::core::Error::from_hresult(E_NOTIMPL))?;
            co_task_wide(&format!("{},0", exe.display()))
        })
    }

    fn GetToolTip(&self, _psiitemarray: Ref<IShellItemArray>) -> windows::core::Result<PWSTR> {
        guard(|| Err(E_NOTIMPL.into()))
    }

    fn GetCanonicalName(&self) -> windows::core::Result<GUID> {
        // distinct per command, so Explorer never mistakes one of ours for another
        guard(|| {
            Ok(match self.role {
                Role::Root => COMMAND_CLSID,
                Role::Sub(entry) => info(entry).canonical_name,
            })
        })
    }

    fn GetState(&self, psiitemarray: Ref<IShellItemArray>, _foktobeslow: BOOL) -> windows::core::Result<u32> {
        // Explorer calls this while opening the menu — registry reads and item names only,
        // never the disk
        guard(|| {
            let shown = match self.role {
                Role::Root => match current_layout() {
                    Layout::Hidden => false,
                    Layout::Single(entry) => info(entry).applies_to(psiitemarray.as_ref()),
                    // Upload applies to everything; Edit hides itself inside if it does not apply
                    Layout::Flyout => true,
                },
                Role::Sub(entry) => info(entry).applies_to(psiitemarray.as_ref()),
            };
            Ok(if shown { ECS_ENABLED.0 } else { ECS_HIDDEN.0 } as u32)
        })
    }

    fn Invoke(&self, psiitemarray: Ref<IShellItemArray>, _pbc: Ref<IBindCtx>) -> windows::core::Result<()> {
        guard(|| match (self.entry(), psiitemarray.as_ref()) {
            (Some(entry), Some(items)) => launch_entry(info(entry), items),
            // a submenu is opened, not invoked
            _ => Ok(()),
        })
    }

    fn GetFlags(&self) -> windows::core::Result<u32> {
        guard(|| {
            let flyout = matches!(self.role, Role::Root) && current_layout() == Layout::Flyout;
            Ok(if flyout { ECF_HASSUBCOMMANDS.0 } else { ECF_DEFAULT.0 } as u32)
        })
    }

    fn EnumSubCommands(&self) -> windows::core::Result<IEnumExplorerCommand> {
        // Explorer only asks after GetFlags reported a submenu; the root answers even if a
        // toggle changed in between, so the submenu it already promised is never empty
        guard(|| match self.role {
            Role::Root => Ok(SubCommands::new(0).into()),
            Role::Sub(_) => Err(E_NOTIMPL.into()),
        })
    }
}

/// The root's submenu: one subcommand per entry, in `SUBCOMMANDS` order.
#[implement(IEnumExplorerCommand)]
struct SubCommands {
    // index of the next entry Next hands out; Explorer drives it from one thread
    next: AtomicUsize,
}

impl SubCommands {
    fn new(next: usize) -> Self {
        SERVER_LOCKS.fetch_add(1, Ordering::SeqCst);
        SubCommands {
            next: AtomicUsize::new(next),
        }
    }
}

impl Drop for SubCommands {
    fn drop(&mut self) {
        SERVER_LOCKS.fetch_sub(1, Ordering::SeqCst);
    }
}

#[allow(non_snake_case)]
impl IEnumExplorerCommand_Impl for SubCommands_Impl {
    fn Next(&self, celt: u32, puicommand: *mut Option<IExplorerCommand>, pceltfetched: *mut u32) -> HRESULT {
        catch_unwind(AssertUnwindSafe(|| {
            if puicommand.is_null() {
                return E_POINTER;
            }
            let start = self
                .next
                .load(Ordering::SeqCst)
                .min(SUBCOMMANDS.len());
            let count = (celt as usize).min(SUBCOMMANDS.len() - start);
            for (offset, entry) in SUBCOMMANDS[start..start + count]
                .iter()
                .enumerate()
            {
                let command: IExplorerCommand = ExplorerCommand::new(Role::Sub(*entry)).into();
                unsafe { puicommand.add(offset).write(Some(command)) };
            }
            self.next
                .store(start + count, Ordering::SeqCst);
            if !pceltfetched.is_null() {
                unsafe { *pceltfetched = count as u32 };
            }
            if count == celt as usize {
                S_OK
            } else {
                S_FALSE
            }
        }))
        .unwrap_or(E_FAIL)
    }

    fn Skip(&self, celt: u32) -> windows::core::Result<()> {
        guard(|| {
            let next = self
                .next
                .load(Ordering::SeqCst)
                .saturating_add(celt as usize)
                .min(SUBCOMMANDS.len());
            self.next.store(next, Ordering::SeqCst);
            Ok(())
        })
    }

    fn Reset(&self) -> windows::core::Result<()> {
        guard(|| {
            self.next.store(0, Ordering::SeqCst);
            Ok(())
        })
    }

    fn Clone(&self) -> windows::core::Result<IEnumExplorerCommand> {
        guard(|| Ok(SubCommands::new(self.next.load(Ordering::SeqCst)).into()))
    }
}

#[implement(IClassFactory)]
struct ClassFactory;

impl ClassFactory {
    fn new() -> Self {
        SERVER_LOCKS.fetch_add(1, Ordering::SeqCst);
        ClassFactory
    }
}

impl Drop for ClassFactory {
    fn drop(&mut self) {
        SERVER_LOCKS.fetch_sub(1, Ordering::SeqCst);
    }
}

#[allow(non_snake_case)]
impl IClassFactory_Impl for ClassFactory_Impl {
    fn CreateInstance(&self, punkouter: Ref<IUnknown>, riid: *const GUID, ppvobject: *mut *mut c_void) -> windows::core::Result<()> {
        guard(|| {
            if riid.is_null() || ppvobject.is_null() {
                return Err(E_INVALIDARG.into());
            }
            unsafe {
                *ppvobject = std::ptr::null_mut();
            }
            if !punkouter.is_null() {
                return Err(CLASS_E_NOAGGREGATION.into());
            }
            let command: IUnknown = ExplorerCommand::new(Role::Root).into();
            unsafe { command.query(riid, ppvobject).ok() }
        })
    }

    fn LockServer(&self, flock: BOOL) -> windows::core::Result<()> {
        guard(|| {
            if flock.as_bool() {
                SERVER_LOCKS.fetch_add(1, Ordering::SeqCst);
            } else {
                SERVER_LOCKS.fetch_sub(1, Ordering::SeqCst);
            }
            Ok(())
        })
    }
}

#[no_mangle]
unsafe extern "system" fn DllGetClassObject(rclsid: *const GUID, riid: *const GUID, ppv: *mut *mut c_void) -> HRESULT {
    catch_unwind(AssertUnwindSafe(|| {
        if rclsid.is_null() || riid.is_null() || ppv.is_null() {
            return E_INVALIDARG;
        }
        unsafe {
            *ppv = std::ptr::null_mut();
            if *rclsid != COMMAND_CLSID {
                return CLASS_E_CLASSNOTAVAILABLE;
            }
            let factory: IClassFactory = ClassFactory::new().into();
            factory.query(riid, ppv)
        }
    }))
    .unwrap_or(E_FAIL)
}

#[no_mangle]
unsafe extern "system" fn DllCanUnloadNow() -> HRESULT {
    // on panic answer "still in use" — keeping the DLL loaded is always safe
    catch_unwind(|| if SERVER_LOCKS.load(Ordering::SeqCst) == 0 { S_OK } else { S_FALSE }).unwrap_or(S_FALSE)
}

#[cfg(test)]
mod tests {
    use super::*;

    const MANIFEST: &str = include_str!("../msix/AppxManifest.template.xml");

    /// The text of every `<tag ...>` start tag in `xml`, in order.
    fn start_tags<'a>(xml: &'a str, tag: &str) -> Vec<&'a str> {
        let needle = format!("<{tag} ");
        xml.match_indices(&needle)
            .map(|(i, _)| {
                let rest = &xml[i..];
                &rest[..rest.find('>').unwrap()]
            })
            .collect()
    }

    /// The value of `attr` on a start tag.
    fn attribute<'a>(start_tag: &'a str, attr: &str) -> &'a str {
        let needle = format!(" {attr}=\"");
        let at = start_tag
            .find(&needle)
            .unwrap_or_else(|| panic!("no {attr} on {start_tag}"));
        let rest = &start_tag[at + needle.len()..];
        &rest[..rest.find('"').unwrap()]
    }

    /// A brace-free manifest GUID as the COM server spells it.
    fn manifest_guid(text: &str) -> GUID {
        assert_eq!(text.len(), 36, "manifest GUIDs are brace-free: {text}");
        GUID::from_u128(u128::from_str_radix(&text.replace('-', ""), 16).unwrap_or_else(|_| panic!("not a GUID: {text}")))
    }

    /// Every desktop5:ItemType Type with the (Id, Clsid) of the verbs listed under it.
    fn item_types() -> Vec<(&'static str, Vec<(&'static str, GUID)>)> {
        MANIFEST
            .split("<desktop5:ItemType")
            .skip(1)
            .map(|block| {
                let block = &block[..block.find("</desktop5:ItemType>").unwrap()];
                let verbs = start_tags(block, "desktop5:Verb")
                    .into_iter()
                    .map(|verb| (attribute(verb, "Id"), manifest_guid(attribute(verb, "Clsid"))))
                    .collect();
                (attribute(&block[..block.find('>').unwrap()], "Type"), verbs)
            })
            .collect()
    }

    // makeappx runs with /nv in CI, so a CLSID the manifest and the COM server disagree on would
    // ship as a menu entry that never appears or never runs
    #[test]
    fn manifest_declares_the_one_com_class() {
        let classes: Vec<GUID> = start_tags(MANIFEST, "com:Class")
            .into_iter()
            .map(|class| manifest_guid(attribute(class, "Id")))
            .collect();
        assert_eq!(classes, [COMMAND_CLSID]);
    }

    // a second registered command would put Windows' own "Prisc" submenu, drawn from the package
    // logo, back around every entry
    #[test]
    fn manifest_registers_one_command_on_every_file_and_folder() {
        assert_eq!(
            item_types(),
            [
                ("*", vec![(MANIFEST_VERB_ID, COMMAND_CLSID)]),
                ("Directory", vec![(MANIFEST_VERB_ID, COMMAND_CLSID)]),
            ]
        );
    }

    /// Every uap3:FileTypeAssociation Name with its FileType extensions, in order.
    fn file_type_associations() -> Vec<(&'static str, Vec<&'static str>)> {
        MANIFEST
            .split("<uap3:FileTypeAssociation")
            .skip(1)
            .map(|block| {
                let block = &block[..block
                    .find("</uap3:FileTypeAssociation>")
                    .unwrap()];
                let types = block
                    .split("<uap:FileType>")
                    .skip(1)
                    .map(|t| &t[..t.find("</uap:FileType>").unwrap()])
                    .collect();
                (attribute(&block[..block.find('>').unwrap()], "Name"), types)
            })
            .collect()
    }

    // Open With and "Edit with Prisc" offer the same files, and the app routes each one to the
    // image or video editor by extension
    #[test]
    fn open_with_covers_exactly_the_editable_extensions() {
        let associations = file_type_associations();
        let names: Vec<&str> = associations
            .iter()
            .map(|(name, _)| *name)
            .collect();
        assert_eq!(names, ["prisc.image", "prisc.video"]);
        assert_eq!(associations[0].1, [".png", ".jpg", ".jpeg", ".webp", ".bmp"]);
        assert_eq!(associations[1].1, [".mp4", ".m4v", ".mov", ".webm", ".mkv", ".avi", ".gif"]);
        let all: Vec<String> = associations
            .iter()
            .flat_map(|(_, types)| types.iter().map(|t| t.to_string()))
            .collect();
        let editable: Vec<String> = invoke::EDITABLE_EXTENSIONS
            .iter()
            .map(|extension| format!(".{extension}"))
            .collect();
        assert_eq!(all, editable);
        for block in MANIFEST
            .split("<uap3:FileTypeAssociation")
            .skip(1)
        {
            let start_tag = &block[..block.find('>').unwrap()];
            assert_eq!(attribute(start_tag, "Parameters"), "edit &quot;%1&quot;");
        }
    }

    #[test]
    fn commands_have_distinct_identities() {
        assert_ne!(UPLOAD.canonical_name, EDIT.canonical_name);
        assert_ne!(UPLOAD.canonical_name, COMMAND_CLSID);
        assert_ne!(EDIT.canonical_name, COMMAND_CLSID);
        assert_ne!(UPLOAD.command, EDIT.command);
        assert_ne!(UPLOAD.toggle, EDIT.toggle);
    }

    #[test]
    fn a_missing_registry_key_reads_as_unset() {
        assert_eq!(
            read_user_dword(w!("Software\\Prisc\\ShellExt\\NoSuchKey-7f3c"), w!("EditVerb")),
            None
        );
    }

    #[test]
    fn the_command_keeps_its_shipped_clsid() {
        // registered packages and the Win11 menu cache point at it; never change it
        assert_eq!(COMMAND_CLSID, GUID::from_u128(0x51c48f28_f0df_43ab_9815_0541be51dfd8));
    }

    #[test]
    fn every_com_class_names_the_shipped_dll() {
        let paths: Vec<&str> = start_tags(MANIFEST, "com:Class")
            .into_iter()
            .map(|class| attribute(class, "Path"))
            .collect();
        assert_eq!(paths, ["PriscShellExt_{{EXTVERSION}}.dll"]);
    }

    /// Takes a CoTaskMem string the shell would free.
    fn take_co_task_string(pwstr: PWSTR) -> String {
        let text = unsafe { pwstr.to_string() }.unwrap();
        unsafe { CoTaskMemFree(Some(pwstr.as_ptr() as *const c_void)) };
        text
    }

    #[test]
    fn the_submenu_enumerates_upload_then_edit() {
        let commands: IEnumExplorerCommand = SubCommands::new(0).into();
        let mut titles = Vec::new();
        let mut names = Vec::new();
        loop {
            let mut slot = [None];
            let mut fetched = 0u32;
            let hr = unsafe { commands.Next(&mut slot, Some(&mut fetched)) };
            if fetched == 0 {
                assert_eq!(hr, S_FALSE);
                assert!(slot[0].is_none());
                break;
            }
            assert_eq!(hr, S_OK);
            let command = slot[0].take().unwrap();
            titles.push(take_co_task_string(unsafe { command.GetTitle(None) }.unwrap()));
            names.push(unsafe { command.GetCanonicalName() }.unwrap());
            assert_eq!(unsafe { command.GetFlags() }.unwrap(), ECF_DEFAULT.0 as u32);
            assert!(unsafe { command.EnumSubCommands() }.is_err());
        }
        assert_eq!(titles, ["Upload with Prisc", "Edit with Prisc"]);
        assert_eq!(names, [UPLOAD.canonical_name, EDIT.canonical_name]);

        // a batch asks for more than there is
        unsafe { commands.Reset() }.unwrap();
        let mut slots = [None, None, None];
        let mut fetched = 0u32;
        assert_eq!(unsafe { commands.Next(&mut slots, Some(&mut fetched)) }, S_FALSE);
        assert_eq!(fetched, 2);
        assert!(slots[0].is_some() && slots[1].is_some() && slots[2].is_none());

        // Skip and Clone keep the position
        unsafe { commands.Reset() }.unwrap();
        unsafe { commands.Skip(1) }.unwrap();
        let clone = unsafe { commands.Clone() }.unwrap();
        let mut slot = [None];
        assert_eq!(unsafe { clone.Next(&mut slot, None) }, S_OK);
        assert_eq!(
            take_co_task_string(unsafe { slot[0].as_ref().unwrap().GetTitle(None) }.unwrap()),
            "Edit with Prisc"
        );
        unsafe { commands.Skip(5) }.unwrap();
        let mut slot = [None];
        assert_eq!(unsafe { commands.Next(&mut slot, None) }, S_FALSE);
    }

    // Edit is offered only on a selection of editable files; with no selection at all there is
    // nothing to edit
    #[test]
    fn edit_needs_a_selection_and_upload_does_not() {
        assert!(UPLOAD.applies_to(None));
        assert!(!EDIT.applies_to(None));
        let edit: IExplorerCommand = ExplorerCommand::new(Role::Sub(Entry::Edit)).into();
        assert_eq!(unsafe { edit.GetState(None, false) }.unwrap(), ECS_HIDDEN.0 as u32);
        let upload: IExplorerCommand = ExplorerCommand::new(Role::Sub(Entry::Upload)).into();
        assert_eq!(unsafe { upload.GetState(None, false) }.unwrap(), ECS_ENABLED.0 as u32);
    }

    // the real shell items Explorer hands GetState: attributes and file system paths
    #[test]
    fn edit_applies_to_editable_files_only() {
        use windows::core::HSTRING;
        use windows::Win32::System::Com::{CoInitializeEx, COINIT_APARTMENTTHREADED};
        use windows::Win32::UI::Shell::{IShellItem, SHCreateItemFromParsingName, SHCreateShellItemArrayFromShellItem};

        // S_FALSE when the test thread already joined an apartment is fine too
        unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) }
            .ok()
            .unwrap();
        let dir = std::env::temp_dir().join(format!("prisc-shell-ext-{}", std::process::id()));
        std::fs::create_dir_all(dir.join("folder.png")).unwrap();
        for file in ["photo.PNG", "clip.mp4", "notes.txt"] {
            std::fs::write(dir.join(file), b"").unwrap();
        }
        let selection = |name: &str| -> IShellItemArray {
            let path = HSTRING::from(dir.join(name).as_os_str());
            let item: IShellItem = unsafe { SHCreateItemFromParsingName(&path, None) }.unwrap();
            unsafe { SHCreateShellItemArrayFromShellItem(&item) }.unwrap()
        };

        assert!(all_editable(&selection("photo.PNG")));
        assert!(all_editable(&selection("clip.mp4")));
        assert!(!all_editable(&selection("notes.txt")));
        assert!(!all_editable(&selection("folder.png")));

        let edit: IExplorerCommand = ExplorerCommand::new(Role::Sub(Entry::Edit)).into();
        assert_eq!(
            unsafe { edit.GetState(&selection("clip.mp4"), false) }.unwrap(),
            ECS_ENABLED.0 as u32
        );
        assert_eq!(
            unsafe { edit.GetState(&selection("notes.txt"), false) }.unwrap(),
            ECS_HIDDEN.0 as u32
        );

        std::fs::remove_dir_all(&dir).unwrap();
    }
}
