using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using Prisc.Config;
using Prisc.Ipc;
using Prisc.PlatformUtil;
using Prisc.UI.Helpers;

namespace Prisc.UI
{
    /// <summary>
    /// <see cref="IScreenCapturePage"/> backed by the external Rust capture process
    /// (CAPTURE_PROTOCOL.md). Mirrors the WPF CaptureWindow callback dispatch: a completed
    /// capture (session.json present) loads the session, names it "Screenshot" and opens the
    /// editor or the upload flow depending on the action.txt marker; a SELECT-COLOR capture
    /// (action.txt only) opens the color viewer; a SHARE capture (a "share x,y,w,h" marker, no
    /// files) starts a region share; a SEARCH-IMAGE capture (a "search-image" marker plus
    /// cropped.png, no session) is looked up with a reverse image search; an OCR-UPLOAD capture
    /// (an "ocr-upload" marker plus an ocr.txt sidecar, no image) uploads the recognized text as
    /// a paste; a canceled
    /// capture (neither file) deletes the pre-created session directory. COPY/SAVE are carried out
    /// inside the capturer itself, which then writes the same session as EDIT under a "copy" /
    /// "save" marker, so the capture is recorded in Recents and nothing more is opened.
    /// </summary>
    internal sealed class ScreenCapturePage : IScreenCapturePage
    {
        public event EventHandler Closed;

        // one capture process at a time, across all page instances.
        private static int _captureActive;

        /// <summary>How long an unexplained capturer death waits for a session end to explain it
        /// before it is reported and shown (see <see cref="SessionEnd.WaitAsync"/>).</summary>
        private static readonly TimeSpan SessionEndSettle = TimeSpan.FromSeconds(2);

        /// <summary>True while a capture overlay is on screen — a hard block on applying a
        /// background update (IdleMonitor). Covers both lifetimes: one-shot captures tracked
        /// here, and the standby capturer's overlay tracked by its supervisor.</summary>
        public static bool IsCaptureActive =>
            Volatile.Read(ref _captureActive) != 0 || CaptureStandbySupervisor.IsOverlayOpen;

        public async void Open(CaptureMode mode, RegionIntent intent = RegionIntent.Capture)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => Open(mode, intent));
                return;
            }

            // Never launch either capturer until the shell has established that screen capture is
            // permitted. Normal screenshots then wake the supervised standby process; when it
            // cannot take the capture — warm mode off, faulted, or mid-restart — TryCapture
            // returns false and the classic one-shot spawn below runs instead. Video and share
            // always retain their separate one-shot lifetime/protocol: the standby process was
            // spawned without --video/--share and would happily service the request as a plain
            // screenshot, silently turning "pick a region to record/share" into a screenshot.
            if (!await EnsureScreenRecordingPermissionAsync())
                return;
            if (intent == RegionIntent.Capture && CaptureStandbySupervisor.TryCapture(mode))
                return;

            // Only one capturer overlay at a time, whichever process owns it: this stops a
            // video/recording request (or a one-shot fallback) from stacking a second
            // fullscreen overlay on top of the standby capturer's.
            if (CaptureStandbySupervisor.IsOverlayOpen)
            {
                Debug.WriteLine("Standby capture overlay is open; ignoring capture request.");
                return;
            }

            if (Interlocked.CompareExchange(ref _captureActive, 1, 0) != 0)
            {
                Debug.WriteLine("Screen capture is already in progress; ignoring re-entrant request.");
                return;
            }

            IdleMonitor.NotifyCaptureActivity();

            try
            {
                var binary = Prisc.Ipc.HelperLocator.Find(HelperNames.Capture);
                if (binary == null)
                {
                    await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error,
                        $"The screen capture binary ({Prisc.Interop.NativeProbe.ExeName(HelperNames.Capture)}) could not be found. " +
                        $"Run 'cargo build' in the Prisc repository, or set the {Prisc.Interop.EnvVars.HelpersDir} " +
                        "environment variable to the folder holding it.",
                        "Screen capture unavailable");
                    return;
                }

                Debug.WriteLine("Resolved capture binary: " + binary);

                var sessionDir = SessionManager.Current.GetNextSessionDirectory();
                Directory.CreateDirectory(sessionDir);

                // All three streams go through the client: hello and done on stdout, the log on
                // stderr, and the stdin lease, so a dead Prisc.Ui ends the overlay instead of
                // orphaning it. The overlay needs keyboard focus immediately (Esc / shortcuts), so it
                // gets our foreground rights; best-effort, it only works while we hold them (hotkey
                // or tray interaction). A kill spares its descendants: an OCR search's browser may
                // be one of them (§7.4).
                HelperOutcome<Prisc.Ipc.CaptureEvent> outcome;
                try
                {
                    var client = await HelperClient<Prisc.Ipc.CaptureEvent, CaptureCommand>.StartAsync(HelperSpecs.Capture, binary,
                        CaptureArguments.Build(sessionDir, SettingsRoot.Current, mode, intent, SettingsRoot.Current.General.LastSavePath),
                        new HelperStartOptions { GrantForeground = true, KillEntireTree = false });
                    await using (client)
                    {
                        // one-shot reports its session through the directory (action.txt,
                        // session.json), so the events only matter for the terminal
                        await foreach (var _ in client.Events.ReadAllAsync())
                        {
                        }

                        outcome = await client.Completion;
                    }
                }
                catch (HelperStartException ex)
                {
                    // exited before hello: the same mapping as a run that ended without a terminal
                    outcome = new HelperOutcome<Prisc.Ipc.CaptureEvent>(null, ex.ExitCode,
                        ex.Failure is HelperFailure.NoScreenPermission or HelperFailure.CaptureFailed or HelperFailure.SessionEnded
                            ? ex.Failure
                            : HelperFailure.Crashed,
                        ex.Data[SentryConfig.ProcessLogKey] as string ?? ex.Message);
                }

                // Every normal outcome (edit / upload / color / video / cancel) ends with done.
                // Anything else means the capturer crashed or aborted (a GPU shader that failed to
                // load, say), so surface it instead of silently treating the empty session
                // directory as a user cancellation.
                if (outcome.Failure != HelperFailure.None)
                {
                    Debug.WriteLine($"Capture process failed: {outcome.Describe()}\n{outcome.StderrTail}");

                    // the capturer mirrors its log into the session dir (stdout is lost when
                    // launched from an .app bundle); grab it before the dir is deleted.
                    var captureLog = TryReadCaptureLog(sessionDir);
                    CaptureSessionDispatcher.DeleteSessionDir(sessionDir);

                    // Logoff and shutdown kill an open overlay like anything else: no report, and
                    // no dialog on the way out. Windows often kills it a moment before telling us.
                    if (SessionEnd.Explains(outcome.Failure) || await SessionEnd.WaitAsync(SessionEndSettle))
                    {
                        Debug.WriteLine($"Capture process ended with the session: {outcome.Describe()}");
                        return;
                    }

                    // permission revoked between our preflight and the capturer's own check, or the
                    // capturer's TCC verdict differs from ours: either way it is not a crash.
                    if (outcome.Failure == HelperFailure.NoScreenPermission
                        || outcome.Error?.Code == IpcErrorCodes.Permission
                        || outcome.ExitCode == HelperExit.NoScreenPermission)
                    {
                        await PromptForScreenRecordingPermissionAsync();
                        return;
                    }

                    // The capturer reports its own panics, but it cannot report the ways it dies
                    // without running Rust code: a native fault in a GPU driver, an abort out of
                    // an FFI frame, or a kill. Its exit and log are all that survives those, so
                    // report from this side. Keep the message free of the exit code so Sentry
                    // groups every capturer death into one issue; the specifics go in tags.
                    var crash = new InvalidOperationException("Capture process exited unexpectedly");
                    // Both logs in full, as the process-log.txt attachment. A death of that kind
                    // writes nothing to stderr, and the session log is the only place the adapter
                    // it selected is named; truncating either to fit inline in Data is what leaves
                    // these reports unactionable.
                    SentryConfig.AttachProcessLog(crash, ("error", outcome.Error?.Message),
                        ("stderr", outcome.StderrTail), ("capture.log", captureLog));
                    SentryConfig.CaptureHandled(crash, "capture.process-crash", SentryConfig.HelperOutcomeTags(outcome));

                    await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error,
                        $"The screen capture tool exited unexpectedly ({outcome.Describe()})." +
                        $"\n\n{SummarizeDiagnostics(outcome.Error?.Message ?? outcome.StderrTail, captureLog)}",
                        "Screen capture failed");
                    return;
                }

                // `done` arrived, so the capture worked and is the user's, whatever the exit code
                // says. A nonzero one is the process dying on its way out (the capturer exits raw
                // right after `done`, so what is left to fail is little more than the telemetry
                // flush): still worth knowing about, but not worth an error dialog.
                if (outcome.ExitCode is int exitCode && exitCode != HelperExit.Ok && !SessionEnd.IsUnderway)
                {
                    Debug.WriteLine($"Capture process crashed after finishing: {outcome.Describe()}");
                    var late = new InvalidOperationException("Capture process crashed after finishing");
                    SentryConfig.AttachProcessLog(late, ("stderr", outcome.StderrTail), ("capture.log", TryReadCaptureLog(sessionDir)));
                    SentryConfig.CaptureHandled(late, "capture.process-crash-after-done", SentryConfig.HelperOutcomeTags(outcome));
                }

                await DispatchCaptureResultAsync(CaptureSessionDispatcher.ProcessFinishedSession(sessionDir));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Screen capture failed: " + ex);
                SentryConfig.CaptureHandled(ex, "capture.screen");
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, ex.Message,
                    "An error occurred while capturing the screen");
            }
            finally
            {
                Interlocked.Exchange(ref _captureActive, 0);

                // re-stamp on the way out so the quiet period is measured from when the overlay
                // disappeared, not from when it was opened.
                IdleMonitor.NotifyCaptureActivity();
                Closed?.Invoke(this, EventArgs.Empty);
            }
        }

        public void Close()
        {
            // the capture process owns its own lifetime (Escape / X closes it); nothing to do here.
            Closed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>What the shell does with a finished session, shared verbatim by the one-shot
        /// and standby lifetimes so the two capture paths cannot drift apart.</summary>
        private static async Task DispatchCaptureResultAsync(CaptureResult result)
        {
            switch (result?.Action)
            {
                case CaptureAction.Edit:
                    EditorWindow.ShowSession(result.Session);
                    break;
                case CaptureAction.Upload:
                    await UploadManager.UploadSession(result.Session);
                    break;
                case CaptureAction.Copy:
                case CaptureAction.Save:
                    // done inside the capturer; registering the session for Recents was all
                    // that was left, and ProcessFinishedSession has already done it.
                    break;
                case CaptureAction.SelectColor:
                    NiceDialog.ShowColorViewer(result.Color);
                    break;
                case CaptureAction.Video:
                    // the overlay is done by the time any result is dispatched, and
                    // VideoCapturePage has its own single-instance guard.
                    PageManager.Current.GetVideoCapturePage()
                        .Open(result.Region, result.CornerRadius, result.SessionDir);
                    break;
                case CaptureAction.Share:
                    // same hand-off as Video, minus the directory: a share produces no files at
                    // all, so ProcessFinishedSession has already deleted the session dir and the
                    // region is the entire payload (the OcrUpload arm below is the precedent for
                    // an action whose directory is gone by the time it is dispatched).
                    PageManager.Current.GetShareRegionPage().Open(result.Region);
                    break;
                case CaptureAction.Scroll:
                    // same hand-off as Video: the scroll page runs its own (much longer)
                    // lifetime around the session dir it now owns.
                    PageManager.Current.GetScrollCapturePage()
                        .Open(result.Region, result.ScrollPoint, result.TargetHwnd, result.SessionDir);
                    break;
                case CaptureAction.SearchImage:
                    // the PNG travels in the result, not in a session — the capturer's session dir
                    // is already gone by now, and ReverseImageSearch deletes the file when it is
                    // done with it (the OcrUpload arm below is the precedent for an action whose
                    // directory is gone by the time it is dispatched).
                    await ReverseImageSearch.SearchAsync(result.ImagePath);
                    break;
                case CaptureAction.OcrUpload:
                    // the recognized text travels in the result, not in a session — the
                    // capturer's session dir is already gone by now. UploadText creates its
                    // own session, exactly as the clipboard-upload hotkey does.
                    await UploadManager.UploadText(result.Text, "Captured Text");
                    break;
            }
        }

        /// <summary>Completes a session announced by the standby capturer's
        /// <c>capture_finished</c>. Runs on the UI thread via the supervisor.</summary>
        internal static async Task ProcessStandbySessionAsync(string sessionDir)
        {
            try
            {
                // A missing directory means a capture the user just took is lost — that must
                // surface, not silently no-op (it would point at path/encoding corruption
                // between the two processes).
                if (String.IsNullOrWhiteSpace(sessionDir) || !Directory.Exists(sessionDir))
                    throw new DirectoryNotFoundException("Standby capture session not found: " + sessionDir);

                await DispatchCaptureResultAsync(CaptureSessionDispatcher.ProcessFinishedSession(sessionDir));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Standby capture dispatch failed: " + ex);
                SentryConfig.CaptureHandled(ex, "capture.standby-dispatch");
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, ex.Message,
                    "An error occurred while processing the capture");
            }
        }

        /// <summary>
        /// Returns whether the capture may go ahead. The first capture on a fresh install is where
        /// macOS still has its own one-tap prompt to offer, so try that before anything else; every
        /// later attempt falls through to the dialog, since the only route left by then is System
        /// Settings plus a restart. True on every platform without such a permission.
        /// </summary>
        internal static async Task<bool> EnsureScreenRecordingPermissionAsync()
        {
            if (MacPermissions.Request(MacPermission.ScreenRecording))
                return true;

            await PromptForScreenRecordingPermissionAsync();
            return false;
        }

        /// <summary>The "you need to grant this in System Settings" dialog, offering to open the
        /// pane. Shared by the pre-launch gate and the capturer's own permission exit code.</summary>
        private static async Task PromptForScreenRecordingPermissionAsync()
        {
            var openSettings = await NiceDialog.ShowDialogAsync(null, NiceDialogIcon.Warning,
                "Prisc needs Screen Recording permission to capture your screen.\n\n"
                + "Enable Prisc under Privacy & Security → Screen & System Audio Recording, then "
                + "restart Prisc.",
                "Screen Recording permission required", "Open System Settings", "Cancel");

            if (openSettings)
                MacPermissions.OpenSettings(MacPermission.ScreenRecording);
        }

        /// <summary>Reads the capturer's session-dir log file, if it wrote one. Null when absent
        /// or unreadable — older capturers and pre-logger crashes leave no file.</summary>
        private static string TryReadCaptureLog(string sessionDir)
        {
            try
            {
                var logPath = Path.Combine(sessionDir, "capture.log");
                return File.Exists(logPath) ? File.ReadAllText(logPath) : null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to read capture log: " + ex);
                return null;
            }
        }

        /// <summary>Picks what to put in front of the user: the capturer's stderr when it managed to
        /// say something, and otherwise the log file it left behind. A process that dies without
        /// running Rust code — a native fault in a GPU driver, a kill — writes nothing to stderr, and
        /// "No diagnostic output was captured." is a dead end when the log file was there all
        /// along.</summary>
        private static string SummarizeDiagnostics(string stderr, string log)
            => String.IsNullOrWhiteSpace(stderr) ? SummarizeTail(log) : SummarizeTail(stderr);

        /// <summary>Condenses the capturer's captured stderr (or log file) into the tail few
        /// lines for an error dialog — the failure (a shader error, a panic) is always at the
        /// end, after the routine startup log lines.</summary>
        private static string SummarizeTail(string stderr)
        {
            if (String.IsNullOrWhiteSpace(stderr))
                return "No diagnostic output was captured.";

            var lines = new List<string>();
            foreach (var raw in stderr.Replace("\r\n", "\n").Split('\n'))
            {
                var line = raw.TrimEnd();
                if (line.Length > 0)
                    lines.Add(line);
            }

            const int maxLines = 15;
            var start = Math.Max(0, lines.Count - maxLines);
            return String.Join("\n", lines.GetRange(start, lines.Count - start));
        }
    }

    /// <summary>
    /// Maps Prisc.Ui state onto the capturer's clap CLI (CAPTURE_PROTOCOL.md / `prisc_capture
    /// --help`). Flags are only emitted when they differ from the capturer's own defaults, so the
    /// command line stays minimal. Factored out of the page so it is testable without a process.
    /// </summary>
    public static class CaptureArguments
    {
        public static IReadOnlyList<string> Build(string sessionDir, SettingsRoot root, CaptureMode mode,
                                                  RegionIntent intent = RegionIntent.Capture, string lastSavePath = null)
        {
            // most of the command line is the Capture page, but the feature modes of two other
            // pages (recording, uploads) decide whether their buttons exist at all.
            var settings = root.Capture;
            var general = root.General;

            // the accent follows the OS (or the user's pick). It goes over as picked: the capturer
            // makes the same contrast correction for the white text drawn on it that
            // SettingsGeneral.GetEffectiveAccentColor does (issue #48; crates/prisc_capture/src/accent.rs),
            // and derives its hint comet from the original (AccentColors.CometColors). It lives on
            // General rather than Capture because the recording toolbar and border wear it too.
            var accent = general.GetPickedAccentColor();

            var args = new List<string>
            {
                "--session-dir", sessionDir,
                "--accent-color", $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}",
                // So the overlay can hand its foreground rights back to us as the cycle ends — we
                // need them to raise whatever the capture opens next, and cannot grant what we no
                // longer hold (CAPTURE_PROTOCOL.md §2.5). Always emitted: unlike the flags below
                // there is no capturer-side default that could stand in for it.
                "--shell-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            };

            if (!general.MaintainMinimumContrast)
                args.Add("--no-accent-contrast");

            // Region is the capturer's default (free selection) and is left implicit;
            // Screen / Window pre-select the active monitor / foreground window.
            if (mode != CaptureMode.Region)
            {
                args.Add("--capture-mode");
                args.Add(mode.ToString().ToLowerInvariant());
            }

            if (settings.TipsMode != CapturerTipsMode.Hints)
            {
                args.Add("--tips-mode");
                args.Add(settings.TipsMode.ToString().ToLowerInvariant());
            }

            if (!settings.ObscuredWindowPeek)
                args.Add("--no-peek");

            var threshold = Math.Clamp(settings.ObscuredWindowDetectionThreshold, 0.0, 1.0);
            if (Math.Abs(threshold - 0.80) > 0.0001)
            {
                args.Add("--peek-threshold");
                args.Add(threshold.ToString("0.###", CultureInfo.InvariantCulture));
            }

            if (!settings.ScreenshotWithCursor)
                args.Add("--no-cursor");

            if (!settings.RoundedWindowCorners)
                args.Add("--no-rounded-corners");

            // The overlay's optional buttons (SettingsCapture "Optional features"). All on by
            // default, so these only ever appear when the user has switched something off. UPLOAD
            // also goes with uploads as a whole (Uploads page, Off).
            if (!settings.UploadButtonVisible || !root.Uploads.IsEnabled)
                args.Add("--no-upload");

            // Hides the SHARE button, and nothing more: a share started from the tray item or the
            // hotkey arrives as RegionIntent.Share below, which never raises the panel — so the two
            // flags are sent together rather than being treated as a contradiction.
            // …and the button also goes with region sharing as a whole (Shared Region page, Off).
            if (!settings.ShareRegionEnabled || !root.ShareRegion.IsEnabled)
                args.Add("--no-share");

            if (!settings.ScrollingCaptureEnabled)
                args.Add("--no-scroll-capture");

            // VIDEO has no switch of its own on the Capture page: it goes with recording itself,
            // which the Recording page can turn off entirely. Like --no-share this hides the
            // button only — --video (a RegionIntent.Video launch) never shows the strip, and the
            // shell does not launch it while recording is off anyway.
            if (!root.Recording.IsEnabled)
                args.Add("--no-video");

            // OCR runs in the prisc_ai binary, which only exists where ONNX Runtime has a
            // build: not on Intel Macs (the same gate as SelectedItemViewModel.AiEffectsSupported),
            // so the overlay must not offer a button whose spawn can only ever fail.
            bool ocrAvailable = !OperatingSystem.IsMacOS()
                || RuntimeInformation.OSArchitecture == Architecture.Arm64;
            if (!settings.OcrEnabled || !ocrAvailable)
                args.Add("--no-ocr");

            // SEARCH hands the cropped image to the browser to look up; unlike SHARE and VIDEO
            // there is no mode and no tray item behind it, so this switch is the whole feature.
            if (!settings.ImageSearchEnabled)
                args.Add("--no-image-search");

            // The SAVE button writes the file inside the capturer, so the naming the editor's
            // save dialog does — the user's filename pattern, rendered and uniquified against
            // the folder they last saved into — has to travel with it. Both are omitted when
            // they match what the capturer would do anyway.
            var pattern = settings.FilenamePattern;
            if (!String.IsNullOrWhiteSpace(pattern) && pattern != SettingsCapture.DefaultFilenamePattern)
            {
                args.Add("--filename-pattern");
                args.Add(pattern);
            }

            if (!String.IsNullOrWhiteSpace(lastSavePath) && Directory.Exists(lastSavePath))
            {
                args.Add("--save-dir");
                args.Add(lastSavePath);
            }

            // the overlay was launched specifically to pick a recording (or sharing) region: a
            // confirmed selection immediately dispatches that action rather than offering the
            // overlay's usual buttons (DESIGN §3.1). The two flags are mutually exclusive on the
            // capturer's own command line (clap `conflicts_with`), which is exactly why the intent
            // arrives here as one enum and not as two independent booleans.
            switch (intent)
            {
                case RegionIntent.Video:
                    args.Add("--video");
                    break;
                case RegionIntent.Share:
                    args.Add("--share");
                    break;
            }

            return args;
        }

        public static IReadOnlyList<string> BuildStandby(string sessionRoot, SettingsRoot root, string lastSavePath = null)
        {
            // RegionIntent.Capture, always: a standby capturer serves ordinary screenshots and
            // nothing else — the video/share intents keep their own one-shot lifetime precisely
            // because their flags cannot be added to a process that is already running.
            var args = new List<string>(Build(sessionRoot, root, CaptureMode.Region, RegionIntent.Capture, lastSavePath));
            // standby creates the per-capture directory itself; throwing (rather than shipping a
            // corrupt command line) lands in the supervisor's crash handling and its fallback.
            if (args[0] != "--session-dir")
                throw new InvalidOperationException("CaptureArguments.Build no longer starts with --session-dir");
            args.RemoveRange(0, 2);
            args.InsertRange(0, new[] { "--standby", "--session-root", sessionRoot });
            return args;
        }
    }

    /// <summary>What the shell should do with a finished capture (the capturer's counterpart
    /// of the legacy CaptureType callback argument).</summary>
    public enum CaptureAction
    {
        Edit,
        Upload,
        /// <summary>The capturer already copied the image; the session is only recorded.</summary>
        Copy,
        /// <summary>The capturer already saved the image; the session is only recorded.</summary>
        Save,
        SelectColor,
        Video,
        Share,
        Scroll,
        OcrUpload,
        SearchImage,
    }

    /// <summary>A finished, non-canceled capture. <see cref="Session"/> is set for
    /// Edit/Upload/Copy/Save; <see cref="Color"/> for SelectColor; <see cref="Region"/> and
    /// <see cref="SessionDir"/> for Video and Scroll, which additionally carry
    /// <see cref="ScrollPoint"/> and <see cref="TargetHwnd"/>; <see cref="Region"/> alone for
    /// Share, whose directory is already deleted; <see cref="Text"/> for OcrUpload, which carries
    /// no session at all; <see cref="ImagePath"/> for SearchImage, whose one PNG outlives its
    /// session directory.</summary>
    public sealed class CaptureResult
    {
        public CaptureAction Action { get; init; }
        public SessionInfo Session { get; init; }

        /// <summary>The image a SearchImage capture is looking up, moved out of the session
        /// directory before that directory was deleted — so it is the caller's to delete once the
        /// search has been posted.</summary>
        public string ImagePath { get; init; }
        public Color? Color { get; init; }
        public ScreenRect Region { get; init; }
        public string SessionDir { get; init; }

        /// <summary>Corner radius of the recording region, in the same space as
        /// <see cref="Region"/>; 0 = square (Video only). The OS corner radius of the window the
        /// user picked — the video counterpart of <see cref="SessionInfo.CornerRadius"/>.</summary>
        public double CornerRadius { get; init; }

        /// <summary>The recognized text read out of the session dir's ocr.txt sidecar before that
        /// directory was deleted (OcrUpload only) — the whole payload of an OCR upload.</summary>
        public string Text { get; init; }

        /// <summary>Where the wheel events will be aimed, in the same physical virtual-desktop
        /// space as <see cref="Region"/> (Scroll only).</summary>
        public ScreenPoint ScrollPoint { get; init; }

        /// <summary>Top-level window under <see cref="ScrollPoint"/>, or 0 when the overlay could
        /// not resolve one — the driver falls back to WindowFromPoint (Scroll only).</summary>
        public long TargetHwnd { get; init; }
    }

    /// <summary>
    /// Post-exit handling for a capture session directory, factored out of the page so it is
    /// testable without spawning the capture process.
    /// </summary>
    public static class CaptureSessionDispatcher
    {
        /// <summary>
        /// Inspects <paramref name="sessionDir"/> after the capture process has exited.
        /// If session.json exists the capture succeeded: the session is loaded (and registered
        /// with <see cref="SessionManager"/> as its newest entry), renamed to "Screenshot" and
        /// returned with the action from the action.txt marker (missing marker = Edit). An action.txt of
        /// "select-color #RRGGBB" without a session carries just the picked color; the
        /// directory is deleted. A "share x,y,w,h" marker carries just the region to mirror, and
        /// its directory is deleted too — a share writes no files. A "search-image" marker carries
        /// its image in cropped.png, which is moved to a temp file before the directory is deleted.
        /// An "ocr-upload" marker carries
        /// its text in an ocr.txt sidecar, which is read out before the directory is deleted.
        /// Otherwise the capture was canceled: the pre-created directory is deleted and null is
        /// returned.
        /// </summary>
        public static CaptureResult ProcessFinishedSession(string sessionDir)
        {
            string action = null;
            try
            {
                var actionPath = Path.Combine(sessionDir, "action.txt");
                if (File.Exists(actionPath))
                    action = File.ReadAllText(actionPath).Trim();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to read capture action file: " + ex);
                SentryConfig.CaptureHandled(ex, "capture.read-action-file");
            }

            var jsonPath = Path.Combine(sessionDir, "session.json");
            if (File.Exists(jsonPath))
            {
                // registered as the newest entry, so Recents selects it — whatever the action:
                // COPY and SAVE finish inside the capturer, but the capture still belongs in
                // Recents (issue #142).
                var session = SessionManager.Current.RegisterCapturedSession(jsonPath);
                if (session != null)
                {
                    // the legacy C# shell named sessions after the capture callback fired.
                    session.Name = "Screenshot";
                    return new CaptureResult { Action = ParseSessionAction(action), Session = session };
                }

                Debug.WriteLine("session.json exists but the session could not be loaded: " + jsonPath);
                return null;
            }

            // a "video x,y,w,h [r]" marker means the overlay confirmed a recording region: the dir
            // holds cropped.png (the poster frame, DESIGN §4.1) and must NOT be deleted — only
            // the consumed action.txt marker is removed (§4.3).
            const string videoPrefix = "video";
            if (action != null && action.StartsWith(videoPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var payload = action.Substring(videoPrefix.Length).Trim();
                var region = ParseVideoRegion(payload, out var cornerRadius);
                if (region != null)
                {
                    try
                    {
                        File.Delete(Path.Combine(sessionDir, "action.txt"));
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Failed to delete video action file: " + ex);
                        SentryConfig.CaptureHandled(ex, "capture.delete-action-file");
                    }

                    return new CaptureResult
                    {
                        Action = CaptureAction.Video,
                        Region = region,
                        CornerRadius = cornerRadius,
                        SessionDir = sessionDir,
                    };
                }

                Debug.WriteLine("Unparseable video action: " + action);
                DeleteSessionDir(sessionDir);
                return null;
            }

            // a "share x,y,w,h" marker means the overlay confirmed a region to mirror into a
            // window a meeting app can share (CAPTURE_PROTOCOL.md §1.2). The rect is bit-for-bit
            // the same grammar and coordinate space as the video marker's leading rect, so it goes
            // through the same parser — and unlike video and scroll, the directory is deleted right
            // here: a share produces no files whatsoever (no poster frame, no session.json, nothing
            // written later), so keeping the directory alive for a page that will never look at it
            // would just leak one per share. The OcrUpload branch below does the same for the same
            // reason. NOTE this branch must exist at all: the fall-through at the bottom of this
            // method deletes the directory and returns null for any marker it does not recognise,
            // so an unhandled "share" marker would silently discard the user's selection.
            const string sharePrefix = "share";
            if (action != null && action.StartsWith(sharePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var region = ParseRegion(action.Substring(sharePrefix.Length).Trim());

                DeleteSessionDir(sessionDir);

                if (region != null)
                    return new CaptureResult { Action = CaptureAction.Share, Region = region };

                Debug.WriteLine("Unparseable share action: " + action);
                return null;
            }

            // a "scroll x,y,w,h px,py hwnd" marker means the overlay confirmed a scrolling capture
            // and exited. The directory is empty at this point — the scroll driver, not the
            // overlay, writes the session into it — so it must NOT be deleted; only the consumed
            // action.txt marker is removed. From here on ScrollCapturePage owns the directory.
            const string scrollPrefix = "scroll";
            if (action != null && action.StartsWith(scrollPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var scroll = ParseScrollAction(action.Substring(scrollPrefix.Length).Trim(), sessionDir);
                if (scroll != null)
                {
                    try
                    {
                        File.Delete(Path.Combine(sessionDir, "action.txt"));
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Failed to delete scroll action file: " + ex);
                        SentryConfig.CaptureHandled(ex, "capture.delete-action-file");
                    }

                    return scroll;
                }

                Debug.WriteLine("Unparseable scroll action: " + action);
                DeleteSessionDir(sessionDir);
                return null;
            }

            // a "search-image" marker means the overlay wants the selection looked up with a
            // reverse image search. cropped.png beside it is the whole payload, and no session is
            // registered for it: the capture is transient, so the file is moved out to a temp path
            // the caller owns and the directory goes the way OcrUpload's does. This branch must
            // stay above the fall-through DeleteSessionDir below — the PNG has to be rescued
            // before the directory goes away.
            const string searchImagePrefix = "search-image";
            if (action != null && action.StartsWith(searchImagePrefix, StringComparison.OrdinalIgnoreCase))
            {
                string imagePath = null;
                try
                {
                    var source = Path.Combine(sessionDir, "cropped.png");
                    if (File.Exists(source))
                    {
                        imagePath = Path.Combine(Path.GetTempPath(), "prisc-search-" + Guid.NewGuid().ToString("N") + ".png");
                        File.Move(source, imagePath);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Failed to move the image search capture: " + ex);
                    SentryConfig.CaptureHandled(ex, "capture.move-search-image");
                    imagePath = null;
                }

                DeleteSessionDir(sessionDir);

                if (!String.IsNullOrEmpty(imagePath))
                    return new CaptureResult { Action = CaptureAction.SearchImage, ImagePath = imagePath };

                Debug.WriteLine("search-image marker with no readable image");
                return null;
            }

            // an "ocr-upload" marker means the overlay recognized text and wants it pasted. The
            // payload is not in the marker (it is multi-line, and markers are single-line
            // prefix-matched) but in an ocr.txt sidecar the capturer writes BEFORE action.txt, so
            // the marker's presence is proof the text is complete on disk. This branch must stay
            // above the fall-through DeleteSessionDir below — the sidecar has to be read before
            // the directory goes away.
            const string ocrPrefix = "ocr-upload";
            if (action != null && action.StartsWith(ocrPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string text = null;
                try
                {
                    text = File.ReadAllText(Path.Combine(sessionDir, "ocr.txt"));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Failed to read OCR text: " + ex);
                    SentryConfig.CaptureHandled(ex, "capture.read-ocr-text");
                }

                // unlike Video/Scroll the directory is dead weight from here: there is no image and
                // UploadManager.UploadText mints its own session for the paste.
                DeleteSessionDir(sessionDir);

                if (!String.IsNullOrWhiteSpace(text))
                    return new CaptureResult { Action = CaptureAction.OcrUpload, Text = text };

                Debug.WriteLine("ocr-upload marker with no readable text");
                return null;
            }

            // no session payload — either a color pick or a canceled capture; in both cases
            // the pre-created directory has nothing worth keeping.
            DeleteSessionDir(sessionDir);

            const string colorPrefix = "select-color";
            if (action != null && action.StartsWith(colorPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var hex = action.Substring(colorPrefix.Length).Trim();
                if (Color.TryParse(hex, out var color))
                    return new CaptureResult { Action = CaptureAction.SelectColor, Color = color };

                Debug.WriteLine("Unparseable select-color action: " + action);
            }

            return null;
        }

        /// <summary>The action a session payload's marker asks for: "upload", "copy" and "save"
        /// name theirs, and no marker at all is the historical Edit.</summary>
        public static CaptureAction ParseSessionAction(string action)
        {
            if (String.Equals(action, "upload", StringComparison.OrdinalIgnoreCase))
                return CaptureAction.Upload;
            if (String.Equals(action, "copy", StringComparison.OrdinalIgnoreCase))
                return CaptureAction.Copy;
            if (String.Equals(action, "save", StringComparison.OrdinalIgnoreCase))
                return CaptureAction.Save;
            return CaptureAction.Edit;
        }

        /// <summary>
        /// Parses the "x,y,w,h [r]" payload of a video action: the recording region, plus the
        /// optional corner radius the capturer measured on the picked window (in the same
        /// coordinate space as the rect, so a fraction of the region's height is unit-free —
        /// CAPTURE_PROTOCOL.md §1.2). An absent radius — every dragged selection, and every
        /// capturer that predates the field — is 0, i.e. square. A malformed radius is dropped
        /// rather than failing the whole marker: the recording is the payload, the radius is
        /// decoration.
        /// </summary>
        private static ScreenRect ParseVideoRegion(string payload, out double cornerRadius)
        {
            cornerRadius = 0;

            var parts = payload.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is < 1 or > 2)
                return null;

            var region = ParseRegion(parts[0]);
            if (region == null)
                return null;

            if (parts.Length == 2 &&
                Double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var radius) &&
                Double.IsFinite(radius) && radius > 0)
            {
                cornerRadius = radius;
            }

            return region;
        }

        /// <summary>Parses the "x,y,w,h" rect of a video, share or scroll action (invariant ints,
        /// x/y may be negative in virtual-desktop space). Returns null when unparseable.</summary>
        private static ScreenRect ParseRegion(string rect)
        {
            var parts = rect.Split(',');
            if (parts.Length != 4)
                return null;

            var nums = new int[4];
            for (int i = 0; i < 4; i++)
            {
                if (!Int32.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out nums[i]))
                    return null;
            }

            // prisc_recorder requires W,H >= 2 (--region validation, exit 2 — DESIGN §1.1): reject
            // degenerate rects here so an out-of-contract selection is discarded like any other
            // unparseable action instead of surfacing as a process-exit error dialog. The overlay
            // also clamps at the source; this is defense-in-depth.
            if (nums[2] < 2 || nums[3] < 2)
                return null;

            return new ScreenRect(nums[0], nums[1], nums[2], nums[3]);
        }

        /// <summary>Parses the "x,y,w,h px,py hwnd" payload of a scroll action into a finished
        /// result (CAPTURE_PROTOCOL.md). Every field is required: a marker we cannot fully
        /// understand is a contract violation, not a capture worth driving. An unresolvable
        /// window is spelled as hwnd 0 by the overlay, not by omission. Returns null when
        /// unparseable.</summary>
        private static CaptureResult ParseScrollAction(string payload, string sessionDir)
        {
            var parts = payload.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
                return null;

            var region = ParseRegion(parts[0]);
            if (region == null)
                return null;

            var point = ParsePoint(parts[1]);
            if (point == null)
                return null;

            // isize on the Rust side, so signed and 64-bit wide — never parse an HWND as int.
            if (!Int64.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hwnd))
                return null;

            return new CaptureResult
            {
                Action = CaptureAction.Scroll,
                Region = region,
                ScrollPoint = point,
                TargetHwnd = hwnd,
                SessionDir = sessionDir,
            };
        }

        /// <summary>Parses an "x,y" point in the same virtual-desktop space as the region
        /// (invariant ints, either coordinate may be negative). Returns null when unparseable.</summary>
        private static ScreenPoint ParsePoint(string point)
        {
            var parts = point.Split(',');
            if (parts.Length != 2)
                return null;

            var nums = new int[2];
            for (int i = 0; i < 2; i++)
            {
                if (!Int32.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out nums[i]))
                    return null;
            }

            return new ScreenPoint(nums[0], nums[1]);
        }

        public static void DeleteSessionDir(string sessionDir)
        {
            try
            {
                if (Directory.Exists(sessionDir))
                    Directory.Delete(sessionDir, true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to delete session directory: " + ex);
                SentryConfig.CaptureHandled(ex, "capture.delete-session-dir");
            }
        }
    }
}
