using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Prisc.Config;
using Prisc.UI.Helpers;
using Prisc.UI.VideoEditor;
using Prisc.VideoSDK;
using Prisc.VideoSDK.Composition;
using Prisc.VideoSDK.Editing;
using Prisc.VideoSDK.Media;
using Prisc.VideoSDK.Model;
using Prisc.VideoSDK.Playback;

namespace Prisc.UI.Services
{
    /// <summary>An in-flight video render, surfaced on the Recent page through
    /// <see cref="SessionInfo.ActiveRender"/> exactly as <see cref="GifConversion"/> is. The render
    /// is owned by the "Edited" session it will fill in, not by the recording it reads.</summary>
    public sealed class VideoRender : SimpleNotifyObject
    {
        // the session this render is producing (the "Edited" row), not the source recording.
        public SessionInfo Session { get; }

        public string Status
        {
            get => _status;
            private set => Set(ref _status, value);
        }

        public double Progress
        {
            get => _progress;
            private set => Set(ref _progress, value, nameof(Progress), nameof(ProgressText));
        }

        public string ProgressText => $"{Progress:0}%";

        public bool IsCanceled { get; private set; }

        /// <summary>Bindable form of <see cref="Cancel"/>, for hosts that prefer a command to a
        /// click handler (the Recent page uses the handler, like the gif row does).</summary>
        public RelayCommand CancelCommand { get; }

        private readonly JobRunner _runner;
        private string _status = "Rendering…";
        private double _progress;

        internal VideoRender(SessionInfo session, JobRunner runner)
        {
            Session = session;
            _runner = runner;
            CancelCommand = new RelayCommand
            {
                Text = "Cancel",
                Executed = _ => Cancel(),
                CanExecute = _ => !IsCanceled,
            };
        }

        /// <summary>Asks the render to stop. The row stays on the page (showing "Canceling…")
        /// until the process is actually gone, at which point the manager removes it — unlike an
        /// upload, there is a child process that must be given a chance to clean up its partial
        /// output first.</summary>
        public void Cancel()
        {
            if (IsCanceled)
                return;

            IsCanceled = true;
            PostStatus("Canceling…");
            _ = CancelCoreAsync();
        }

        private async Task CancelCoreAsync()
        {
            try
            {
                await _runner.CancelAsync();
            }
            catch (Exception ex)
            {
                // the run still resolves through its own completion path, so a failed cancel only
                // means the render may finish normally instead.
                Debug.WriteLine("Failed to cancel video render: " + ex);
                SentryConfig.CaptureHandled(ex, "render.cancel");
            }
        }

        internal void SetProgress(int percent)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsCanceled)
                    return;

                Progress = Math.Clamp(percent, 0, 100);
                // the template shows a bar plus this text, so it carries the number too.
                Status = $"Rendering… {percent}%";
            });
        }

        private void PostStatus(string status)
        {
            Dispatcher.UIThread.Post(() => Status = status);
        }
    }

    /// <summary>
    /// Renders an edited recording beside its source (<c>video.mp4</c> → <c>video-edited.mp4</c>)
    /// in the out-of-process <c>Prisc.VideoRender</c> tool. The render is surfaced as its own Recent-page entry
    /// named "Render - {source name}" carrying a <see cref="SessionInfo.ActiveRender"/> while it runs; when it
    /// finishes the entry drops the render and behaves like any other video entry, and when it is
    /// canceled or fails the entry is removed again. Re-rendering the same recording replaces the
    /// entry it made last time rather than accumulating them.
    /// </summary>
    public static class VideoRenderManager
    {
        private const string RenderedNamePrefix = "Render - ";

        /// <summary><paramref name="session"/>'s name without the prefix a rendered entry starts
        /// with, for naming something made from it. A rendered entry the user has renamed, or any
        /// other entry that merely has a name like that, keeps its name as it is.</summary>
        public static string NameWithoutRenderedPrefix(SessionInfo session)
        {
            var name = session.Name;
            return !String.IsNullOrEmpty(session.EditSourceVideoPath) &&
                   name != null && name.StartsWith(RenderedNamePrefix, StringComparison.Ordinal)
                ? name.Substring(RenderedNamePrefix.Length)
                : name;
        }

        /// <summary>Name of the render-args file written into the session directory. Unchanged
        /// from the v1 days: the tool dispatches on the file's version, not on its name.</summary>
        public const string RenderArgsFileName = "render-args.json";

        /// <summary>The edited entry already made (or being made) from <paramref name="source"/>,
        /// or null.</summary>
        public static SessionInfo FindExisting(SessionInfo source) => FindExisting(source?.RenderSourceKey);

        /// <summary>Overload for callers that only have the recording path (or, for a project with
        /// no recording behind it, its <see cref="SessionInfo.RenderSourceKey"/>).</summary>
        public static SessionInfo FindExisting(string sourceVideoPath)
        {
            if (String.IsNullOrEmpty(sourceVideoPath))
                return null;

            // matched on EditSourceVideoPath alone: it is set on rendered entries and nothing else,
            // so it identifies them without tying the lookup to the display name (entries written
            // before that name last changed would otherwise never be found, and would pile up).
            return SessionManager.Current.Sessions.FirstOrDefault(s =>
                !String.IsNullOrEmpty(s.EditSourceVideoPath) &&
                String.Equals(s.EditSourceVideoPath, sourceVideoPath, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Renders <paramref name="source"/> with no editor in the loop — the "Render automatically
        /// when capture finished" setting. The project is the identity edit the editor itself would
        /// open the recording with (whole recording, webcam row visible), built through the same
        /// <see cref="VideoEditPersistence.LoadOrCreate"/>, so the file this produces is what the
        /// user would have got by opening the editor and pressing Render without touching anything.
        ///
        /// This runs unattended, so the failures it can foresee — no FFmpeg, an unprobeable file, a
        /// recording with no video stream — are logged and dropped rather than raised as a dialog
        /// over whatever the user has since moved on to. The capture itself is safe either way, and
        /// the Recents row is still there to render by hand. Must be called on the UI thread.
        /// </summary>
        public static async Task<SessionInfo> StartAutoRenderAsync(SessionInfo source)
        {
            if (source == null || !source.CanEditVideo)
                return null;

            var videoPath = source.VideoPath;
            if (String.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
                return null;

            if (!FFmpegLoader.TryInitialize(FFmpegLoader.FindBesideRecorder))
            {
                Debug.WriteLine("Auto-render skipped, no FFmpeg: " + FFmpegLoader.FailureReason);
                return null;
            }

            Project project;
            try
            {
                project = await BuildProjectAsync(source);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Auto-render could not build a project: " + ex);
                SentryConfig.CaptureHandled(ex, "render.auto-build");
                return null;
            }

            if (project == null)
                return null;

            return await StartRenderAsync(source, project);
        }

        /// <summary>
        /// Renders <paramref name="source"/> from its saved edit without opening the editor — the
        /// Recent page's Render button. Same project the editor would open the entry with, so the
        /// output is what pressing Render in there would have produced; unlike
        /// <see cref="StartAutoRenderAsync"/> the user is standing right in front of this one, so
        /// the reasons it cannot start are said out loud rather than logged. Must be called on the
        /// UI thread.
        /// </summary>
        public static async Task<SessionInfo> StartRenderFromSessionAsync(SessionInfo source)
        {
            if (source == null || !source.IsProject)
                return null;

            if (!FFmpegLoader.TryInitialize(FFmpegLoader.FindBesideRecorder))
            {
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    "FFmpeg could not be loaded, so this project cannot be rendered." +
                    (String.IsNullOrEmpty(FFmpegLoader.FailureReason)
                        ? ""
                        : Environment.NewLine + Environment.NewLine + FFmpegLoader.FailureReason),
                    "Can't render the video");
                return null;
            }

            Project project;
            try
            {
                project = await BuildProjectAsync(source);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Render could not build a project: " + ex);
                SentryConfig.CaptureHandled(ex, "render.build");
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, ex.Message, "Can't render the video");
                return null;
            }

            if (project == null)
            {
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    "This project has nothing in it to render yet.", "Can't render the video");
                return null;
            }

            // reports the rest of the reasons a render cannot start (an empty edit, a missing
            // source file, a project the model rejects) itself.
            return await StartRenderAsync(source, project);
        }

        /// <summary>The project <paramref name="source"/> would open in the editor with: the saved
        /// <c>videoedit.json</c> beside it, or the identity edit of its recording when there is no
        /// saved one yet. Null when the recording carries no video stream to build one from. The
        /// caller has already initialized FFmpeg — the probe needs it.
        ///
        /// The recipe itself lives in <see cref="SessionProjectBuilder"/> so the recents preview
        /// engine composes the same project this renders; everything the session knows is read here,
        /// on the calling thread, and handed over as values.</summary>
        private static Task<Project> BuildProjectAsync(SessionInfo source)
        {
            var sessionDir = Path.GetDirectoryName(source.FilePath);
            var videoPath = source.VideoPath;
            var isVideoProject = source.IsVideoProject;
            var audioTrackNames = AudioTrackLabels.From(source.AudioTracks);
            var hints = RecordingTrackHints.From(source);

            // the probe opens and reads the file, so it stays off the caller's thread as it always
            // has; the load that follows it is cheap but goes along for the ride rather than
            // hopping back. Failures surface out of the await either way.
            return Task.Run(() => SessionProjectBuilder.TryBuild(sessionDir, videoPath, isVideoProject,
                audioTrackNames, hints, out var project)
                ? project
                : null);
        }

        /// <summary>
        /// Creates the edited entry for <paramref name="source"/> and returns it immediately — the
        /// render itself continues in the background and reports through the entry's
        /// <see cref="SessionInfo.ActiveRender"/>. Returns null when there is nothing to render
        /// (the user has been told why), and the existing entry unchanged when a render of this
        /// same recording is already in flight. Any *finished* entry for this recording is replaced,
        /// file and all. Must be called on the UI thread.
        /// </summary>
        /// <param name="request">What this render was asked to do — quality, size cap, encoder,
        /// output path and after-render actions. Null (the auto-render and the Recents row, which
        /// have no dialog in front of them) renders at the recording settings' quality into the
        /// settings-derived path, on x264, with no after-render actions: an unattended render must
        /// not take the clipboard or pop a folder because of a box ticked in the dialog once.</param>
        public static async Task<SessionInfo> StartRenderAsync(SessionInfo source, Project project,
            RenderRequest request = null)
        {
            if (source == null || project == null)
                return null;

            request ??= new RenderRequest { Crf = SettingsRoot.Current?.Recording?.Crf ?? (int)VideoQuality.Medium };

            // an edited entry's own video is the render output; re-editing it is fine, but it is
            // never itself a gif.
            if (!String.IsNullOrEmpty(source.SourceVideoPath))
                return null;

            // a project session composes imported media and has no recording of its own; a
            // recording's edit is rendered from the file it was opened on, which must still be there.
            if (!source.IsVideoProject)
            {
                var videoPath = source.VideoPath;
                if (String.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
                {
                    await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                        "The recording this edit would be rendered from could not be found. It may have been moved or deleted.",
                        "Can't render the video");
                    return null;
                }
            }

            var durationTicks = project.GetDurationTicks();
            if (durationTicks <= 0)
            {
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    "This edit keeps nothing of the recording — trim or cut less and try again.",
                    "Can't render the video");
                return null;
            }

            var problems = project.Validate();
            if (problems.Count > 0)
            {
                // the model is checked here rather than in the tool's error line because only the
                // editor can say what to do about it; the whole list goes to Sentry, the first
                // problem to the user.
                SentryConfig.CaptureHandled(
                    new InvalidOperationException(String.Join(Environment.NewLine, problems)), "render.invalid-project");
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    "This edit can't be rendered: " + problems[0],
                    "Can't render the video");
                return null;
            }

            var missing = FindMissingSource(project);
            if (missing != null)
            {
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    "A file this edit uses could not be found. It may have been moved or deleted:" +
                    Environment.NewLine + missing,
                    "Can't render the video");
                return null;
            }

            // a render already running for this recording owns the output path; asking again just
            // walks the user to the row that is already working on it.
            var existing = FindExisting(source);
            if (existing?.ActiveRender != null)
                return existing;

            // the dialog's "Save to" box wins when there was one; otherwise the settings-derived
            // default, which is what every render used before the dialog existed. Resolved before
            // the old entry goes, so the free name it picks is one no file on disk holds.
            var outputPath = String.IsNullOrEmpty(request.OutputPath) ? GetOutputPath(source, request.Container) : request.OutputPath;

            // a file already at that path is never written over directly. The render goes to a
            // temporary file beside it and replaces it only once it has succeeded (see
            // RenderTarget), so a failed or canceled render leaves the file as it was. That
            // matters most when the file is one this very edit reads (rendering an edit of
            // clip.mp4 back over clip.mp4): the tool would otherwise truncate its own input.
            var replacesInput = RenderTarget.IsInput(project, outputPath);
            var renderPath = RenderTarget.ChooseRenderPath(outputPath, replacesInput);

            // …a finished one is replaced: its Recents row always, but the file it wrote only when
            // this render writes over that very path, which the temporary file above does at the
            // end, not now. Now that the dialog lets the user name the output, the previous file can
            // be one they chose, kept and already shared: re-rendering the edit under a different
            // name must not delete it behind their back. A render that does reuse the name was
            // confirmed by the dialog's overwrite prompt.
            if (existing != null)
                DeleteQuietly(existing);

            SessionInfo session;
            try
            {
                session = CreateEditedSession(source, outputPath, durationTicks / TimeSpan.TicksPerMillisecond);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to create edited session: " + ex);
                SentryConfig.CaptureHandled(ex, "render.create-session");
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, ex.Message, "Can't render the video");
                return null;
            }

            string renderArgsPath;
            try
            {
                renderArgsPath = WriteProjectArgs(session, project, renderPath, request);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to write render args: " + ex);
                SentryConfig.CaptureHandled(ex, "render.write-args");
                DeleteQuietly(session);
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, ex.Message, "Can't render the video");
                return null;
            }

            var runner = JobRunner.ForVideoRender(renderArgsPath);
            var render = new VideoRender(session, runner);
            runner.ProgressChanged += (s, percent) => render.SetProgress(percent);
            session.ActiveRender = render;

            var target = new RenderDestination(outputPath, renderPath, replacesInput);
            _ = RenderAsync(source, session, render, runner, target, request);
            return session;
        }

        /// <summary>Builds the Recent-page entry the render will fill in: a video session whose
        /// VideoPath is the mp4 that does not exist yet, tagged with the recording it was edited
        /// from so the entry can be found (and replaced) again.</summary>
        private static SessionInfo CreateEditedSession(SessionInfo source, string outputPath, long durationMs)
        {
            var dir = SessionManager.Current.GetNextSessionDirectory();
            Directory.CreateDirectory(dir); // CreateSessionInDirectory expects the directory to exist

            var session = SessionManager.Current.CreateSessionInDirectory(dir);
            // only the starting name, to tell the entry apart from the project it was rendered from:
            // it can be renamed like any other, and nothing looks an entry up by it.
            session.Name = RenderedNamePrefix + source.Name;
            session.CreatedUtc = DateTime.UtcNow;
            session.ContentKind = "video";
            session.VideoPath = outputPath;
            session.EditSourceVideoPath = source.RenderSourceKey;
            session.DurationMs = durationMs;
            session.PreviewImgPath = CopyPreview(source.PreviewImgPath, dir);
            return session;
        }

        /// <summary>Writes the render job — the project itself (at the frame rate the request's cap
        /// resolves to), plus the output path, the encoder quality, the size cap and the encoder
        /// choice it cannot carry — into the session directory and returns its path.</summary>
        private static string WriteProjectArgs(SessionInfo session, Project project, string outputPath,
            RenderRequest request)
        {
            var argsPath = Path.Combine(Path.GetDirectoryName(session.FilePath), RenderArgsFileName);

            // a snapshot: a preset picked while the render runs applies to the next one.
            var crf = RenderPresets.ClampCrf(request.Crf);
            var maxHeight = Math.Max(0, request.MaxHeight);
            // x264 unless the dialog's "Use hardware encoder" was ticked. The GPU paths
            // (NVENC/AMF/VideoToolbox, zero-copy included) are implemented and tested, but on a
            // desktop CPU x264 fast finishes sooner and writes a smaller file: NVENC is engine-bound
            // at 2-7 ms/frame with the recorder's quality settings, and its cq mapping overshoots
            // x264's bytes by ~1.7x (measured 2026-09-12, RTX 4070 / i7-14700K). "auto" probes for a
            // working GPU encoder and falls back to x264 by itself, so it never fails a render.
            var encoder = request.HardwareEncoder ? VideoEncoder.Auto : VideoEncoder.Software;
            return ProjectFileWriter.Write(argsPath, RenderFrameRate.Apply(project, request.MaxFps),
                outputPath, crf, encoder, maxHeight);
        }

        /// <summary>The path of the first media file the project <b>references</b> that is not on
        /// disk, or null when they are all there. The tool would fail on it too, but only after the
        /// entry has been created and the user has watched a render start. A source no item plays —
        /// an import whose items were all deleted — is never opened, so its file being gone is not
        /// a reason to refuse (the same definition the editor's missing-media prompt uses).</summary>
        private static string FindMissingSource(Project project)
        {
            if (project.Sources == null)
                return null;

            foreach (var media in project.Sources)
            {
                if (!EditorSession.IsSourceReferenced(project, media.Id))
                    continue;

                if (String.IsNullOrEmpty(media.Path))
                    return "(no path)";
                if (!File.Exists(media.Path))
                    return media.Path;
            }

            return null;
        }

        /// <summary>Where <paramref name="source"/>'s render is written. The render <i>is</i> the
        /// video the user set out to make, so it follows their recording settings like a capture
        /// does: their output folder, named with their filename pattern. Only when no writable
        /// output folder can be resolved at all does it fall back to sitting beside whatever it was
        /// rendered from (the session directory, for a project with no recording behind it).
        ///
        /// Public because the render dialog shows this path in its "Save to" box and hands back
        /// whatever the user made of it: the default the dialog offers has to be the one a preset
        /// render would have used. Each call resolves a fresh free name, so ask once per render.
        /// <paramref name="container"/> decides the extension, which is what the renderer muxes by.</summary>
        public static string GetOutputPath(SessionInfo source, VideoContainer container = VideoContainer.Mp4)
        {
            var extension = container.ToExtension();
            var configured = RecordingOutputPath.GetSavePath(SettingsRoot.Current?.Recording, extension);
            if (!String.IsNullOrEmpty(configured))
                return configured;

            return GetOutputPathBeside(source.VideoPath, source.FilePath, container);
        }

        /// <summary>A render's place beside what it was rendered from: <paramref name="videoPath"/>,
        /// or, for a project with no recording behind it, the directory of
        /// <paramref name="sessionFilePath"/>. The fallback for when the configured output folder
        /// cannot be written to, and what the dev harnesses, which are not Recents sessions and so
        /// have no settings to follow, render to.</summary>
        internal static string GetOutputPathBeside(string videoPath, string sessionFilePath, VideoContainer container)
        {
            if (!String.IsNullOrEmpty(videoPath))
                return GetOutputPath(videoPath, container);

            var dir = Path.GetDirectoryName(sessionFilePath);
            return GetOutputPath(Path.Combine(dir, "project.mp4"), container);
        }

        /// <summary>"<c>name</c>-edited.mp4" (or <c>.mkv</c>) beside the source, uniquified with a counter when that
        /// is taken (an earlier render the user kept, or a file they made themselves).</summary>
        internal static string GetOutputPath(string sourceVideoPath, VideoContainer container = VideoContainer.Mp4)
        {
            var extension = container.ToExtension();
            var dir = Path.GetDirectoryName(sourceVideoPath);
            var stem = Path.GetFileNameWithoutExtension(sourceVideoPath) + "-edited";

            var candidate = Path.Combine(dir, stem + extension);
            for (var i = 2; File.Exists(candidate); i++)
                candidate = Path.Combine(dir, stem + "-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + extension);

            return candidate;
        }

        /// <summary>Copies the source recording's thumbnail into the new session directory so the
        /// entry has a preview from the moment it appears. Best-effort: a missing or unreadable
        /// preview just means no thumbnail.</summary>
        private static string CopyPreview(string previewPath, string dir)
        {
            if (String.IsNullOrEmpty(previewPath) || !File.Exists(previewPath))
                return null;

            try
            {
                var dest = Path.Combine(dir, "preview" + Path.GetExtension(previewPath));
                File.Copy(previewPath, dest, overwrite: true);
                return dest;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to copy edited session preview: " + ex);
                SentryConfig.CaptureHandled(ex, "render.copy-preview");
                return null;
            }
        }

        /// <summary>Where one render ends up. <see cref="OutputPath"/> is the file the user asked for,
        /// and <see cref="RenderPath"/> is where the tool writes, which is the same path unless a
        /// file was already there (see <see cref="RenderTarget.ChooseRenderPath"/>).
        /// <see cref="ReplacesInput"/> says that file is one the edit itself reads.</summary>
        private sealed record RenderDestination(string OutputPath, string RenderPath, bool ReplacesInput)
        {
            public bool ViaTemp => !RenderTarget.SamePath(OutputPath, RenderPath);
        }

        private static async Task RenderAsync(SessionInfo source, SessionInfo session, VideoRender render,
            JobRunner runner, RenderDestination target, RenderRequest request)
        {
            JobRunResult result;
            try
            {
                result = await runner.RunAsync();
            }
            catch (Exception ex)
            {
                // the process could not be started at all (missing binary, denied) — the run never
                // began, so there is no protocol result to report.
                Debug.WriteLine("Video render could not run: " + ex);
                result = JobRunResult.Error(ex.Message);
            }
            finally
            {
                runner.Dispose();
            }

            await Dispatcher.UIThread.InvokeAsync(() => FinishAsync(source, session, render, target, result, request));
        }

        private static async Task FinishAsync(SessionInfo source, SessionInfo session, VideoRender render,
            RenderDestination target, JobRunResult result, RenderRequest request)
        {
            // the entry stops being an in-progress row here whatever happened next.
            if (ReferenceEquals(session.ActiveRender, render))
                session.ActiveRender = null;

            switch (result.Outcome)
            {
                case JobOutcome.Success:
                    ReportReadbackFallbackOnce(result.Diagnostics);

                    // the tool reports the path it actually wrote; trust it over the one we asked
                    // for. A render to a temporary file still has to take the target's place.
                    var writtenPath = String.IsNullOrEmpty(result.OutputPath) ? target.RenderPath : result.OutputPath;
                    if (target.ViaTemp)
                    {
                        writtenPath = await CommitAsync(source, writtenPath, target, keepSource: !request.DeleteSession);
                        if (writtenPath == null)
                        {
                            // nothing of the render survived to point the entry at
                            DeleteQuietly(session);
                            break;
                        }
                    }

                    if (IsLive(session))
                    {
                        try
                        {
                            session.VideoPath = writtenPath;
                            // a render that took the place of a file already there wrote into the
                            // user's file: Recents must never offer to delete it with this entry.
                            // One kept aside under a new name is Prisc's own.
                            session.VideoReplacedUserFile = target.ViaTemp && RenderTarget.SamePath(writtenPath, target.OutputPath);
                            // same as the GIF path: the entry has been showing a copy of the source
                            // recording's poster since it appeared. The rendered file is the content.
                            session.NotifyContentChanged();
                        }
                        catch (ObjectDisposedException)
                        {
                            // the entry was deleted while the render was finishing.
                        }
                    }

                    // the edit now has somewhere it was saved: "Edit with Prisc" on that file finds
                    // this session again, and the next render dialog offers the same place.
                    RecordSaveDestination(source, writtenPath);

                    // the after-render actions belong to this render only — they are what the user
                    // ticked in the dialog (or last ticked, for a preset render), not a standing
                    // preference the next render re-reads. The toast says which of them ran.
                    await RenderAfterActions.RunAsync(null, writtenPath,
                        request.CopyToClipboard, request.ShowInFolder);

                    if (request.DeleteSession)
                        DeleteSourceSession(source, writtenPath);
                    break;

                case JobOutcome.Canceled:
                    DeleteQuietly(session);
                    // the temporary file when there is one: the target itself was never touched
                    DeletePartialOutput(target.RenderPath);
                    break;

                default:
                    DeleteQuietly(session);
                    DeletePartialOutput(target.RenderPath);

                    var message = String.IsNullOrEmpty(result.Message) ? "The video render failed." : result.Message;
                    var report = String.IsNullOrEmpty(result.Diagnostics)
                        ? message
                        : message + Environment.NewLine + result.Diagnostics;
                    SentryConfig.CaptureHandled(new InvalidOperationException(report), "render.failed");

                    await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, message, "Video render failed");
                    break;
            }
        }

        private static int _readbackFallbackReported;

        /// <summary>A render that fell back from the asynchronous Direct3D 12 readback ring still
        /// succeeds, only slower, so nothing else would ever hear of it. Its log line (the reason the
        /// ring or its self-check gave) goes to Sentry once per run of the app.</summary>
        private static void ReportReadbackFallbackOnce(string diagnostics)
        {
            if (String.IsNullOrEmpty(diagnostics))
                return;
            var line = diagnostics.Split('\n').FirstOrDefault(l => l.Contains(GpuSurfaceFactory.AsyncReadbackUnavailable, StringComparison.Ordinal));
            if (line == null || System.Threading.Interlocked.Exchange(ref _readbackFallbackReported, 1) != 0)
                return;
            SentryConfig.CaptureHandled(new InvalidOperationException(line.Trim()), "render.readback-fallback");
        }

        /// <summary>
        /// Moves a finished render from its temporary file over the target the user asked for, and
        /// returns the path the video now has. That is the target, or a free name beside it
        /// (<c>clip-edited.mp4</c>) when the target could not be replaced, which the user is told
        /// about. It is null when not even that worked, and the temporary file is gone either way.
        ///
        /// When the target is a file the edit reads, this session's own editor is holding it open
        /// (FFmpeg opens without delete sharing, so the rename would be refused). The editor is
        /// closed first, which flushes the edit and disposes every decoder, and is reopened
        /// afterwards. A target some other program holds stays locked through the retries and
        /// ends in the keep-aside branch. Another Prisc session that imported the same file counts
        /// as another program here.
        ///
        /// After a successful replace the session is rebuilt over the new file (see
        /// <see cref="ResetOntoRenderedFileAsync"/>) unless it is about to be deleted
        /// (<paramref name="keepSource"/> false: the dialog's "Delete session").
        /// </summary>
        private static async Task<string> CommitAsync(SessionInfo source, string tempPath, RenderDestination target,
            bool keepSource)
        {
            var reopen = target.ReplacesInput && IsLive(source) && VideoEditorWindow.CloseFor(source);
            try
            {
                try
                {
                    await Task.Run(() => RenderTarget.Replace(tempPath, target.OutputPath));
                }
                catch (RenderReplaceException ex)
                {
                    Debug.WriteLine("Render could not replace its target: " + ex.InnerException);
                    var kept = KeepAside(tempPath, target.OutputPath);
                    await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                        ex.Message + (kept != null
                            ? Environment.NewLine + Environment.NewLine + "The rendered video was saved as "
                              + Path.GetFileName(kept) + " instead."
                            : ""),
                        "Couldn't replace the video");
                    return kept;
                }

                if (target.ReplacesInput && keepSource && IsLive(source))
                    await ResetOntoRenderedFileAsync(source, target.OutputPath);

                return target.OutputPath;
            }
            finally
            {
                if (reopen && IsLive(source))
                    VideoEditorWindow.ShowSession(source);
            }
        }

        /// <summary>Keeps a render that could not replace its target under a free name beside it,
        /// or deletes it when even that fails. Returns the kept path or null.</summary>
        private static string KeepAside(string tempPath, string target)
        {
            try
            {
                var aside = RenderTarget.KeepAsideName(target);
                File.Move(tempPath, aside);
                return aside;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine("Failed to keep the rendered video aside: " + ex);
                SentryConfig.CaptureHandled(ex, "render.keep-aside");
                DeletePartialOutput(tempPath);
                return null;
            }
        }

        /// <summary>
        /// Rebuilds <paramref name="source"/> over the file a render of it just replaced.
        ///
        /// That file now holds the edit, flattened: every trim, effect and overlay the timeline
        /// describes is baked into its frames. Leaving the timeline as it was would apply all of
        /// it a second time on top: a five-second trim would trim five more seconds, a text card
        /// would be drawn twice. Relinking cannot help, since the original frames are gone, and
        /// keeping a copy of them would mean copying the user's file into the session behind their
        /// back. So the session starts over the way a fresh "Edit with Prisc" of the file would:
        /// <list type="bullet">
        /// <item>A <b>project</b> becomes the replaced file alone, imported at time zero
        /// (<see cref="SingleFileProject"/>).</item>
        /// <item>A <b>recording</b> whose own file was replaced forgets its saved edit and the
        /// recorder's description of the old file's tracks and capture data, so the next open
        /// builds a fresh edit from the file as it is now.</item>
        /// </list>
        /// The undo history goes with the old timeline (the editor was closed for the replace).
        /// Edits made in the editor after the render started are dropped too: they were made
        /// against frames that no longer exist. Best-effort. A failure here leaves the old edit in
        /// place, which is logged, because the render itself has succeeded.
        /// </summary>
        private static async Task ResetOntoRenderedFileAsync(SessionInfo source, string path)
        {
            try
            {
                var editDoc = SingleFileProject.EditDocPathOf(source);
                if (source.IsVideoProject)
                {
                    var (project, problem) = await SingleFileProject.BuildAsync(path);
                    if (project == null)
                        throw new InvalidOperationException(problem);
                    if (!IsLive(source))
                        return;

                    SingleFileProject.Write(editDoc, project);
                }
                else
                {
                    if (File.Exists(editDoc))
                        File.Delete(editDoc);

                    source.WebcamTrack = null;
                    source.AudioTracks = null;
                    source.InputCapturePath = null;
                    source.WindowCapturePath = null;
                }

                source.NotifyContentChanged();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to rebuild the session over its rendered file: " + ex);
                SentryConfig.CaptureHandled(ex, "render.reset-session");
            }
        }

        /// <summary>Remembers where <paramref name="source"/>'s edit was last saved to.</summary>
        private static void RecordSaveDestination(SessionInfo source, string writtenPath)
        {
            if (String.IsNullOrEmpty(writtenPath) || !IsLive(source))
                return;

            try
            {
                // the stamp is read now, after any replace, so it is the file "Edit with Prisc"
                // will find: unchanged since this render is what lets it reopen without asking
                source.RecordSave(writtenPath);
            }
            catch (ObjectDisposedException)
            {
                // deleted while the render was finishing
            }
        }

        /// <summary>The dialog's "Delete session", run once the render has succeeded. Skipped (the
        /// entry kept) when it is already gone, when it was reopened in an editor while the render
        /// ran, or when the rendered file was written inside its directory (the fallback output
        /// location, or a path the user typed), which deleting the directory would take with it.
        /// A recording saved to the user's output folder stays on disk, as "Remove from Recents"
        /// leaves it.</summary>
        private static void DeleteSourceSession(SessionInfo source, string writtenPath)
        {
            try
            {
                if (!IsLive(source) || source.OpenEditor != null || VideoEditorWindow.IsOpenFor(source))
                    return;

                var sessionDir = Path.GetFullPath(Path.GetDirectoryName(source.FilePath))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (Path.GetFullPath(writtenPath).StartsWith(sessionDir, StringComparison.OrdinalIgnoreCase))
                {
                    Debug.WriteLine("Not deleting the edited session: the render was written inside it (" + writtenPath + ")");
                    return;
                }

                SessionManager.Current.DeleteSession(source);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to delete the edited session after render: " + ex);
                SentryConfig.CaptureHandled(ex, "render.delete-source-session");
            }
        }

        private static bool IsLive(SessionInfo session) =>
            SessionManager.Current.Sessions.Any(s => ReferenceEquals(s, session));

        private static void DeleteQuietly(SessionInfo session)
        {
            try
            {
                if (IsLive(session))
                    SessionManager.Current.DeleteSession(session);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to delete edited session: " + ex);
                SentryConfig.CaptureHandled(ex, "render.delete-session");
            }
        }

        /// <summary>vid-render removes its own half-written mp4 when it honors a <c>quit</c>; this
        /// only matters on the paths where it had to be killed or died mid-write, which leave the
        /// file behind.</summary>
        private static void DeletePartialOutput(string outputPath)
        {
            try
            {
                if (!String.IsNullOrEmpty(outputPath) && File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to delete partial render: " + ex);
                SentryConfig.CaptureHandled(ex, "render.delete-partial");
            }
        }
    }
}
