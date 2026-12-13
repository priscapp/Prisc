//! macOS: system preferences (`prisc_system_animations_enabled`) and the screenshots folder
//! (`prisc_system_screenshots_folder`).

use objc2_app_kit::NSWorkspace;
use objc2_core_foundation::{CFPreferencesCopyAppValue, CFString};

/// The inverse of Reduce Motion (System Settings, Accessibility, Display). `NSWorkspace` is safe to
/// ask from any thread.
pub(crate) fn animations_enabled() -> bool {
    !NSWorkspace::sharedWorkspace().accessibilityDisplayShouldReduceMotion()
}

/// Where the Screenshot app saves: the `location` key of `com.apple.screencapture` (set by
/// Screenshot's Options menu or `defaults write`), with a leading `~` expanded, else the Desktop,
/// which is where it saves until someone changes it. `None` without a home directory.
pub(crate) fn screenshots_folder() -> Option<String> {
    let home = std::env::var("HOME")
        .ok()
        .filter(|h| !h.is_empty());
    let key = CFString::from_static_str("location");
    let app = CFString::from_static_str("com.apple.screencapture");
    let configured = CFPreferencesCopyAppValue(&key, &app)
        .and_then(|value| {
            value
                .downcast_ref::<CFString>()
                .map(|s| s.to_string())
        })
        .map(|s| s.trim().to_owned())
        .filter(|s| !s.is_empty());

    match (configured, home) {
        (Some(path), Some(home)) if path == "~" || path.starts_with("~/") => Some(format!("{home}{}", &path[1..])),
        (Some(path), _) if path.starts_with('/') => Some(path),
        (_, Some(home)) => Some(format!("{home}/Desktop")),
        _ => None,
    }
}
