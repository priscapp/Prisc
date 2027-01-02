using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Prisc.Config;

namespace Prisc.UI
{
    /// <summary>
    /// "Save a copy of every screenshot" (Settings > Capture > Saving, issue #186): copies a
    /// finished screenshot's image into <see cref="SettingsCapture.ScreenshotCopyDirectory"/> as
    /// soon as the shell registers its session, so that folder keeps a record of every capture
    /// whatever the user then does with it. The copy is the capture as taken; editing the session
    /// later does not touch it.
    ///
    /// A failed copy never costs the user the capture: every step degrades to a log line, and an
    /// unusable configured folder falls back to the system screenshots folder (the same deal as
    /// <see cref="RecordingOutputPath"/>).
    /// </summary>
    public static class ScreenshotCopy
    {
        /// <summary>
        /// Starts copying <paramref name="session"/>'s image when the setting is on; returns at once.
        /// Reads the settings and the session on the calling thread, and does the disk work on the
        /// thread pool, so a slow or network folder never holds up the capture's dispatch.
        /// </summary>
        public static void SaveIfEnabled(SessionInfo session)
        {
            var settings = SettingsRoot.Current?.Capture;
            if (settings == null || !settings.SaveScreenshotCopy || session == null)
                return;

            var source = session.PreviewImgPath;
            if (String.IsNullOrEmpty(source))
                return;

            var directory = settings.ScreenshotCopyDirectory;
            var pattern = settings.FilenamePattern;
            _ = Task.Run(() => Save(source, directory, pattern));
        }

        /// <summary>
        /// Copies <paramref name="source"/> into <paramref name="directory"/> (or the system
        /// screenshots folder, when that one is blank or cannot be created) under a name from
        /// <paramref name="pattern"/>, and returns the new file's path; null when nothing was
        /// written.
        /// </summary>
        public static string Save(string source, string directory, string pattern)
        {
            try
            {
                if (!File.Exists(source))
                {
                    Debug.WriteLine("Screenshot copy skipped, the capture image is missing: " + source);
                    return null;
                }

                var dir = TryPrepareDirectory(directory) ?? TryPrepareDirectory(SettingsCapture.DefaultScreenshotCopyDirectory);
                if (dir == null)
                    return null;

                var extension = Path.GetExtension(source);
                if (String.IsNullOrEmpty(extension))
                    extension = ".png";

                // another copy can land between picking a free name and writing it (two captures in
                // the same second), so a collision picks the next free name rather than failing.
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var target = Path.Combine(dir, FileName(dir, pattern) + extension);
                    try
                    {
                        File.Copy(source, target, overwrite: false);
                        return target;
                    }
                    catch (IOException) when (File.Exists(target))
                    {
                    }
                }

                Debug.WriteLine("Screenshot copy skipped, no free file name in " + dir);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Debug.WriteLine("Screenshot copy failed: " + ex.Message);
                return null;
            }
        }

        /// <summary>The capture filename pattern rendered against now and made unique in
        /// <paramref name="dir"/> ("name (1)", "name (2)", ...), as saved captures are named.</summary>
        private static string FileName(string dir, string pattern)
        {
            // an extension typed into the pattern would be doubled by the one appended to it.
            if (String.IsNullOrWhiteSpace(pattern))
                pattern = SettingsCapture.DefaultFilenamePattern;
            pattern = PathConstants.GetPatternWithoutExtension(pattern);

            string name;
            try
            {
                // throws on an invalid .NET date format string.
                name = PathConstants.GetFreePatternFileName(dir, pattern);
            }
            catch (FormatException ex)
            {
                Debug.WriteLine("Screenshot copy filename pattern could not be applied: " + ex.Message);
                name = null;
            }

            // a separator in the pattern would write outside the chosen folder.
            if (String.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                name = "screenshot_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);

            return name;
        }

        private static string TryPrepareDirectory(string dir)
        {
            if (String.IsNullOrWhiteSpace(dir))
                return null;

            try
            {
                var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"')));
                Directory.CreateDirectory(full);
                return full;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Debug.WriteLine($"Screenshot copy folder '{dir}' is unusable: {ex.Message}");
                return null;
            }
        }
    }
}
