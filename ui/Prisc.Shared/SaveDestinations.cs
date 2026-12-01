using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Prisc
{
    /// <summary>
    /// A file's size and last write time (UTC), recorded right after Prisc saved it, so a later
    /// "edit this file" can tell whether anything changed it since.
    /// </summary>
    public sealed record FileStamp
    {
        public long Size { get; set; }

        public DateTime LastWriteUtc { get; set; }

        /// <summary>The stamp of the file at <paramref name="path"/> now, or null when there is no
        /// such file (or it cannot be read).</summary>
        public static FileStamp Read(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    return null;
                return new FileStamp { Size = info.Length, LastWriteUtc = info.LastWriteTimeUtc };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
    }

    /// <summary>What "edit this file" should do about a session that last saved to it.</summary>
    public enum EditFileDecision
    {
        /// <summary>No session saved there: start a new session from the file.</summary>
        NewSession,

        /// <summary>The file is exactly what Prisc saved: reopen that session, with its layers.</summary>
        OpenSession,

        /// <summary>Something changed the file since Prisc saved it: ask which the user meant.</summary>
        Ask,
    }

    /// <summary>
    /// The rules that tie a file on disk back to the session that saved it. Platform-free, so the
    /// editor's "edit with Prisc" flow is tested without a UI.
    /// </summary>
    public static class SaveDestinations
    {
        /// <summary>How two save paths compare: case-insensitively where the usual file system is
        /// (Windows, macOS), exactly elsewhere.</summary>
        public static StringComparison PathComparison { get; } =
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        /// <summary>The full form of <paramref name="path"/> that save destinations are stored and
        /// compared in, or null for a path that cannot be one.</summary>
        public static string Normalize(string path)
        {
            if (String.IsNullOrWhiteSpace(path))
                return null;

            try
            {
                var full = Path.GetFullPath(path.Trim().Trim('"'));
                return Path.TrimEndingDirectorySeparator(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                return null;
            }
        }

        /// <summary>Whether two paths name the same file, after <see cref="Normalize"/>.</summary>
        public static bool PathsEqual(string a, string b)
        {
            var na = Normalize(a);
            var nb = Normalize(b);
            return na != null && nb != null && String.Equals(na, nb, PathComparison);
        }

        /// <summary>The item, among <paramref name="items"/>, whose save destination (read by
        /// <paramref name="destination"/>) is <paramref name="path"/>; the most recent by
        /// <paramref name="modified"/> when several are (a file saved over from two sessions
        /// belongs to the one that saved it last). Null for none.</summary>
        public static T FindByDestination<T>(IEnumerable<T> items, string path, Func<T, string> destination, Func<T, DateTime> modified)
            where T : class
        {
            var target = Normalize(path);
            if (target == null || items == null)
                return null;

            return items
                .Where(i => i != null && String.Equals(Normalize(destination(i)), target, PathComparison))
                .OrderByDescending(modified)
                .FirstOrDefault();
        }

        /// <summary>
        /// Whether <paramref name="path"/>, a file an entry points at outside its own folder (a
        /// render's video), belongs to the user rather than to Prisc, so Recents must never offer
        /// to delete it with the entry. Prisc owns only files it brought into existence: a render
        /// that replaced a file already at its path (<paramref name="replacedExisting"/>: the
        /// user's own clip rendered over, or a file they chose to overwrite) leaves the user's
        /// file there, just with new bytes, and a file some session was opened from
        /// (<paramref name="openedFiles"/>, each session's <c>InitialFilePath</c>) is the user's
        /// by definition.
        /// </summary>
        public static bool IsUserFile(string path, bool replacedExisting, IEnumerable<string> openedFiles)
        {
            if (replacedExisting)
                return true;

            return openedFiles != null && openedFiles.Any(f => PathsEqual(f, path));
        }

        /// <summary>What to do with a file that <paramref name="match"/> (the session found by
        /// <see cref="FindByDestination"/>, or false for none) saved, given the stamp recorded at
        /// that save and the file's stamp now. A session without a recorded stamp cannot vouch for
        /// the file, so the user is asked.</summary>
        public static EditFileDecision Decide(bool match, FileStamp savedStamp, FileStamp currentStamp)
        {
            if (!match)
                return EditFileDecision.NewSession;

            return savedStamp != null && currentStamp != null && savedStamp == currentStamp
                ? EditFileDecision.OpenSession
                : EditFileDecision.Ask;
        }
    }
}
