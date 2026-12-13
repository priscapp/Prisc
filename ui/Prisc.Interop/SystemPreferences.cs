namespace Prisc.Interop
{
    /// <summary>The user's system-wide preferences that Prisc honours.</summary>
    public static unsafe class SystemPreferences
    {
        /// <summary>
        /// Whether the user wants UI animations: Windows' "Animation effects" (a failed query reads
        /// as enabled), the inverse of macOS' Reduce Motion, always true elsewhere. Any thread.
        /// </summary>
        public static bool AnimationsEnabled()
        {
            InteropLibrary.Require();
            byte enabled;
            Native.Check(NativeMethods.prisc_system_animations_enabled(&enabled), "prisc_system_animations_enabled");
            return enabled != 0;
        }

        /// <summary>
        /// Where the system saves screenshots, or null on a platform with none: Windows' Screenshots
        /// known folder (where Win+PrtScn and the Snipping Tool save, wherever the user or OneDrive
        /// moved it; it may not exist yet), the macOS Screenshot app's save location (the Desktop
        /// until someone changes it). Throws <see cref="InteropException"/> when Windows cannot
        /// resolve the folder. Any thread.
        /// </summary>
        public static string? ScreenshotsFolder()
        {
            InteropLibrary.Require();
            PriscString path = default;
            var status = Native.Check(NativeMethods.prisc_system_screenshots_folder(&path), "prisc_system_screenshots_folder");
            string value = Utf8.Take(ref path);
            return status == InteropStatus.Ok && value.Length > 0 ? value : null;
        }
    }
}
