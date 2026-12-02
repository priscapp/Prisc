using System;
using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Prisc.Config;
using Prisc.Util;

namespace Prisc.UI
{
    /// <summary>
    /// Which of its two entries the shell extension (prisc_shell_ext, registered by
    /// <see cref="SparsePackageManager"/>) shows: <c>HKCU\Software\Prisc\ShellExt</c> REG_DWORDs
    /// <c>UploadVerb</c> and <c>EditVerb</c>, 1 for shown and 0 for hidden, which the extension reads
    /// every time Explorer builds a menu. One entry on is a top-level menu item; both on make a
    /// "Prisc" submenu holding the two. The package itself is registered whenever
    /// Prisc is installed, so these flags are all the two settings change. The extension treats a missing
    /// UploadVerb as shown and a missing EditVerb as hidden — what a package registered by an older
    /// app build meant.
    /// </summary>
    /// <remarks>Written whenever the settings change and at startup, and from the Velopack hooks, so
    /// the flags never disagree with the settings for longer than it takes to save them. Only an
    /// installed copy writes (<see cref="SparsePackageManager.IsSupported"/>): a dev build has no
    /// extension to steer, and must not steer the installed copy's. Cheap registry writes, safe on
    /// any thread; never throws.</remarks>
    public static class ShellExtFlags
    {
        private const string ParentKeyPath = @"Software\Prisc";
        public const string KeyPath = ParentKeyPath + @"\ShellExt";
        public const string UploadVerbValue = "UploadVerb";
        public const string EditVerbValue = "EditVerb";

        /// <summary>Writes both flags from <paramref name="settings"/>.</summary>
        public static void Sync(SettingsRoot settings)
        {
            if (settings == null || !OperatingSystem.IsWindows() || !SparsePackageManager.IsSupported)
                return;

            // REG_DWORD on purpose: the extension reads any other value type as unset
            Write(settings.ShouldRegisterExplorerContextMenu, settings.Editor.RegisterExplorerEditVerb);
        }

        /// <summary>Deletes the flags (the uninstall hook: nothing is left to read them), and
        /// <c>HKCU\Software\Prisc</c> with them when that is left empty.</summary>
        public static void Remove()
        {
            if (!OperatingSystem.IsWindows())
                return;

            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(KeyPath, false);

                // the parent exists only for this key; leave it if anything else lives there
                using (var parent = Registry.CurrentUser.OpenSubKey(ParentKeyPath, false))
                {
                    if (parent == null || parent.SubKeyCount > 0 || parent.ValueCount > 0)
                        return;
                }

                Registry.CurrentUser.DeleteSubKey(ParentKeyPath, false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("ShellExtFlags: failed to remove " + KeyPath + ": " + ex);
                SentryConfig.CaptureHandled(ex, "shellreg.remove-shellext-flags");
            }
        }

        [SupportedOSPlatform("windows")]
        private static void Write(bool upload, bool edit)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(KeyPath, true)
                                ?? throw new InvalidOperationException("Could not open HKCU\\" + KeyPath + ".");

                SetFlag(key, UploadVerbValue, upload);
                SetFlag(key, EditVerbValue, edit);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("ShellExtFlags: failed to write the verb flags: " + ex);
                SentryConfig.CaptureHandled(ex, "shellreg.write-shellext-flags");
            }
        }

        [SupportedOSPlatform("windows")]
        private static void SetFlag(RegistryKey key, string name, bool value)
        {
            var dword = value ? 1 : 0;
            if (key.GetValue(name) is int current && current == dword)
                return;

            key.SetValue(name, dword, RegistryValueKind.DWord);
            AppLog.Info("ShellExtFlags: " + name + " = " + dword);
        }
    }
}
