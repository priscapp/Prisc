using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Prisc.UI.Helpers;
using Prisc.VideoSDK.Audio;
using Prisc.VideoSDK.Editing;
using Prisc.VideoSDK.Model;
using Prisc.VideoSDK.Playback;

namespace Prisc.UI.VideoEditor
{
    /// <summary>
    /// A video project holding one file and nothing else: the file imported at time zero onto a
    /// blank canvas, which it then defines (size, frame rate, sample rate; see
    /// <see cref="EditorSession.ImportMedia"/>). This is the project "Edit with Prisc" opens a
    /// video as. It is also what a session becomes after a render replaced the file it was
    /// editing (see <see cref="Services.VideoRenderManager"/>). The file is referenced where it
    /// is, never copied.
    ///
    /// Built through the same <see cref="EditorSession"/> calls the editor's own import makes, so
    /// the result is exactly what importing the file into a blank project by hand would give.
    /// </summary>
    internal static class SingleFileProject
    {
        /// <summary>How long a single-frame GIF lasts on the timeline: the editor's own default
        /// for an added image.</summary>
        private const long StillDurationTicks = 5 * TimeSpan.TicksPerSecond;

        /// <summary>
        /// Probes <paramref name="path"/> and builds the project, off the calling thread. The probe
        /// and the silence scan both read the file. Returns the project, or null and the reason
        /// for the user in <paramref name="problem"/>. FFmpeg must already be initialized.
        /// </summary>
        public static Task<(Project Project, string Problem)> BuildAsync(string path) => Task.Run(() => Build(path));

        private static (Project, string) Build(string path)
        {
            MediaProbeResult probe;
            try
            {
                probe = MediaProbe.ProbeDetailed(path);
            }
            catch (Exception ex)
            {
                return (null, "That file could not be read: " + ex.Message);
            }

            var editor = new EditorSession(VideoEditPersistence.LoadOrCreateBlank(null), null, null);

            // the import's own tie-break: a GIF that is one frame is a picture, not a sliver of video.
            // It still defines the project the way a clip does: the canvas takes the picture's size
            // and the picture fills it, rather than sitting at half width on the blank 16:9 default
            // (AddImage's placement for a picture added over existing material).
            if (MediaFileTypes.IsGif(path) && MediaFileTypes.IsSingleFrame(probe))
            {
                var frame = probe.VideoStreams[0];
                if (frame.Width > 0 && frame.Height > 0)
                    editor.SetOutputSize(frame.Width, frame.Height);

                var still = editor.AddImage(path, 0, StillDurationTicks);
                if (still == null)
                    return (null, "That image could not be added to a video project.");

                editor.EditItem(still.Id, item => item.Transform = new Transform());
                return (editor.Project, null);
            }

            var silent = AudioSilenceScan.FindSilentStreams(path, probe.AudioStreams);
            var created = editor.ImportMedia(path, probe, 0, silent);
            return created.Count > 0
                ? (editor.Project, null)
                : (null, "That file has no video or audio track to edit.");
        }

        /// <summary>Writes <paramref name="project"/> as a session's <c>videoedit.json</c>, the
        /// same bytes the editor's autosave writes. Written to a temporary name and renamed, so
        /// a reader never sees half a document.</summary>
        public static void Write(string editDocPath, Project project)
        {
            var temp = editDocPath + ".tmp";
            File.WriteAllBytes(temp, Encoding.UTF8.GetBytes(project.ToJson()));
            File.Move(temp, editDocPath, overwrite: true);
        }

        /// <summary>The <c>videoedit.json</c> beside <paramref name="session"/>'s session file.</summary>
        public static string EditDocPathOf(SessionInfo session) =>
            Path.Combine(Path.GetDirectoryName(session.FilePath), VideoEditPersistence.FileName);
    }
}
