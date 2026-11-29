using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Prisc.Imaging;
using Prisc.PlatformUtil;
using Prisc.UI.Dialogs;
using Prisc.UI.Helpers;
using Prisc.Util;

namespace Prisc.UI
{
    /// <summary>
    /// "Edit with Prisc", Open With and the <c>edit</c> command line: opens image files in the image
    /// editor. A file Prisc itself saved, still exactly as Prisc left it, reopens the session that
    /// saved it, layers and all (<see cref="SaveDestinations"/>); any other file becomes a new
    /// session whose base image is a copy of it, and whose save dialog starts at the file
    /// (<see cref="SessionInfo.InitialFilePath"/>). UI thread.
    /// </summary>
    /// <summary>What <see cref="EditorFileOpener.ResolveExistingSessionAsync"/> decided.</summary>
    public enum ExistingSessionChoice
    {
        /// <summary>Start a new session from the file.</summary>
        NewSession,

        /// <summary>Reopen the session that saved the file (it comes with the choice).</summary>
        OpenSession,

        /// <summary>The user backed out of the prompt: open nothing.</summary>
        Cancel,
    }

    public static class EditorFileOpener
    {
        /// <summary>The stills the image editor opens. GIF is not one: it is the video editor's
        /// (<see cref="VideoEditor.VideoEditFiles"/>), animated or not.</summary>
        public static readonly IReadOnlyCollection<string> ImageExtensions = new[] { ".png", ".jpg", ".jpeg", ".webp", ".bmp" };

        public static bool IsEditableImage(string path)
        {
            var extension = Path.GetExtension(path ?? "");
            return ImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>More files than this at once are confirmed first: each one is a window.</summary>
        public const int ConfirmAbove = 10;

        public static async Task OpenFilesAsync(IReadOnlyList<string> paths)
        {
            var comparer = SaveDestinations.PathComparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var files = (paths ?? Array.Empty<string>())
                .Select(SaveDestinations.Normalize)
                .Where(p => p != null)
                .Distinct(comparer)
                .ToList();

            // videos (a GIF among them, which plays) go to the video editor, stills to this one; a
            // folder or a missing file in the selection is reported, not opened
            var existing = files.Where(File.Exists).ToList();
            var videos = existing.Where(VideoEditor.VideoEditFiles.IsVideo).ToList();
            var images = existing.Where(p => !VideoEditor.VideoEditFiles.IsVideo(p) && IsEditableImage(p)).ToList();
            var opening = videos.Count + images.Count;

            // the Edit verb hands over the whole selection, folders and documents included; what
            // neither editor takes is left alone (and only logged, unless nothing was left at all)
            foreach (var path in files.Except(videos).Except(images))
                Debug.WriteLine("EditorFileOpener: skipped " + path + " (not an image or video Prisc edits)");

            if (opening == 0)
            {
                if (files.Count > 0)
                {
                    await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Information,
                        files.Count == 1
                            ? "Prisc edits images and videos, and that is not one (or it no longer exists)."
                            : "Prisc edits images and videos, and none of those files is one.",
                        "Nothing to edit");
                }
                return;
            }

            if (opening > ConfirmAbove
                && !await NiceDialog.ShowDialogAsync(null, NiceDialogIcon.Information,
                    "Each one opens in an editor window of its own.", $"Open {opening} files?",
                    "Open all", "Cancel"))
                return;

            // the video editor reports its own failures, one dialog per file
            foreach (var path in videos)
                VideoEditor.VideoEditorWindow.OpenFileForEditing(path);

            var failed = new List<string>();
            foreach (var path in images)
            {
                try
                {
                    if (!await OpenFileAsync(path))
                        failed.Add(Path.GetFileName(path));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("EditorFileOpener: failed to open " + path + ": " + ex);
                    SentryConfig.CaptureHandled(ex, "editor.open-file");
                    failed.Add(Path.GetFileName(path));
                }
            }

            if (failed.Count > 0)
            {
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error,
                    (failed.Count == 1 ? failed[0] + " could not be read as an image." : String.Join(", ", failed) + " could not be read as images."),
                    failed.Count == 1 ? "Could not open the image" : "Could not open some images");
            }
        }

        /// <summary>Opens one image file (a full path that exists); false when it could not be
        /// read. Cancelling the which-one prompt counts as handled.</summary>
        public static async Task<bool> OpenFileAsync(string path)
        {
            switch (await ResolveExistingSessionAsync(path, "image"))
            {
                case (ExistingSessionChoice.OpenSession, var existing):
                    // a session reopens in the editor it belongs to, whichever that is
                    if (existing.IsProject)
                        VideoEditor.VideoEditorWindow.ShowSession(existing);
                    else
                        EditorWindow.ShowSession(existing);
                    return true;

                case (ExistingSessionChoice.Cancel, _):
                    return true;
            }

            var session = await CreateSessionFromFileAsync(path);
            if (session == null)
                return false;

            EditorWindow.ShowSession(session);
            return true;
        }

        /// <summary>
        /// Whether "edit this file" means a session Prisc already has: the latest session whose
        /// <see cref="SessionInfo.SaveDestination"/> is <paramref name="fullPath"/>. A file still
        /// exactly as that session saved it (<see cref="SessionInfo.SaveDestinationStamp"/>)
        /// reopens it; one changed since asks which the user means, the file as it is now (the
        /// default: a save from the old session would write over the change) or the session;
        /// otherwise it is a new session. Shared with the video editor's "Edit with Prisc", which
        /// passes "video" as <paramref name="kind"/> for the prompt's wording. UI thread.
        /// </summary>
        public static async Task<(ExistingSessionChoice Choice, SessionInfo Session)> ResolveExistingSessionAsync(string fullPath, string kind)
        {
            var sessions = SessionManager.Current.Sessions.ToArray();
            var match = SaveDestinations.FindByDestination(sessions, fullPath, s => s.SaveDestination, s => s.LastModifiedUtc);
            var decision = SaveDestinations.Decide(match != null, match?.SaveDestinationStamp, FileStamp.Read(fullPath));

            switch (decision)
            {
                case EditFileDecision.OpenSession:
                    return (ExistingSessionChoice.OpenSession, match);

                case EditFileDecision.Ask:
                {
                    var choice = await NiceDialog.ShowThreeWayPromptAsync(null, NiceDialogIcon.Information,
                        $"{Path.GetFileName(fullPath)} has changed since Prisc saved it. Open the file as it is now in a new "
                        + "session, or your Prisc session as you left it?",
                        $"This {kind ?? "file"} changed since Prisc saved it",
                        "Open the file as a new session", "Open your Prisc session");

                    return choice switch
                    {
                        MessageDialogChoice.Alternate => (ExistingSessionChoice.OpenSession, match),
                        MessageDialogChoice.Primary => (ExistingSessionChoice.NewSession, null),
                        _ => (ExistingSessionChoice.Cancel, null),
                    };
                }

                default:
                    return (ExistingSessionChoice.NewSession, null);
            }
        }

        /// <summary>A new session whose base image is <paramref name="path"/>'s (decoded upright,
        /// stored as PNG), or null when the file cannot be decoded.</summary>
        private static async Task<SessionInfo> CreateSessionFromFileAsync(string path)
        {
            // decoding a photo is tens of milliseconds to seconds: never on the UI thread
            var decoded = await Task.Run(() =>
            {
                try
                {
                    using var bitmap = ImageFileImport.Decode(path);
                    if (bitmap == null)
                        return default((byte[] Png, int Width, int Height)?);
                    return (ImageSaveEncoder.EncodePng(bitmap), bitmap.Width, bitmap.Height);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    Debug.WriteLine("EditorFileOpener: could not decode " + path + ": " + ex.Message);
                    return null;
                }
            });

            if (decoded is not { } image)
                return null;

            var session = SessionManager.Current.CreateNewSession();
            var dir = Path.GetDirectoryName(session.FilePath);
            try
            {
                var desktop = Path.Combine(dir, "desktop.png");
                // the preview is a copy of its own: the editor deletes the old preview whenever it
                // writes a new one, and the base image must never go with it
                var preview = Path.Combine(dir, "preview-" + Guid.NewGuid().ToString("N") + ".png");
                await File.WriteAllBytesAsync(desktop, image.Png);
                await File.WriteAllBytesAsync(preview, image.Png);

                session.Name = Path.GetFileNameWithoutExtension(path);
                session.InitialFilePath = path;
                session.DesktopImgPath = desktop;
                session.CroppedRect = new ScreenRect(0, 0, image.Width, image.Height);
                session.PreviewImgPath = preview;
                session.NotifyContentChanged();
                return session;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("EditorFileOpener: could not set up a session for " + path + ": " + ex);
                SentryConfig.CaptureHandled(ex, "editor.open-file-session");
                try { SessionManager.Current.DeleteSession(session); }
                catch { }
                return null;
            }
        }
    }
}
