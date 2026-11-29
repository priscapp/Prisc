using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Prisc.Config;
using Prisc.UI.Helpers;
using Prisc.VideoSDK;
using Prisc.VideoSDK.Playback;
using Path = System.IO.Path;

namespace Prisc.UI.VideoEditor
{
    /// <summary>
    /// "Edit with Prisc" (and Open With) on a video file. The app's routing sends every path
    /// <see cref="VideoEditFiles.IsVideo"/> claims here.
    /// </summary>
    public partial class VideoEditorWindow
    {
        /// <summary>
        /// Opens <paramref name="path"/> in the video editor, the way an editor opens a document:
        /// <list type="bullet">
        /// <item>A session whose last render went to this file is reopened, timeline and all. If
        /// something changed the file since, the user picks between that session and the file as
        /// it is now.</item>
        /// <item>Otherwise a new video project is made with the file imported at time zero, which
        /// sets the canvas to the file's size and rate. The file is referenced where it is, never
        /// copied, and remembered as the session's <see cref="SessionInfo.InitialFilePath"/>, which
        /// the render dialog then offers to save over.</item>
        /// </list>
        /// UI thread. Returns at once. Every reason it cannot open is said in a dialog of its
        /// own.
        /// </summary>
        public static void OpenFileForEditing(string path) => _ = OpenFileForEditingAsync(path);

        private static async Task OpenFileForEditingAsync(string path)
        {
            try
            {
                await OpenFileCoreAsync(path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Edit video file failed: " + ex);
                SentryConfig.CaptureHandled(ex, "videoeditor.edit-file");
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, ex.Message, CantOpenTitle);
            }
        }

        private const string CantOpenTitle = "Can't edit the video";

        private static async Task OpenFileCoreAsync(string path)
        {
            var fullPath = SaveDestinations.Normalize(path);
            if (fullPath == null || !File.Exists(fullPath))
            {
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    "This file could not be found:" + Environment.NewLine + path, CantOpenTitle);
                return;
            }

            // a session that saved this file comes first, whichever editor it belongs to: an image
            // session that exported a GIF reopens in the image editor
            switch (await EditorFileOpener.ResolveExistingSessionAsync(fullPath, "video"))
            {
                case (ExistingSessionChoice.OpenSession, var existing) when !existing.IsProject:
                    EditorWindow.ShowSession(existing);
                    return;
                case (ExistingSessionChoice.OpenSession, var existing):
                    if (await RefuseWhileVideoEditingOffAsync())
                        return;
                    ShowSessionInFront(existing);
                    return;
                case (ExistingSessionChoice.Cancel, _):
                    return;
            }

            if (await RefuseWhileVideoEditingOffAsync())
                return;

            if (!FFmpegLoader.TryInitialize(FFmpegLoader.FindBesideRecorder))
            {
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    UnavailableMessage(playerFallback: false), CantOpenTitle);
                return;
            }

            // built before the session exists, so a file that cannot be read never leaves an empty
            // Recents row behind
            var (project, problem) = await SingleFileProject.BuildAsync(fullPath);
            if (project == null)
            {
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning, problem, CantOpenTitle);
                return;
            }

            var session = SessionManager.Current.CreateNewSession();
            try
            {
                // named like the image editor's file sessions; the extension shows in the dialog
                session.Name = Path.GetFileNameWithoutExtension(fullPath);
                session.IsVideoProject = true;
                session.InitialFilePath = fullPath;
                SingleFileProject.Write(SingleFileProject.EditDocPathOf(session), project);
                session.NotifyContentChanged();
            }
            catch
            {
                try { SessionManager.Current.DeleteSession(session); }
                catch (Exception ex) { Debug.WriteLine("Failed to discard the half-made session: " + ex.Message); }
                throw;
            }

            ShowSessionInFront(session);
        }

        /// <summary>Recording mode Off hides the video editor everywhere, and "Edit with Prisc" on
        /// a video is one of those places. Says so and returns true when it is off.</summary>
        private static async Task<bool> RefuseWhileVideoEditingOffAsync()
        {
            if (SettingsRoot.Current?.Recording?.IsEnabled != false)
                return false;

            await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                "The video editor is turned off. Turn recording back on in Settings to edit videos.",
                CantOpenTitle);
            return true;
        }
    }
}
