using System;
using System.Collections.Generic;
using System.IO;

namespace Prisc.UI.VideoEditor
{
    /// <summary>
    /// The files "Edit with Prisc" (and Open With) hands to the video editor rather than the image
    /// editor. The list matches the video types the Explorer extension registers. A GIF is here: an
    /// animated GIF is a clip, and a single-frame one still opens in the video editor, as an
    /// image item (see <see cref="VideoEditorWindow.OpenFileForEditing"/>).
    /// </summary>
    public static class VideoEditFiles
    {
        private static readonly HashSet<string> _extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".avi", ".gif",
        };

        /// <summary>The extensions, dot included, for anything that lists them.</summary>
        public static IReadOnlyCollection<string> Extensions => _extensions;

        /// <summary>True when <paramref name="path"/>'s extension makes it a file to open in the
        /// video editor. Decided by name alone; the file is not opened.</summary>
        public static bool IsVideo(string path)
        {
            if (String.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                return _extensions.Contains(Path.GetExtension(path));
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }
}
