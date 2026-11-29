//! COM plumbing for the IExplorerCommand handlers. Explorer (or its dllhost.exe
//! surrogate, per the sparse package manifest) loads this DLL, asks
//! DllGetClassObject for the class factory of one of our verbs, and calls Invoke
//! with the selected shell items. Every entry point catches panics — unwinding
//! across the COM boundary would abort the host process.

use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicIsize, Ordering};

use prisc_platform::launch::{self, LaunchError};
use windows::core::{implement, w, IUnknown, Interface, Ref, BOOL, GUID, HRESULT, PCWSTR, PWSTR};
use windows::Win32::Foundation::{
    CLASS_E_CLASSNOTAVAILABLE, CLASS_E_NOAGGREGATION, ERROR_SUCCESS, E_FAIL, E_INVALIDARG, E_NOTIMPL, E_OUTOFMEMORY, HMODULE, S_FALSE, S_OK,
};
use windows::Win32::System::Com::{CoTaskMemAlloc, CoTaskMemFree, IBindCtx, IClassFactory, IClassFactory_Impl};
use windows::Win32::System::LibraryLoader::{
    GetModuleFileNameW, GetModuleHandleExW, GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
};
use windows::Win32::System::Registry::{RegGetValueW, HKEY_CURRENT_USER, RRF_RT_REG_DWORD};
use windows::Win32::UI::Shell::{
    IEnumExplorerCommand, IExplorerCommand, IExplorerCommand_Impl, IShellItemArray, ECF_DEFAULT, ECS_ENABLED, ECS_HIDDEN, SIGDN_FILESYSPATH,
};

use crate::invoke;

/// One context-menu entry: its own COM class, registered in AppxManifest.template.xml as a
/// com:Class plus desktop5:Verb elements on the item types it applies to.
struct Verb {
    // must match com:Class Id in AppxManifest.template.xml (and desktop5:Verb Clsid); frozen
    // once shipped - a registered package keeps pointing at it
    clsid: GUID,
    // desktop5:Verb Id in the manifest, and the desktop5:ItemType Types it is listed under;
    // the manifest alone decides where Explorer offers it, these only pin it in the tests
    #[cfg_attr(not(test), allow(dead_code))]
    manifest_id: &'static str,
    #[cfg_attr(not(test), allow(dead_code))]
    item_types: &'static [&'static str],
    title: &'static str,
    // the Prisc.Ui.exe CLI command it launches
    command: &'static str,
    // REG_DWORD under PREFERENCES_KEY that shows (nonzero) or hides (0) it
    toggle: PCWSTR,
    // whether it shows when the toggle is missing or unreadable
    shown_by_default: bool,
}

// PCWSTR is a raw pointer; these all point at 'static w!() literals
unsafe impl Sync for Verb {}

/// "Upload with Prisc" on every file and folder; shown unless the app turned it off, since
/// it predates the toggle.
static UPLOAD: Verb = Verb {
    clsid: GUID::from_u128(0x51c48f28_f0df_43ab_9815_0541be51dfd8),
    manifest_id: "PriscUpload",
    item_types: &["*", "Directory"],
    title: "Upload with Prisc",
    command: invoke::UPLOAD_COMMAND,
    toggle: w!("UploadVerb"),
    shown_by_default: true,
};

/// "Edit with Prisc" on the images and videos the editors open (the manifest lists the
/// extensions; the app picks the image or video editor by extension); hidden until the app
/// turns it on.
static EDIT: Verb = Verb {
    clsid: GUID::from_u128(0x1b5a2dbb_9213_4453_8fc7_6b14f3c23ea5),
    manifest_id: "PriscEdit",
    item_types: &[
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".avi", ".gif",
    ],
    title: "Edit with Prisc",
    command: invoke::EDIT_COMMAND,
    toggle: w!("EditVerb"),
    shown_by_default: false,
};

static VERBS: [&Verb; 2] = [&UPLOAD, &EDIT];

/// Written by Prisc.Ui's settings; read on every GetState so a toggle applies the next time
/// a menu opens.
const PREFERENCES_KEY: PCWSTR = w!("Software\\Prisc\\ShellExt");

impl Verb {
    fn for_clsid(clsid: &GUID) -> Option<&'static Verb> {
        VERBS
            .iter()
            .copied()
            .find(|verb| verb.clsid == *clsid)
    }

    /// One registry value read — no caching (toggles apply at once) and no file system.
    /// Any failure (no key, no value, wrong type) means the default.
    fn is_shown(&self) -> bool {
        invoke::is_shown(read_user_dword(PREFERENCES_KEY, self.toggle), self.shown_by_default)
    }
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

#[implement(IExplorerCommand)]
struct ExplorerCommand {
    verb: &'static Verb,
}

impl ExplorerCommand {
    fn new(verb: &'static Verb) -> Self {
        SERVER_LOCKS.fetch_add(1, Ordering::SeqCst);
        ExplorerCommand {
            verb,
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
        guard(|| co_task_wide(self.verb.title))
    }

    fn GetIcon(&self, _psiitemarray: Ref<IShellItemArray>) -> windows::core::Result<PWSTR> {
        guard(|| {
            let exe = resolve_exe().ok_or_else(|| windows::core::Error::from_hresult(E_NOTIMPL))?;
            co_task_wide(&format!("{},0", exe.display()))
        })
    }

    fn GetToolTip(&self, _psiitemarray: Ref<IShellItemArray>) -> windows::core::Result<PWSTR> {
        guard(|| Err(E_NOTIMPL.into()))
    }

    fn GetCanonicalName(&self) -> windows::core::Result<GUID> {
        // distinct per verb, so Explorer never mistakes one of our commands for the other
        guard(|| Ok(self.verb.clsid))
    }

    fn GetState(&self, _psiitemarray: Ref<IShellItemArray>, _foktobeslow: BOOL) -> windows::core::Result<u32> {
        // Explorer calls this while opening the menu — one registry read, never the disk
        guard(|| Ok(if self.verb.is_shown() { ECS_ENABLED.0 } else { ECS_HIDDEN.0 } as u32))
    }

    fn Invoke(&self, psiitemarray: Ref<IShellItemArray>, _pbc: Ref<IBindCtx>) -> windows::core::Result<()> {
        guard(|| {
            let Some(items) = psiitemarray.as_ref() else {
                return Ok(());
            };
            let paths = collect_fs_paths(items)?;
            if paths.is_empty() {
                return Ok(());
            }
            let exe = resolve_exe().ok_or_else(|| windows::core::Error::from_hresult(E_FAIL))?;
            // a selection can outgrow a single command line, so it may take several
            // launches; the app debounces them back into one batch
            let mut spawned = false;
            let mut first_error = None;
            for chunk in invoke::chunk_paths(&exe.to_string_lossy(), self.verb.command, &paths) {
                match spawn_detached(&exe, self.verb.command, &chunk) {
                    Ok(()) => spawned = true,
                    Err(error) => first_error = first_error.or(Some(error)),
                }
            }
            match first_error {
                Some(error) if !spawned => Err(error),
                _ => Ok(()),
            }
        })
    }

    fn GetFlags(&self) -> windows::core::Result<u32> {
        guard(|| Ok(ECF_DEFAULT.0 as u32))
    }

    fn EnumSubCommands(&self) -> windows::core::Result<IEnumExplorerCommand> {
        guard(|| Err(E_NOTIMPL.into()))
    }
}

#[implement(IClassFactory)]
struct ClassFactory {
    verb: &'static Verb,
}

impl ClassFactory {
    fn new(verb: &'static Verb) -> Self {
        SERVER_LOCKS.fetch_add(1, Ordering::SeqCst);
        ClassFactory {
            verb,
        }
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
            let command: IUnknown = ExplorerCommand::new(self.verb).into();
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
            let Some(verb) = Verb::for_clsid(&*rclsid) else {
                return CLASS_E_CLASSNOTAVAILABLE;
            };
            let factory: IClassFactory = ClassFactory::new(verb).into();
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
    fn manifest_declares_one_com_class_per_verb() {
        let classes: Vec<GUID> = start_tags(MANIFEST, "com:Class")
            .into_iter()
            .map(|class| manifest_guid(attribute(class, "Id")))
            .collect();
        let verbs: Vec<GUID> = VERBS.iter().map(|verb| verb.clsid).collect();
        assert_eq!(classes, verbs);
    }

    #[test]
    fn manifest_lists_each_verb_on_its_item_types_with_its_clsid() {
        let item_types = item_types();
        for verb in VERBS {
            let listed: Vec<&str> = item_types
                .iter()
                .filter(|(_, verbs)| {
                    verbs
                        .iter()
                        .any(|(id, _)| *id == verb.manifest_id)
                })
                .map(|(ty, _)| *ty)
                .collect();
            assert_eq!(listed, verb.item_types, "item types of {}", verb.manifest_id);
        }
        for (i, (ty, verbs)) in item_types.iter().enumerate() {
            // makeappx /nv lets a repeated ItemType through
            assert!(
                item_types[..i]
                    .iter()
                    .all(|(seen, _)| seen != ty),
                "ItemType {ty} listed twice"
            );
            assert!(!verbs.is_empty(), "empty ItemType {ty}");
            for (id, clsid) in verbs {
                let verb = VERBS
                    .iter()
                    .find(|verb| verb.manifest_id == *id)
                    .unwrap_or_else(|| panic!("manifest verb {id} has no COM class"));
                assert_eq!(*clsid, verb.clsid, "Clsid of {id} under {ty}");
            }
        }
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

    // Open With and the Edit verb offer the same files, and the app routes each one to the image
    // or video editor by extension
    #[test]
    fn open_with_covers_exactly_the_edit_verb_types() {
        let associations = file_type_associations();
        let names: Vec<&str> = associations
            .iter()
            .map(|(name, _)| *name)
            .collect();
        assert_eq!(names, ["prisc.image", "prisc.video"]);
        assert_eq!(associations[0].1, [".png", ".jpg", ".jpeg", ".webp", ".bmp"]);
        assert_eq!(associations[1].1, [".mp4", ".m4v", ".mov", ".webm", ".mkv", ".avi", ".gif"]);
        let all: Vec<&str> = associations
            .iter()
            .flat_map(|(_, types)| types.iter().copied())
            .collect();
        assert_eq!(all, EDIT.item_types);
        for block in MANIFEST
            .split("<uap3:FileTypeAssociation")
            .skip(1)
        {
            let start_tag = &block[..block.find('>').unwrap()];
            assert_eq!(attribute(start_tag, "Parameters"), "edit &quot;%1&quot;");
        }
    }

    #[test]
    fn verbs_have_distinct_identities() {
        for (i, a) in VERBS.iter().enumerate() {
            for b in &VERBS[i + 1..] {
                assert_ne!(a.clsid, b.clsid);
                assert_ne!(a.manifest_id, b.manifest_id);
                assert_ne!(a.command, b.command);
            }
        }
    }

    #[test]
    fn a_missing_registry_key_reads_as_unset() {
        assert_eq!(
            read_user_dword(w!("Software\\Prisc\\ShellExt\\NoSuchKey-7f3c"), w!("EditVerb")),
            None
        );
    }

    #[test]
    fn upload_keeps_its_shipped_clsid() {
        // registered packages and the Win11 menu cache point at it; never change it
        assert_eq!(UPLOAD.clsid, GUID::from_u128(0x51c48f28_f0df_43ab_9815_0541be51dfd8));
    }

    #[test]
    fn every_com_class_names_the_shipped_dll() {
        let paths: Vec<&str> = start_tags(MANIFEST, "com:Class")
            .into_iter()
            .map(|class| attribute(class, "Path"))
            .collect();
        assert_eq!(paths, ["PriscShellExt_{{EXTVERSION}}.dll"; 2]);
    }
}
