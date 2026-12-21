using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Prisc.Interop;

namespace Prisc.UI.Helpers
{
    /// <summary>Small shell helpers for OS interactions Avalonia does not expose directly.</summary>
    public static class ShellHelper
    {
        /// <summary>Reveals a file in the OS file manager with the file selected
        /// (<see cref="FileManager.Reveal"/>), in the window already open on its folder where the
        /// file manager can do that. Returns at once: the work happens on a thread of its own, since
        /// a busy Explorer or a network folder can take seconds. All failures are swallowed
        /// (logged): revealing a file is never critical.</summary>
        public static void RevealFileInFolder(string path)
        {
            if (String.IsNullOrEmpty(path))
                return;

            var thread = new Thread(() => Reveal(path)) { IsBackground = true, Name = "reveal-file" };
            // the shell's own objects are apartment threaded
            if (OperatingSystem.IsWindows())
                thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private static void Reveal(string path)
        {
            try
            {
                // also normalizes the separators, which the Windows shell insists on
                if (!FileManager.Reveal(Path.GetFullPath(path)))
                    Debug.WriteLine("RevealFileInFolder: nothing exists at " + path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("RevealFileInFolder failed: " + ex);
                SentryConfig.CaptureHandled(ex, "shell.reveal-file");
            }
        }
    }
}
