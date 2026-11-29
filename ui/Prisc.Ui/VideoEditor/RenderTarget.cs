using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using Prisc.Config;
using Prisc.VideoSDK.Model;

namespace Prisc.UI.VideoEditor
{
    /// <summary>
    /// Where a render's bytes go while it runs, and how they reach the path the user asked for.
    /// The render tool writes straight to the path it is handed and truncates whatever was there
    /// before its first frame. That is fine for a new file, but it destroys a file the user is
    /// replacing before the render has succeeded, and it destroys a file the render is still
    /// reading: rendering an edit of <c>clip.mp4</c> back over <c>clip.mp4</c>. So whenever the
    /// target already exists, the render is pointed at a temporary file beside it (same folder,
    /// so same volume, so the final rename is atomic) and only a finished render replaces the
    /// target. A failed or canceled one leaves the target exactly as it was.
    ///
    /// Pure path and file work, no window and no session, so the rules can be tested on their own.
    /// </summary>
    public static class RenderTarget
    {
        /// <summary>The marker every temporary render name carries, between the target's stem and
        /// its extension. The extension itself is kept: the renderer picks its muxer by it.</summary>
        public const string TempMarker = ".prisc-render-";

        /// <summary>How many times <see cref="Replace"/> tries before giving up on a target that is
        /// still held open. The usual holders let go within a second: the editor's decoders winding
        /// down after it closed, or a preview being drawn.</summary>
        public const int ReplaceAttempts = 6;

        /// <summary>Whether two paths name the same file: the save-destination rule
        /// (<see cref="SaveDestinations.PathsEqual"/>, case-insensitive on Windows and macOS), so
        /// "is this an input" and "is this where the session saved" can never disagree.</summary>
        public static bool SamePath(string a, string b) => SaveDestinations.PathsEqual(a, b);

        /// <summary>Every file <paramref name="project"/> reads while it renders or plays: each
        /// source's media and capture sidecars, and every still image an item shows. Sources no
        /// item plays are included too. The render does not open them, but the editor's
        /// thumbnails may, and a stray source is no reason to write over a file.</summary>
        public static IReadOnlyList<string> InputPaths(Project project)
        {
            var paths = new List<string>();
            if (project == null)
                return paths;

            if (project.Sources != null)
            {
                foreach (var source in project.Sources)
                {
                    Add(paths, source?.Path);
                    Add(paths, source?.InputCapturePath);
                    Add(paths, source?.WindowCapturePath);
                }
            }

            if (project.Items != null)
            {
                foreach (var item in project.Items)
                {
                    if (item?.Content is ImageContent image)
                        Add(paths, image.Path);
                }
            }

            return paths;
        }

        private static void Add(List<string> paths, string path)
        {
            if (!String.IsNullOrWhiteSpace(path))
                paths.Add(path);
        }

        /// <summary>Whether rendering <paramref name="project"/> to <paramref name="outputPath"/>
        /// would write over one of the files it reads (see <see cref="InputPaths"/>).</summary>
        public static bool IsInput(Project project, string outputPath)
        {
            foreach (var input in InputPaths(project))
            {
                if (SamePath(input, outputPath))
                    return true;
            }

            return false;
        }

        /// <summary>The temporary file a render bound for <paramref name="target"/> writes
        /// instead: <c>clip.prisc-render-1a2b3c4d.mp4</c> in the target's own folder.
        /// <paramref name="token"/> keeps two renders to one folder apart; null makes a fresh
        /// one.</summary>
        public static string TempPathFor(string target, string token = null)
        {
            ArgumentException.ThrowIfNullOrEmpty(target);

            token ??= Guid.NewGuid().ToString("N").Substring(0, 8);
            var dir = Path.GetDirectoryName(target) ?? "";
            var name = Path.GetFileNameWithoutExtension(target) + TempMarker + token + Path.GetExtension(target);
            return Path.Combine(dir, name);
        }

        /// <summary>Whether <paramref name="path"/> is one of <see cref="TempPathFor"/>'s names.</summary>
        public static bool IsTempPath(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path ?? "");
            return name.Contains(TempMarker, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Where a render to <paramref name="target"/> should write. The target itself when nothing
        /// is there yet. A temporary file beside it when something is: an earlier render the user
        /// chose to replace, a file the project reads (<paramref name="isInput"/>), or both.
        /// <paramref name="fileExists"/> is <see cref="File.Exists"/> outside tests.
        /// </summary>
        public static string ChooseRenderPath(string target, bool isInput, Func<string, bool> fileExists = null)
        {
            fileExists ??= File.Exists;
            return isInput || fileExists(target) ? TempPathFor(target) : target;
        }

        /// <summary>
        /// The path the render dialog's "Save to" box opens on for a session. The place its last
        /// render went (<paramref name="saveDestination"/>), else the file the session was opened
        /// from (<paramref name="initialFilePath"/>, so editing <c>clip.mp4</c> offers to save over
        /// it, as an editor's Save does), else <paramref name="fallback"/>. A remembered path whose
        /// folder has gone is skipped, because the dialog could only refuse it. The extension is
        /// the container's, so a <c>.webm</c> source suggests <c>clip.mp4</c> beside it.
        /// </summary>
        public static string SuggestOutputPath(string saveDestination, string initialFilePath, string fallback,
            VideoContainer container, Func<string, bool> directoryExists = null)
        {
            directoryExists ??= Directory.Exists;

            foreach (var candidate in new[] { saveDestination, initialFilePath })
            {
                var dir = RenderOutputPath.DirectoryOf(candidate);
                // the extension is swapped, not appended: WithExtension keeps a name it does not
                // recognize (clip.webm.mp4), which is right for a typed name and wrong for this one
                if (dir != null && directoryExists(dir))
                    return Path.ChangeExtension(candidate, container.ToExtension());
            }

            return fallback;
        }

        /// <summary>The container the dialog should open on for a suggested path: the one its
        /// extension names (a destination saved as <c>.mkv</c> stays MKV), otherwise
        /// <paramref name="current"/>.</summary>
        public static VideoContainer ContainerFor(string saveDestination, string initialFilePath, VideoContainer current)
        {
            return RenderOutputPath.ContainerOf(saveDestination)
                   ?? (String.IsNullOrEmpty(saveDestination) ? RenderOutputPath.ContainerOf(initialFilePath) : null)
                   ?? current;
        }

        /// <summary>
        /// Moves the finished render at <paramref name="tempPath"/> over <paramref name="target"/>
        /// in one rename, which is atomic within a folder. Anyone reading the target sees either
        /// the old file or the new one, never half of each. A target held open without delete
        /// sharing (an FFmpeg decoder, a media player) refuses the rename, so it is retried with
        /// a growing pause before giving up with <see cref="RenderReplaceException"/>. The temp
        /// file is left where it is then, for the caller to keep or remove.
        /// <paramref name="sleep"/> is <see cref="Thread.Sleep(int)"/> outside tests.
        /// </summary>
        public static void Replace(string tempPath, string target, Action<int> sleep = null)
        {
            sleep ??= Thread.Sleep;

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, target, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (ex is FileNotFoundException || attempt >= ReplaceAttempts)
                        throw new RenderReplaceException(target, ex);

                    sleep(100 * attempt);
                }
            }
        }

        /// <summary>A free name beside <paramref name="target"/> to keep a finished render under
        /// when it could not replace the target: <c>clip-edited.mp4</c>, then
        /// <c>clip-edited-2.mp4</c> and on.</summary>
        public static string KeepAsideName(string target, Func<string, bool> fileExists = null)
        {
            fileExists ??= File.Exists;

            var dir = Path.GetDirectoryName(target) ?? "";
            var stem = Path.GetFileNameWithoutExtension(target) + "-edited";
            var extension = Path.GetExtension(target);

            var candidate = Path.Combine(dir, stem + extension);
            for (var i = 2; fileExists(candidate); i++)
                candidate = Path.Combine(dir, stem + "-" + i.ToString(CultureInfo.InvariantCulture) + extension);

            return candidate;
        }
    }

    /// <summary>A finished render could not take the place of the file it was meant to replace,
    /// most often because another program still has that file open. The message is for the
    /// user.</summary>
    public sealed class RenderReplaceException : IOException
    {
        public string Target { get; }

        public RenderReplaceException(string target, Exception inner)
            : base(MessageFor(target, inner), inner)
        {
            Target = target;
        }

        private static string MessageFor(string target, Exception inner)
        {
            var name = Path.GetFileName(target);
            return inner switch
            {
                FileNotFoundException => "The rendered video went missing before it could replace " + name + ".",
                UnauthorizedAccessException when !IsWritable(target) => name + " couldn't be replaced: Prisc doesn't "
                                                                        + "have permission to write over it, or it is read-only.",
                _ => name + " couldn't be replaced because another program has it open. "
                     + "Close it there and render again.",
            };
        }

        /// <summary>Whether <paramref name="target"/> is a file Prisc may write. Windows refuses a
        /// rename over a file another program holds open with access denied, the same error as a
        /// read-only or protected file, so the two are told apart here: a file that opens for
        /// writing (nothing is written) was refused only because it is in use.</summary>
        private static bool IsWritable(string target)
        {
            try
            {
                if (File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
                    return false;

                using (new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (IOException)
            {
                // a sharing violation: in use, which the in-use message covers
                return true;
            }
        }
    }
}
