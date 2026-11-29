using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Prisc.Config;
using Prisc.Drawing;
using Prisc.UI.Controls;
using Prisc.UI.Helpers;
using Prisc.UI.Services;
using Prisc.UI.VideoEditor.Inspector;
using Prisc.UI.VideoEditor.Timeline;
using Prisc.VideoSDK;
using Prisc.VideoSDK.Audio;
using Prisc.VideoSDK.Editing;
using Prisc.VideoSDK.Model;
using Prisc.VideoSDK.Playback;
using Prisc.Util;
using Path = System.IO.Path;
using Project = Prisc.VideoSDK.Model.Project;

namespace Prisc.UI.VideoEditor
{
    /// <summary>
    /// The video editor window: in-process preview of a recording composed by the SDK
    /// (<c>CompositionPlayer</c> + <c>FrameComposer</c>, so the preview is the render), a
    /// multi-track edit owned by an <see cref="EditorSession"/> over the v2 <c>Project</c> loaded
    /// by <see cref="VideoEditPersistence.LoadOrCreate"/> (or, for a blank project started from
    /// the Video button, <see cref="VideoEditPersistence.LoadOrCreateBlank"/>), persisted through
    /// <see cref="EditorAutosave"/> as <c>videoedit.json</c> beside the session, and a Render
    /// button handing a snapshot of the edit to <see cref="VideoRenderManager"/>. Opened through
    /// <see cref="ShowSession"/> from the Recents page, or via the hidden dev args (see
    /// <see cref="TryHandleArgs"/>): <c>--video-edit file.mp4</c> (no session: persistence disabled,
    /// render output lands next to the file) and <c>--video-edit-session session.json</c> (one
    /// session, persisted as usual, kept out of Recents).
    ///
    /// There is one time domain now: the project's output timeline, which the timeline control,
    /// the readout and the player's transport all speak directly (the v1 source/timeline split —
    /// <c>EditTimeMap</c> — is gone). The session is the single mutation funnel: the timeline,
    /// the property inspector (<see cref="Inspector"/>) and the overlay gizmo all write through
    /// it, and this window reacts to <see cref="EditorSession.ProjectChanged"/> by handing the
    /// player a fresh snapshot.
    /// </summary>
    public partial class VideoEditorWindow : SystemThemedWindow, IMediaKeyTarget
    {
        public const string ArgName = "--video-edit";

        /// <summary>The hidden harness that opens a session's <c>session.json</c> directly (see
        /// <see cref="TryHandleArgs"/>).</summary>
        public const string SessionArgName = "--video-edit-session";

        // Also the width a panel that has never been dragged opens at, so raising it widens
        // the panel for everyone rather than only for new configurations.
        private const double SidebarMinWidth = 300;
        private const double SidebarMaxWidth = 600;

        /// <summary>How long a text card or image lands on the timeline — long enough to see and
        /// to grab an edge of, and trimmable from there.</summary>
        private const long AddedItemDurationTicks = 5 * TimeSpan.TicksPerSecond;

        /// <summary>The name a blank video project carries in Recents, to tell it apart from the
        /// "Screen Recording" rows a recording makes.</summary>
        public const string BlankProjectName = "Video Project";

        private readonly SessionInfo _session; // null in --video-edit dev mode
        private readonly string _videoPath; // null for a blank project (there is no recording)
        private readonly string _editDocPath; // null when persistence is disabled (--video-edit)
        private readonly string _fallbackSessionName; // the top bar's title when the session has no name
        private readonly bool _exitOnClose; // the dev harnesses bypass the tray lifetime entirely

#if DEBUG
        private string _stateDumpPath; // --e2e-state
        private EditorStateDump _stateDump;
#endif

        private CompositionPlayer _player;
        private EditorSession _editor;
        private EditorAutosave _autosave;
        private AiAnalysisManager _analysis; // generates the AI sidecars the edit asks for
        private TimelinePreviewProvider _preview; // filmstrips + waveforms for the timeline rows
        private bool _scrubbing;
        private bool _wasPlayingBeforeScrub;
        private bool _sidebarVisible;
        private bool _playerFailedShown; // the status overlay currently shows a player failure
        private bool _playerUpdatePending; // an edit arrived while the player was Opening — re-applied on Ready
        private bool _emptyEditShown; // the status overlay currently shows the empty-edit notice
        private bool _closing;
        // item count at the last RefreshTimelineCollapse, so a new item can open a collapsed
        // timeline; -1 until the first refresh, which treats an occupied timeline as an arrival.
        private int _timelineItemCount = -1;
        // add-speed's CanExecute, recomputed from the playhead (see RefreshAddSpeedButton); null
        // until the first refresh, so that one always lands.
        private bool? _canAddSpeed;

        // the session's debounced persistence: the session hands ScheduleSave its write callback,
        // this timer runs the latest one 500ms after the last edit (flushed on close).
        private DispatcherTimer _saveDebounce;
        private Action _pendingSave;

        // the render currently reflected on btnRender's progress ring. A Recents session tracks
        // the edited entry's ActiveRender (the manager owns the run — the window may close during
        // it); the dev harnesses run a JobRunner of their own.
        private SessionInfo _renderSession;
        private VideoRender _trackedRender;
        private JobRunner _devRunner;
        private bool _devRenderRunning;

        // the Render flyout's rows in display order — the list the arrow keys walk. Built once in
        // InitRenderPopup; the rows themselves live in the XAML.
        private List<Button> _renderRows;

        // the user presets' rows as RebuildUserPresetRows made them, in display order
        private readonly List<(RenderUserPreset Preset, Button Row, Avalonia.Controls.Shapes.Path Check)> _userPresetRows =
            new List<(RenderUserPreset, Button, Avalonia.Controls.Shapes.Path)>();

        private const string RenderTooltip = "Render edited video";
        private const string CancelRenderTooltip = "Cancel render";

        /// <summary>The speeds the transport's picker offers. Audio follows the speed with its
        /// pitch shifted (no time stretching), as in any player's speed menu.</summary>
        private static readonly double[] PlaybackRates = { 0.25, 0.5, 1.0, 1.5, 2.0, 4.0 };

        private readonly List<MenuItem> _speedItems = new List<MenuItem>();
        private double _playbackRate = 1.0; // survives player rebuilds (see OpenPlayerAsync)

        // the slider level the mute button will restore. 0 means "nothing to restore" (the user
        // reached zero by dragging, not the button) — unmute opens fully.
        private double _volumeBeforeMute;

        // the top bar's resolution picker: rebuilt from the project on every change (the native
        // entry follows the media, and a Custom… size has to join the list), so the flag keeps that
        // refresh from reading back as a user pick.
        private List<AspectRatioOption> _aspectRatioOptions = new List<AspectRatioOption>();
        private bool _syncingAspectRatio;

        // the sidebar's ColumnDefinition (contentGrid column 3). Avalonia's XAML compiler does not
        // emit a field for an x:Named ColumnDefinition, so reach it through the named grid.
        private ColumnDefinition SidebarColumn => contentGrid.ColumnDefinitions[3];

        private static SettingsVideoEditor Settings => SettingsRoot.Current?.VideoEditor;

        private static SettingsEditor EditorSettings => SettingsRoot.Current?.Editor;

        public RelayCommand CommandPlayPause { get; }
        public RelayCommand CommandStepBack { get; }
        public RelayCommand CommandStepForward { get; }
        public RelayCommand CommandJumpStart { get; }
        public RelayCommand CommandJumpEnd { get; }
        public RelayCommand CommandSplit { get; }

        /// <summary>Ctrl+X: the selected clips, copied and deleted.</summary>
        public RelayCommand CommandCut { get; }

        /// <summary>Ctrl+C: the selected clips, and only those.</summary>
        public RelayCommand CommandCopy { get; }

        /// <summary>Ctrl+V: what was copied, at the playhead.</summary>
        public RelayCommand CommandPaste { get; }

        /// <summary>Ctrl+A: every clip.</summary>
        public RelayCommand CommandSelectAll { get; }

        /// <summary>Ctrl+G: the rows holding selected clips, as one group.</summary>
        public RelayCommand CommandGroupTracks { get; }

        /// <summary>Ctrl+Shift+G: the rows holding selected clips, out of their groups.</summary>
        public RelayCommand CommandUngroupTracks { get; }
        public RelayCommand CommandUndo { get; }
        public RelayCommand CommandRedo { get; }

        public string UndoTip => $"Undo ({CommandUndo.Gesture.ForApp()})";

        public string RedoTip => $"Redo ({CommandRedo.Gesture.ForApp()})";

        public RelayCommand CommandAddText { get; }
        public RelayCommand CommandAddImage { get; }
        public RelayCommand CommandAddBackground { get; }
        public RelayCommand CommandAddObscure { get; }
        public RelayCommand CommandAddShape { get; }
        public RelayCommand CommandAddZoomEffect { get; }
        public RelayCommand CommandAddSpeedEffect { get; }
        public RelayCommand CommandAddCursorTrack { get; }
        public RelayCommand CommandAddKeyboardTrack { get; }
        public RelayCommand CommandImportMedia { get; }
        public RelayCommand CommandImportAudio { get; }
        public RelayCommand CommandRender { get; }

        /// <summary>The property sidebar's view model. Created eagerly (before the session exists)
        /// so the XAML can bind to it once and never re-resolve; <see cref="StartPlaybackAsync"/>
        /// hands it the session.</summary>
        public SelectedItemViewModel Inspector { get; } = new SelectedItemViewModel();

        // satisfies the XAML compiler's runtime-loader check (AVLN3001); an editor is only ever
        // constructed through ShowSession / TryHandleArgs.
        [Obsolete("Runtime-loader signature only — use VideoEditorWindow.ShowSession.", error: true)]
        public VideoEditorWindow()
        {
            throw new NotSupportedException("VideoEditorWindow requires a video file.");
        }

        private VideoEditorWindow(SessionInfo session, string videoPath, bool exitOnClose)
        {
            _session = session;
            _videoPath = videoPath;
            _exitOnClose = exitOnClose;
            if (session != null)
                _editDocPath = Path.Combine(Path.GetDirectoryName(session.FilePath), VideoEditPersistence.FileName);

            CommandPlayPause = new RelayCommand { Executed = _ => TogglePlayPause(), Text = "Play/Pause" };
            CommandStepBack = new RelayCommand { Executed = _ => StepFrame(-1), Text = "Previous frame" };
            CommandStepForward = new RelayCommand { Executed = _ => StepFrame(1), Text = "Next frame" };
            CommandJumpStart = new RelayCommand { Executed = _ => JumpToStart(), Text = "Jump to start" };
            CommandJumpEnd = new RelayCommand { Executed = _ => JumpToEnd(), Text = "Jump to end" };
            CommandSplit = new RelayCommand { Executed = _ => SplitAtPlayhead(), Text = "_Split Every Track at Playhead", Gesture = TimelineSurface.SplitGesture };
            CommandCut = new RelayCommand
            {
                Executed = _ => _editor?.CutItems(_editor.SelectedItemIds),
                CanExecute = _ => _editor is { CanCut: true, SelectedItemIds.Count: > 0 },
                Text = "Cu_t",
                Gesture = TimelineSurface.CutGesture,
            };
            CommandCopy = new RelayCommand
            {
                Executed = _ => _editor?.CopyItems(_editor.SelectedItemIds),
                CanExecute = _ => _editor is { SelectedItemIds.Count: > 0 },
                Text = "_Copy",
                Gesture = TimelineSurface.CopyGesture,
            };
            CommandPaste = new RelayCommand
            {
                Executed = _ => _editor?.PasteAt(Math.Max(0, timeline.Position.Ticks)),
                CanExecute = _ => _editor is { CanPaste: true },
                Text = "_Paste",
                Gesture = TimelineSurface.PasteGesture,
            };
            CommandSelectAll = new RelayCommand
            {
                Executed = _ => _editor?.SelectMany(_editor.Project.Items.Select(i => i.Id)),
                Text = "Select _All Clips",
                Gesture = new SimpleKeyGesture(Key.A, KeyModifiers.Control),
            };
            CommandGroupTracks = new RelayCommand
            {
                Executed = _ => _editor?.GroupTracks(_editor.SelectedTrackIds),
                CanExecute = _ => _editor != null && _editor.CanGroupTracks(_editor.SelectedTrackIds),
                Text = "_Group Tracks",
                Gesture = TimelineSurface.GroupGesture,
            };
            CommandUngroupTracks = new RelayCommand
            {
                Executed = _ => _editor?.UngroupTracks(_editor.SelectedTrackIds),
                CanExecute = _ => _editor != null && _editor.CanUngroupTracks(_editor.SelectedTrackIds),
                Text = "Un_group Tracks",
                Gesture = TimelineSurface.UngroupGesture,
            };
            CommandUndo = new RelayCommand
            {
                Executed = _ => Undo(),
                CanExecute = _ => _editor is { CanUndo: true },
                Text = "_Undo",
                Gesture = new SimpleKeyGesture(Key.Z, KeyModifiers.Control),
            };
            CommandRedo = new RelayCommand
            {
                Executed = _ => Redo(),
                CanExecute = _ => _editor is { CanRedo: true },
                Text = "_Redo",
                Gesture = new SimpleKeyGesture(Key.Y, KeyModifiers.Control),
            };
            CommandAddText = new RelayCommand { Executed = _ => AddText(), Text = "Add _Text" };
            CommandAddImage = new RelayCommand { Executed = _ => _ = AddImageAsync(), Text = "Add _Image" };
            CommandAddBackground = new RelayCommand { Executed = _ => AddBackground(), Text = "Add _Background" };
            CommandAddObscure = new RelayCommand { Executed = _ => AddObscure(), Text = "Add _Obscure" };
            CommandAddShape = new RelayCommand { Executed = _ => AddShape(), Text = "Add S_hape" };
            CommandAddZoomEffect = new RelayCommand { Executed = _ => AddZoomEffect(), Text = "Add _Zoom" };
            CommandAddSpeedEffect = new RelayCommand
            {
                Executed = _ => AddSpeedEffect(),
                CanExecute = _ => _canAddSpeed == true,
                Text = "Add _Speed",
            };
            CommandAddCursorTrack = new RelayCommand
            {
                Executed = _ => AddCursorTrack(),
                CanExecute = _ => _editor is { CanAddCursorTrack: true },
                Text = "Add _Cursor Track",
            };
            CommandAddKeyboardTrack = new RelayCommand
            {
                Executed = _ => AddKeyboardTrack(),
                CanExecute = _ => _editor is { CanAddKeyboardTrack: true },
                Text = "Add _Keyboard Track",
            };
            CommandImportMedia = new RelayCommand
            {
                Executed = _ => _ = ImportMediaAsync("Import media", MediaFileTypes.AnyMedia),
                Text = "_Import Media",
            };
            CommandImportAudio = new RelayCommand
            {
                Executed = _ => _ = ImportMediaAsync("Import audio", MediaFileTypes.Audio),
                Text = "Import _Audio",
            };
            CommandRender = new RelayCommand { Executed = _ => RenderClicked(), Text = "_Render" };

            DataContext = this;

            InitializeComponent();

            ApplyChrome();
            ApplyToolbarOverflow();
            ApplyPreviewChecker();
            ActualThemeVariantChanged += (_, _) => ApplyPreviewChecker();
            EditorSettings.PropertyChanged += OnEditorSettingChanged;
            Closed += (_, _) => EditorSettings.PropertyChanged -= OnEditorSettingChanged;

            // Under the extended client area (macOS) this bar IS the title bar.
            EnableTitleBarDrag(TopBar);

            // and the traffic lights ride the same bar, centred in it rather than tucked into the
            // window's corner above it.
            CenterMacTrafficLightsIn(TopBar);

            // the browsers' col-resize (bars + arrows), not the plain SizeWestEast — which
            // GridSplitter assigns to its own Cursor on attach, so the custom cursor has to sit
            // on the template's panel, where the innermost non-null cursor wins
            sidebarSplitter.TemplateApplied += (_, e) =>
            {
                if (e.NameScope.Find("splitterZone") is InputElement zone)
                    zone.Cursor = DragCursors.ColResize;
            };
            // …and on the splitter itself (after its own attach-time assignment), because a drag
            // in progress captures the pointer and shows the captured control's cursor
            sidebarSplitter.AttachedToVisualTree += (_, _) => sidebarSplitter.Cursor = DragCursors.ColResize;

            // Modifier-carrying command gestures become Window.KeyBindings; bare gestures
            // (Space/Left/Right/Delete/Home/End) are routed by the tunnel KeyDown handler below.
            // Escape is handled there only to leave crop mode when no drag is in flight — the
            // timeline surface and gizmo keep it for canceling a drag in progress.
            AddCommandKeyBinding(CommandSplit, mutatesProject: true);
            AddCommandKeyBinding(CommandCut, mutatesProject: true);
            AddCommandKeyBinding(CommandCopy, mutatesProject: false);
            AddCommandKeyBinding(CommandPaste, mutatesProject: true);
            AddCommandKeyBinding(CommandSelectAll, mutatesProject: false);
            AddCommandKeyBinding(CommandGroupTracks, mutatesProject: true);
            AddCommandKeyBinding(CommandUngroupTracks, mutatesProject: true);
            AddCommandKeyBinding(CommandUndo, mutatesProject: true);
            AddCommandKeyBinding(CommandRedo, mutatesProject: true,
                extraGesture: new SimpleKeyGesture(Key.Z, KeyModifiers.Control | KeyModifiers.Shift));
            AddHandler(KeyDownEvent, OnTunnelKeyDown, RoutingStrategies.Tunnel);

            // dropping files in from Explorer/Finder (DragDrop.AllowDrop is set on the window in
            // XAML and inherits down the tree). handledEventsToo: a child that consumed the drag
            // for its own purposes — a TextBox offered text — did not consume the files in it.
            AddHandler(DragDrop.DragOverEvent, OnDragOverFiles, RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(DragDrop.DropEvent, OnDropFiles, RoutingStrategies.Bubble, handledEventsToo: true);

            // media keys (opt-in, Settings ▸ Recording ▸ Composition) drive the transport only
            // while this window has focus — the hook behind them is global, so it is held no
            // longer than that. See MediaKeyTransport.
            Activated += (_, _) => MediaKeyTransport.SetTarget(this);
            Deactivated += (_, _) => MediaKeyTransport.ReleaseTarget(this);

            timeline.ScrubStarted += Timeline_ScrubStarted;
            timeline.Scrubbed += Timeline_Scrubbed;
            timeline.ScrubCompleted += Timeline_ScrubCompleted;
            timeline.StatusChanged += Timeline_StatusChanged;

            // the inspector owns crop mode and the Unlocked (free-resize) aspect tile; the
            // preview's gizmo follows both
            Inspector.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SelectedItemViewModel.CropModeActive))
                    preview.Gizmo.CropMode = Inspector.CropModeActive;
                else if (e.PropertyName == nameof(SelectedItemViewModel.CropDrawActive))
                    SyncCropDraw();
                else if (e.PropertyName == nameof(SelectedItemViewModel.AspectUnlocked))
                    preview.Gizmo.FreeResize = Inspector.AspectUnlocked;
            };

            // a finished crop drag lands in the inspector, which owns the write and the mode
            preview.CropDraw.Drawn += (_, result) => Inspector.ApplyDrawnCrop(result);

            btnMute.Click += (_, _) => ToggleMute();
            btnTimelineCollapse.Click += (_, _) => ToggleTimelineVisible();

            // preview volume is per-session and always opens wide open, like a video player's:
            // it attenuates our own samples only (see NAudioSink.Volume), so there is nothing
            // here the user could have left turned down on the system.
            volumeSlider.Value = 1.0;
            volumeSlider.PropertyChanged += (_, e) =>
            {
                if (e.Property != RangeBase.ValueProperty)
                    return;

                if (_player != null)
                    _player.Volume = volumeSlider.Value;

                // any audible volume ends the muted state, however it was reached — a later
                // mute stores THIS value, not one from before.
                if (volumeSlider.Value > 0)
                    _volumeBeforeMute = 0;

                UpdateMuteIcon();
            };
            UpdateMuteIcon();

            BuildSpeedMenu();
            InitRenderPopup();
            InitVoiceRecorder();

            InitCustomizePopup();
            RebuildToolStrip();

            ddAspectRatio.PropertyChanged += AspectRatio_PropertyChanged;

            // the zoom readout is derived, not set: the preview owns the letterbox math and
            // reports what it landed on (a resize, a Fit toggle or a resolution change all move it).
            preview.ZoomChanged += (_, _) => UpdateZoomReadout();
            UpdateZoomReadout();

            // the properties panel opens itself on the first selection (see AutoShowSidebar)
            ApplySidebarVisible(false);

            _fallbackSessionName = !String.IsNullOrEmpty(videoPath) ? Path.GetFileName(videoPath) : BlankProjectName;

            // the star and rename act on a Recents entry, so they only exist when there is one: a
            // dev-mode window opened straight onto a file (--video-edit) has no session to star.
            if (_session != null)
                _session.PropertyChanged += Session_PropertyChanged;
            else
                btnStar.IsVisible = btnRename.IsVisible = false;

            SyncStarButton();
            SyncSessionName();
            renamePopup.FallbackFocus = preview;

            RestoreWindowBounds();

            Opened += VideoEditorWindow_Opened;

            // the timeline decides whether to compact its video rows from the height it and the
            // preview split: the whole editor less the tool bar and the transport bar
            rootGrid.SizeChanged += (_, _) => UpdateTimelineSharedHeight();
            TopBar.SizeChanged += (_, _) => UpdateTimelineSharedHeight();
            transportBar.SizeChanged += (_, _) => UpdateTimelineSharedHeight();
            Closing += VideoEditorWindow_Closing;
        }

        // ====================================================================
        // Entry points
        // ====================================================================

        /// <summary>Opens (or focuses) the editor for a recording session. Falls back to the OS
        /// video player with a notice when in-process playback is unavailable.</summary>
        public static void ShowSession(SessionInfo session) => ShowSession(session, restoring: false);

        /// <summary><see cref="ShowSession(SessionInfo)"/> for a request from outside the app
        /// ("Edit with Prisc" forwarded from a second process): the window is forced to the
        /// foreground, which a plain Activate loses to the foreground lock.</summary>
        internal static void ShowSessionInFront(SessionInfo session) =>
            ShowSession(session, restoring: false, forceForeground: true);

        /// <summary>Reopens an editor that was still open when Prisc last went down without the
        /// user closing it (see <see cref="App.KeepOpenEditorsOnExit"/>) — in the background, like
        /// the image editor's restored windows. The stale marker is dropped first: an editor that
        /// does open writes a fresh one, and one that can no longer open (recording gone, video
        /// editing switched off) must not keep the session pinned against cleanup forever.</summary>
        internal static void RestoreSession(SessionInfo session)
        {
            session.OpenEditor = null;
            ShowSession(session, restoring: true);
        }

        private static void ShowSession(SessionInfo session, bool restoring, bool forceForeground = false)
        {
            if (session == null)
                return;

            // a rendered entry is an *output* — editing it means reopening the project it was
            // rendered from (the recording session and its videoedit.json), not starting a fresh
            // edit over the flattened mp4. Resolved before the check below, because the output
            // itself is never editable: only the project behind it is.
            if (!String.IsNullOrEmpty(session.EditSourceVideoPath))
            {
                session = SessionManager.Current.Sessions.FirstOrDefault(s =>
                    String.IsNullOrEmpty(s.EditSourceVideoPath) && s.CanEditVideo &&
                    String.Equals(s.RenderSourceKey, session.EditSourceVideoPath, StringComparison.OrdinalIgnoreCase));
            }

            if (session == null || !session.CanEditVideo)
                return;

            // check if there is already a window open with this session in it
            var openWnd = GetOpenEditors().FirstOrDefault(w => ReferenceEquals(w._session, session));
            if (openWnd != null)
            {
                if (openWnd.WindowState == WindowState.Minimized)
                    openWnd.WindowState = WindowState.Normal;
                openWnd.Activate();
                if (forceForeground)
                    WindowNativeExtensions.ForceForeground(openWnd);
                return;
            }

            if (session.IsRecordingMissing)
            {
                _ = NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    "The recording could not be found. It may have been moved or deleted.",
                    "Can't edit the video");
                return;
            }

            var videoPath = session.IsVideoProject ? null : session.VideoPath;
            if (!FFmpegLoader.TryInitialize(FFmpegLoader.FindBesideRecorder))
            {
                // no in-app playback available — hand the file to the OS player so the user still
                // sees their recording, and say why the editor did not open. A project has no file
                // to fall back to; it just cannot be opened here.
                if (!String.IsNullOrEmpty(videoPath))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(videoPath) { UseShellExecute = true });
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Failed to shell-open video: " + ex.Message);
                    }
                }

                _ = NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    UnavailableMessage(playerFallback: !String.IsNullOrEmpty(videoPath)),
                    "Can't edit the video");
                return;
            }

            var wnd = new VideoEditorWindow(session, videoPath, exitOnClose: false);
            if (restoring)
            {
                wnd.ShowActivated = false;
                wnd.Show();
                return;
            }

            wnd.Show();
            wnd.Activate();
            if (forceForeground)
                WindowNativeExtensions.ForceForeground(wnd);
        }

        /// <summary>Closes every editor open on <paramref name="session"/>, which flushes its
        /// edit and disposes the decoders holding its media open. Returns whether there was one.
        /// Used before a render replaces a file this session reads (see
        /// <see cref="VideoRenderManager"/>), which then reopens it.</summary>
        internal static bool CloseFor(SessionInfo session)
        {
            var open = GetOpenEditors().Where(w => ReferenceEquals(w._session, session)).ToList();
            foreach (var wnd in open)
                wnd.Close();
            return open.Count > 0;
        }

        /// <summary>
        /// Opens a <b>blank</b> video project: a new session that owns nothing but the
        /// <c>videoedit.json</c> in its own directory, on an empty canvas the user imports media
        /// into. It is a Recents row like any other edit from the moment it exists, so it reopens
        /// through <see cref="ShowSession"/> — and one the user closes without putting anything in
        /// is discarded again (see <see cref="DiscardEmptyProject"/>).
        /// </summary>
        public static void ShowBlankProject()
        {
            if (!FFmpegLoader.TryInitialize(FFmpegLoader.FindBesideRecorder))
            {
                _ = NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                    UnavailableMessage(playerFallback: false), "Can't open the video editor");
                return;
            }

            SessionInfo session;
            try
            {
                session = SessionManager.Current.CreateNewSession();
                session.Name = BlankProjectName;
                session.IsVideoProject = true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to create a video project: " + ex);
                SentryConfig.CaptureHandled(ex, "videoeditor.new-project");
                _ = NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, ex.Message,
                    "Can't open the video editor");
                return;
            }

            var wnd = new VideoEditorWindow(session, null, exitOnClose: false);
            wnd.Show();
            wnd.Activate();
            // opened from the tray menu or the New Video Editor hotkey, and Activate alone loses to
            // the foreground lock after a hotkey: the window turns active on its own thread but
            // stays behind the app in front.
            WindowNativeExtensions.ForceForeground(wnd);
        }

        /// <summary>Why the editor did not open, in the one wording both entry points use. The only
        /// way to get here now is a missing FFmpeg — the engine itself (decode, the Metal/D3D12
        /// compositor, CoreAudio/WASAPI, the AI effects) runs on every desktop platform.</summary>
        private static string UnavailableMessage(bool playerFallback)
        {
            return $"The built-in video editor is not available ({FFmpegLoader.FailureReason})."
                   + (playerFallback ? " The recording has been opened in your default video player instead." : "");
        }

        /// <summary>Returns true (and takes over startup) when args request a hidden dev editor. Must
        /// run before the single-instance mutex, exactly like the --video-spike harness.
        /// <list type="bullet">
        /// <item><c>--video-edit file.mp4</c> opens an arbitrary file with NO session: persistence
        /// disabled, render output next to the file.</item>
        /// <item><c>--video-edit-session session.json</c> opens one session's file with persistence
        /// on, for testing the save and load paths. It writes to that directory (its
        /// <c>videoedit.json</c>, and the OpenEditor marker in <c>session.json</c>), so point it at a
        /// throwaway copy. The session stays out of <see cref="SessionManager"/> (see
        /// <see cref="IsRecentsSession"/>).</item>
        /// </list>
        /// Either flag with nothing to open exits 1 with an error on stderr (see
        /// <see cref="EditorHarnessArgs.OpenSession"/>), and so does a window that goes on to fail
        /// loading (see <see cref="ShowOpenFailure"/>), so a driver never mistakes it for a result.
        /// Debug builds also take <c>--e2e-state path</c> (see <see cref="EditorStateDump"/>).</summary>
        public static bool TryHandleArgs(string[] args)
        {
            VideoEditorWindow window;
            if (EditorHarnessArgs.Has(args, SessionArgName))
            {
                var session = EditorHarnessArgs.OpenSession(EditorHarnessArgs.ValueOf(args, SessionArgName), out var problem);
                if (session == null)
                    ExitHarness($"{SessionArgName}: {problem}");

                window = new VideoEditorWindow(session, session.IsVideoProject ? null : session.VideoPath, exitOnClose: true);
            }
            else if (EditorHarnessArgs.Has(args, ArgName))
            {
                var filePath = EditorHarnessArgs.ValueOf(args, ArgName);
                if (filePath == null)
                    ExitHarness($"{ArgName}: no file was named");

                window = new VideoEditorWindow(null, Path.GetFullPath(filePath), exitOnClose: true);
            }
            else
            {
                return false;
            }

#if DEBUG
            window._stateDumpPath = EditorHarnessArgs.ValueOf(args, EditorStateDump.ArgName);
#endif
            window.Show();
            return true;
        }

        /// <summary>Ends a harness process that has nothing to show. A harness with no window, or one
        /// showing only an error, would hang: only closing the window exits it.</summary>
        private static void ExitHarness(string problem)
        {
            Console.Error.WriteLine(problem);
            Console.Error.Flush();
            Environment.Exit(1);
        }

        /// <summary>The recording, the edit or the player on them could not be opened, on load or on
        /// a later rebuild: says so in the window, or, in a harness, on stderr with exit 1. A state
        /// file written before this does not make the run a result.</summary>
        private void ShowOpenFailure(string message)
        {
            if (_exitOnClose)
                ExitHarness(message);

            ShowStatus(message);
        }

        /// <summary>Whether a video editor window is open on <paramref name="session"/>. The
        /// session's OpenEditor marker says the same while the window is up, but it also survives
        /// an unrequested exit (to be restored on start), so this is the check for "the user is
        /// working on it right now".</summary>
        internal static bool IsOpenFor(SessionInfo session) =>
            GetOpenEditors().Any(w => ReferenceEquals(w._session, session));

        internal static IEnumerable<VideoEditorWindow> GetOpenEditors()
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                return desktop.Windows.OfType<VideoEditorWindow>();
            return Enumerable.Empty<VideoEditorWindow>();
        }

        // ====================================================================
        // Session + playback
        // ====================================================================

        private async void VideoEditorWindow_Opened(object sender, EventArgs e)
        {
            // marks the session open — what reopens it after an unrequested exit (session restore),
            // and what keeps Recents' delete and the retention sweep off it meanwhile.
            if (_session != null)
                _session.OpenEditor = new SessionOpenEditor { IsVideoEditor = true };

            // poster first: the session's preview frame fills the letterbox until the first
            // decoded frame replaces it.
            var poster = _session?.PreviewImgPath;
            if (!String.IsNullOrEmpty(poster) && File.Exists(poster))
            {
                try { preview.PosterImage.Source = new Bitmap(poster); }
                catch {; }
            }

            // a window opened onto a recording whose previous render is still running shows that
            // render on the button immediately.
            if (IsRecentsSession)
            {
                var existing = VideoRenderManager.FindExisting(_session);
                if (existing?.ActiveRender != null)
                    TrackRenderSession(existing);
            }

            await StartPlaybackAsync();
        }

        private async Task StartPlaybackAsync()
        {
            if (!FFmpegLoader.TryInitialize(FFmpegLoader.FindBesideRecorder))
            {
                ShowOpenFailure("Video playback unavailable: " + FFmpegLoader.FailureReason);
                return;
            }

            Project project;
            if (IsProjectEdit)
            {
                // no recording to probe: the project is whatever this session saved last, or an
                // empty one on the default canvas.
                try
                {
                    project = VideoEditPersistence.LoadOrCreateBlank(_editDocPath);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Video project load failed: " + ex);
                    SentryConfig.CaptureHandled(ex, "videoeditor.open");
                    ShowOpenFailure("Could not open this project: " + ex.Message);
                    return;
                }
            }
            else
            {
                ShowStatus("Loading video…");

                // probe first: the project (or the saved edit's reconciliation against the real file)
                // is built from it.
                MediaProbeResult probe;
                try
                {
                    probe = await Task.Run(() => MediaProbe.ProbeDetailed(_videoPath));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Video editor probe failed: " + ex);
                    SentryConfig.CaptureHandled(ex, "videoeditor.open");
                    ShowOpenFailure("Could not open the video: " + ex.Message);
                    return;
                }

                if (_closing)
                    return;

                if (probe.VideoStreams == null || probe.VideoStreams.Count == 0)
                {
                    ShowOpenFailure("This file has no video track to edit.");
                    return;
                }

                try
                {
                    // the session's recorder report names the audio rows a fresh edit creates ("Microphone"
                    // rather than "Audio 2") and classifies the video streams (which is the webcam, which
                    // the cursor box); the probe still decides which rows there are — less the ones
                    // a fresh build finds silent, which means decoding them, so the load runs off
                    // the UI thread. The session is read here first: its accessors belong to this
                    // thread (see SessionProjectBuilder).
                    var audioTrackNames = AudioTrackLabels.From(_session?.AudioTracks);
                    var hints = RecordingTrackHints.From(_session);
                    var editDocPath = _editDocPath;
                    var videoPath = _videoPath;
                    project = await Task.Run(() => VideoEditPersistence.LoadOrCreate(editDocPath, videoPath, probe,
                        audioTrackNames, hints, AudioSilenceScan.FindSilentStreams));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Video editor load failed: " + ex);
                    SentryConfig.CaptureHandled(ex, "videoeditor.open");
                    ShowOpenFailure("Could not open the video: " + ex.Message);
                    return;
                }
            }

            // the window may have been closed while the project was being loaded, and closing an
            // empty project deletes its directory — nothing below may write into it after that.
            if (_closing)
                return;

            _autosave = _editDocPath != null ? new EditorAutosave(_editDocPath) : null;
            _editor = new EditorSession(project, _autosave, ScheduleSave);

            // Before anything listens: a relink/remove/skip here is an ordinary session mutation,
            // and the ProjectChanged handler would open a player on a project the user is still
            // deciding about (and then be handed a second one below).
            await ResolveMissingSourcesAsync();
            if (_closing)
                return;

            _editor.ProjectChanged += Editor_ProjectChanged;
            _editor.HistoryChanged += (_, _) =>
            {
                CommandUndo.RaiseCanExecuteChanged();
                CommandRedo.RaiseCanExecuteChanged();
                RefreshAddSpeedButton();
                RefreshInputOverlayButtons();
            };
            _editor.SelectionChanged += Editor_SelectionChanged;
            CommandUndo.RaiseCanExecuteChanged();
            CommandRedo.RaiseCanExecuteChanged();
            RefreshAddSpeedButton();
            RefreshInputOverlayButtons();
            RefreshVoiceRecordEnabled(); // a project to record into now exists

            Inspector.Session = _editor;
            timeline.Session = _editor;

            // AI sidecar generation (denoise wavs, person mattes) follows the edit from here on;
            // the inspector's status rows read it, and a finished sidecar refreshes the preview
            // (Analysis_SidecarCompleted). --video-edit has no session directory, so the manager
            // reports Unavailable there rather than generating into nowhere.
            _analysis = new AiAnalysisManager(_editor, SidecarCacheDir);
            _analysis.SidecarCompleted += Analysis_SidecarCompleted;
            _analysis.JobFailed += Analysis_JobFailed;
            Inspector.Analysis = _analysis;

            // Filmstrips and waveforms decode on their own contexts, behind playback. Waveforms are
            // cached beside videoedit.json; --video-edit has no session directory and analyzes in
            // memory (_editDocPath is null there).
            _preview = new TimelinePreviewProvider(_editor,
                _editDocPath != null ? Path.GetDirectoryName(_editDocPath) : null);
            // waveforms are queued before the first paint can queue any filmstrip work: the shared
            // decode thread runs one item at a time, and audio rows must not draw flat lines while
            // a whole-file keyframe pass (queued first only because video rows paint first) runs.
            _preview.Prime();
            timeline.PreviewProvider = _preview;
            timeline.Position = TimeSpan.Zero;

            // the preview follows the session itself: the gizmo it hosts is placed from the
            // selected item's own transform on every project/selection/playhead change.
            preview.Session = _editor;
            preview.SetVideo(new Size(project.Output.WidthPx, project.Output.HeightPx));

            // aspect ratio only: the duration lives on the transport readout, beside the playhead,
            // and the frame rate is a render choice (the render dialog's Frame rate row).
            RefreshAspectRatioPicker();
            RefreshTimelineCollapse();

#if DEBUG
            if (_stateDumpPath != null)
                _stateDump = new EditorStateDump(_stateDumpPath, this, timeline, _editor);
#endif

            if (_editor.DurationTicks <= 0)
            {
                // a blank project, or a saved edit that keeps nothing — nothing to compose or
                // play either way. The player opens lazily (Editor_ProjectChanged) once an import,
                // an edit or an undo puts material on the timeline.
                ShowEmptyEditStatus();
                return;
            }

            await OpenPlayerAsync();
        }

        /// <summary>Offers the missing-media dialog when the edit references files that are no
        /// longer where it left them (see <see cref="MissingMediaDialog"/>). Best-effort: a failure
        /// here must cost the prompt, never the edit — the render's own guard still refuses to run
        /// on an edit whose media is missing.</summary>
        private async Task ResolveMissingSourcesAsync()
        {
            try
            {
                await MissingMediaDialog.ShowAsync(this, _editor);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Missing media dialog failed: " + ex);
                SentryConfig.CaptureHandled(ex, "videoeditor.missing-media");
            }
        }

        /// <summary>Creates the player and opens it on a snapshot of the current project.</summary>
        private async Task OpenPlayerAsync()
        {
            var snapshot = _editor.SnapshotForPlayer();
            preview.SetProject(snapshot);

            _player = new CompositionPlayer(a => Dispatcher.UIThread.Post(a));
            _player.Volume = volumeSlider.Value;
            // set before the open so the clock starts scaled; a voice take in progress pins the
            // preview to 1x whatever the picker says (see StartVoiceRecording)
            _player.PlaybackRate = IsVoiceRecording ? 1.0 : _playbackRate;
            _player.PositionChanged += Player_PositionChanged;
            _player.StateChanged += Player_StateChanged;
            preview.AttachPlayer(_player);

            try
            {
                // preview decodes at display resolution, not at output resolution (proxy
                // behavior); the composer scales the rest of the way. The sidecar directory is
                // where the denoise/matte files land (beside videoedit.json) — null under
                // --video-edit, which plays every stream raw.
                await _player.OpenAsync(snapshot, new VideoOpenOptions
                {
                    MaxPresentHeight = 1080,
                    SidecarCacheDir = SidecarCacheDir,
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Video editor open failed: " + ex);
                SentryConfig.CaptureHandled(ex, "videoeditor.open");
                ShowOpenFailure("Could not open the video: " + ex.Message);
                return;
            }

            if (_closing)
                return; // closed while opening; Closing already disposed the player

            _playerFailedShown = false; // the notice may belong to a failed instance just replaced
            HideStatus();
            UpdatePositionReadout(TimeSpan.Zero);
            UpdatePlayPauseButton();
        }

        /// <summary>Where the AI sidecars live: beside <c>videoedit.json</c>, like the waveform
        /// cache. Null under --video-edit (no session directory), which disables them.</summary>
        private string SidecarCacheDir =>
            _editDocPath != null ? Path.GetDirectoryName(_editDocPath) : null;

        /// <summary>True when this window is editing a <b>project</b> — a composition of imported
        /// media with no recording behind it — rather than an edit of one recording. It decides
        /// what is loaded at open, where a render is written, and the wording of everything that
        /// would otherwise talk about "the recording".</summary>
        private bool IsProjectEdit => _videoPath == null;

        /// <summary>True when <see cref="_session"/> is one of the app's own Recents rows, so its
        /// renders and its deletion go through <see cref="VideoRenderManager"/> and
        /// <see cref="SessionManager"/>. False for <c>--video-edit-session</c>: first touching
        /// <c>SessionManager.Current</c> loads the whole sessions folder and runs the retention sweep,
        /// which has no place in a throwaway process that runs ahead of the single-instance mutex,
        /// and a render would add a row to the real Recents and walk to a main window that was never
        /// opened. That harness renders as <c>--video-edit</c> does, beside what it edits.</summary>
        private bool IsRecentsSession => _session != null && !_exitOnClose;

        /// <summary>The edited (output) timeline length — the one duration the timeline, the
        /// readout and the render all measure against.</summary>
        private TimeSpan Duration => TimeSpan.FromTicks(_editor?.DurationTicks ?? 0);

        /// <summary>True once a project is open and the transport is usable.</summary>
        private bool PlayerReady =>
            _player != null && _player.State is PlayerState.Paused or PlayerState.Playing or PlayerState.Ended;

        /// <summary>
        /// The one reaction to every committed (or previewed) session change: hand the player and
        /// the preview a fresh snapshot — never the live instance, the player retains the
        /// reference and reads it from background rebuild threads. A change that keeps the stream
        /// set is an atomic mapping swap inside the player; one that changes it (track
        /// hidden/muted, undo across such an edit) rebuilds pipelines on a background task, which
        /// this awaits before refreshing the shown frame. Structural changes additionally re-seek
        /// a paused player so the frame on screen matches the new model.
        /// </summary>
        private async void Editor_ProjectChanged(object sender, ProjectChangedEventArgs e)
        {
            if (_closing || _editor == null)
                return;

            // a finished voice take asks for the playhead on its clip's end (see StopVoiceTake);
            // taken here, on the change the finish raises, so no later change can inherit it
            var seekOverrideTicks = _seekAfterTakeTicks;
            _seekAfterTakeTicks = null;

            UpdatePositionReadout(_player?.Position ?? TimeSpan.Zero);

            // the canvas size is editable (and undoable), so the letterbox and the picker follow
            // the model on every change rather than only at open.
            var output = _editor.Project.Output;
            preview.SetVideo(new Size(output.WidthPx, output.HeightPx));
            RefreshAspectRatioPicker();
            RefreshAddSpeedButton();
            RefreshInputOverlayButtons();
            RefreshTimelineCollapse();

            if (_editor.DurationTicks <= 0)
            {
                // an empty project is a legal (undoable) state, but there is nothing to compose:
                // the player keeps its last playable project and the overlay says why.
                ShowEmptyEditStatus();
                return;
            }

            if (_emptyEditShown)
            {
                _emptyEditShown = false;
                if (!_playerFailedShown)
                    HideStatus();
            }

            if (_player == null)
            {
                // the edit was empty when the window opened; material just came back.
                await OpenPlayerAsync();
                return;
            }

            if (_player.State == PlayerState.Failed)
            {
                // UpdateProject rejects a Failed player (it throws), so healing means a fresh
                // one: tear the failed instance down and re-open it on the current snapshot.
                _playerUpdatePending = false;
                preview.AttachPlayer(null);
                _player.Dispose();
                _player = null;
                await OpenPlayerAsync();
                return;
            }

            var positionTicks = Math.Clamp(seekOverrideTicks ?? _player.Position.Ticks, 0, _editor.DurationTicks);
            var snapshot = _editor.SnapshotForPlayer();
            preview.SetProject(snapshot);

            if (!PlayerReady)
            {
                // Opening: the timeline is live while the file loads, and the player is about to
                // finish priming on a pre-edit snapshot. Player_StateChanged re-applies the
                // dropped update once the transport is usable.
                _playerUpdatePending = true;
                return;
            }

            _playerUpdatePending = false;
            var update = _player.UpdateProject(snapshot);
            if (!update.IsCompleted)
            {
                // stream set changed: the rebuild runs on a background task. A failed rebuild
                // does not fault the task — it lands the player in Failed, which
                // Player_StateChanged surfaces; PlayerReady turns false below.
                try
                {
                    await update;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Video editor project update failed: " + ex);
                    return;
                }

                if (_closing || !PlayerReady)
                    return;
            }

            // the update just rebuilt the player's warp, so repaint the readout with the fresh
            // output duration — the early repaint above ran against the pre-update snapshot, and
            // Preview (mid-gesture) changes never get the re-seek below to repair it.
            UpdatePositionReadout(_player.Position);

            // Any committed edit while paused: re-seek so the decoded frame matches the new
            // mapping (the frame source is hold-last and no tick runs while paused — a trim that
            // pulled the playhead's material away would otherwise keep the stale frame on screen)
            // and the playhead/readout are clamped into the new duration. Preview (mid-gesture)
            // changes are excluded so a drag stays cheap; Playing is excluded because the next
            // tick's seam check re-syncs anyway, and seeking on every change would stutter.
            if (e.Kind != ProjectChangeKind.Preview && _player.State != PlayerState.Playing)
                _ = _player.SeekAsync(TimeSpan.FromTicks(positionTicks), SeekMode.Exact);
        }

        /// <summary>A sidecar just finished generating: push a fresh snapshot through the normal
        /// structural-update path so the player adopts the new file — the model is unchanged, so
        /// this reaches the player directly rather than minting a fake session mutation (which
        /// would pollute undo). The same re-entry <see cref="Player_StateChanged"/> uses for a
        /// deferred update.</summary>
        private void Analysis_SidecarCompleted(object sender, EventArgs e)
        {
            if (_closing)
                return;

            // the timeline's audio rows draw the denoised peaks once a sidecar exists, so the
            // waveforms it already analyzed for these streams are now stale too.
            _preview?.InvalidateDenoise();
            Editor_ProjectChanged(this, new ProjectChangedEventArgs(ProjectChangeKind.Structural, this));
        }

        /// <summary>A generation run threw. The status row only has room for "Analysis failed", so
        /// the exception message — which for a child-process failure names the exit code and
        /// carries its stderr tail — gets a dialog. Raised once per run: the Failed state is
        /// sticky, so this cannot loop.</summary>
        private void Analysis_JobFailed(object sender, AiJobFailedEventArgs e)
        {
            if (_closing)
                return;

            var what = e.Key.Kind == AiSidecarKind.Denoise ? "Speech enhancer" : "Background matting";
            _ = NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Error,
                $"{what} analysis failed.\n\n{e.Detail}",
                "AI analysis failed");
        }

        private void ShowEmptyEditStatus()
        {
            _emptyEditShown = true;
            ShowStatus(IsProjectEdit
                ? "Nothing on the timeline yet — import media, or add a text card, to start this video."
                : "This edit keeps nothing of the recording. Undo, or add material back, to preview it.");
        }

        private void Player_PositionChanged(object sender, EventArgs e)
        {
            if (_player == null || _closing)
                return;

            var position = _player.Position;
            if (!_scrubbing)
                timeline.Position = position;
            UpdatePositionReadout(position);
        }

        private void Player_StateChanged(object sender, PlayerState state)
        {
            UpdatePlayPauseButton();

            // follow the playhead only while playing — while paused the user owns the scroll
            timeline.FollowPlayhead = state == PlayerState.Playing;

            // A failed live rebuild (an edit while the source file went away, decoder init
            // failure) surfaces here as the Failed state rather than as an exception on the UI
            // thread. A failed player cannot take updates, so the next committed edit replaces it
            // with a fresh one (Editor_ProjectChanged); hide the notice if that heals.
            if (state == PlayerState.Failed)
            {
                _playerFailedShown = true;
                var reason = _player?.LastError?.Message;
                ShowStatus("Video playback failed" + (String.IsNullOrEmpty(reason) ? "." : ": " + reason));
            }
            else if (_playerFailedShown && state is PlayerState.Paused or PlayerState.Playing)
            {
                _playerFailedShown = false;
                HideStatus();
            }

            // an edit that arrived while the player was still Opening was never pushed
            // (UpdateProject rejects a not-yet-open player) — push it now that the transport can
            // take one. Structural so a paused player also re-seeks onto the new mapping; the
            // handler recomputes the snapshot from the session, so re-entering it is safe.
            if (_playerUpdatePending && !_closing && PlayerReady && _editor is { DurationTicks: > 0 })
            {
                _playerUpdatePending = false;
                Editor_ProjectChanged(this, new ProjectChangedEventArgs(ProjectChangeKind.Structural, this));
            }
        }

        private void TogglePlayPause()
        {
            // a take in progress owns the transport: pausing it is stopping the take (Space, the
            // play/pause button and the media key all mean "stop" then), and the countdown before
            // one is not interrupted by a stray Space.
            if (IsVoiceRecording)
            {
                StopVoiceTake();
                return;
            }

            if (IsVoiceCountingDown || IsVoiceFinishPending || !PlayerReady)
                return;

            if (_player.State == PlayerState.Playing)
                _player.Pause();
            else
                _player.Play(); // rewinds automatically from Ended
        }

        void IMediaKeyTarget.MediaPlayPause() => TogglePlayPause();

        void IMediaKeyTarget.MediaStepFrame(int direction) => StepFrame(direction);

        private void StepFrame(int direction)
        {
            if (!PlayerReady)
                return;

            if (_player.State == PlayerState.Playing)
                _player.Pause();

            _ = _player.StepFrameAsync(direction);
        }

        /// <summary>Playhead to the first frame. Playback is left running — the same as the Home
        /// key, which these buttons mirror.</summary>
        private void JumpToStart() => SeekTo(0);

        /// <summary>Playhead to the end of the timeline (the whole project's, so text or images
        /// running past the last video frame are included).</summary>
        private void JumpToEnd() => SeekTo(_editor?.DurationTicks ?? 0);

        private void SeekTo(long ticks)
        {
            if (!PlayerReady)
                return;

            _ = _player.SeekAsync(TimeSpan.FromTicks(ticks), SeekMode.Exact);
        }

        private void Timeline_ScrubStarted(object sender, EventArgs e)
        {
            // the take starts where the playhead stood when Record was pressed; moving it during
            // the countdown would put the take somewhere else, so the countdown is dropped instead
            if (IsVoiceCountingDown)
                CancelVoiceCountdown();

            _scrubbing = true;
            _wasPlayingBeforeScrub = _player?.State == PlayerState.Playing;
            _player?.Pause();
        }

        private void Timeline_Scrubbed(object sender, long ticks)
        {
            UpdatePositionReadout(TimeSpan.FromTicks(ticks));
            if (PlayerReady)
                _ = _player.SeekAsync(TimeSpan.FromTicks(ticks), SeekMode.Fast);
        }

        private void Timeline_ScrubCompleted(object sender, long ticks)
        {
            _scrubbing = false;
            _ = FinishScrubAsync(ticks);
        }

        /// <summary>The transport bar's status text: what the timeline has to say right now, nothing
        /// when it has nothing.</summary>
        private void Timeline_StatusChanged(object sender, string text)
        {
            txtTimelineStatus.Text = text;
            txtTimelineStatus.IsVisible = text != null;
            // the whole message, for a window too narrow for it to fit in two lines
            ToolTip.SetTip(txtTimelineStatus, text);
        }

        private async Task FinishScrubAsync(long ticks)
        {
            if (!PlayerReady)
                return;

            try
            {
                await _player.SeekAsync(TimeSpan.FromTicks(ticks), SeekMode.Exact);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Scrub seek failed: " + ex.Message);
            }

            if (_wasPlayingBeforeScrub && !_closing)
                _player?.Play();
        }

        // ====================================================================
        // Edit commands
        // ====================================================================

        private void SplitAtPlayhead()
        {
            if (_editor == null || _editor.IsGestureActive)
                return;

            timeline.SplitAtPlayhead();
        }

        private void Undo()
        {
            // a drag in progress owns the model (a gesture is open); history is off-limits. So
            // does a voice take: its ghost sits on a row an undo could take away underneath it.
            // The key binding's gate says this too; menu items reach here without it.
            if (_editor == null || _editor.IsGestureActive || _editor.IsVoiceTakeActive)
                return;

            _editor.Undo();
        }

        private void Redo()
        {
            if (_editor == null || _editor.IsGestureActive || _editor.IsVoiceTakeActive)
                return;

            _editor.Redo();
        }

        /// <summary>Where the toolbar's add/import puts new material: the playhead, clamped into
        /// the timeline (an empty project puts everything at the origin).</summary>
        private long PlayheadTicks =>
            Math.Clamp(timeline.Position.Ticks, 0, Math.Max(0, _editor?.DurationTicks ?? 0));

        /// <summary>True when the toolbar may add to the project. A gesture in progress owns the
        /// model — an add would ride the drag as an un-undoable preview.</summary>
        private bool CanAddToProject => _editor is { IsGestureActive: false } && !_closing;

        /// <summary>Adds a text card at the playhead and puts the user in the field its words live
        /// in — a card reading "Title" is not the point, typing over it is.</summary>
        private void AddText()
        {
            if (!CanAddToProject)
                return;

            var item = _editor.AddText(PlayheadTicks, AddedItemDurationTicks);
            if (item == null)
                return;

            RevealNewItem(item);

            SidebarVisible = true;
            // after the layout pass that the sidebar's own arrange runs in: a control that is not
            // yet effectively visible cannot take focus.
            Dispatcher.UIThread.Post(() => inspectorPanel.FocusText(), DispatcherPriority.Input);
        }

        /// <summary>Adds an obscure box at the playhead, centered and on the frontmost free row, so
        /// it hides everything under it from the first frame; the user drags it over what needs
        /// hiding.</summary>
        private void AddObscure()
        {
            if (!CanAddToProject)
                return;

            var item = _editor.AddObscure(PlayheadTicks, AddedItemDurationTicks);
            if (item != null)
                RevealNewItem(item);
        }

        /// <summary>Adds a rectangle outline at the playhead, centered on the frontmost free row:
        /// the most common annotation, and the inspector's picker turns it into any other shape
        /// in place.</summary>
        private void AddShape()
        {
            if (!CanAddToProject)
                return;

            var item = _editor.AddShape(PlayheadTicks, AddedItemDurationTicks);
            if (item != null)
                RevealNewItem(item);
        }

        private async Task AddImageAsync()
        {
            if (!CanAddToProject)
                return;

            var picked = await NiceDialog.ShowSelectFilesDialog(this, "Add image",
                filter: new[] { MediaFileTypes.Images, FilePickerFileTypes.All });
            if (picked is not { Length: > 0 } || !CanAddToProject)
                return;

            // the image picker takes GIFs (see MediaFileTypes), and an animated one added through
            // it is still an animated one: it goes down the same probe-and-route path the import
            // button uses, so it plays rather than freezing on frame one.
            if (MediaFileTypes.IsGif(picked[0]))
            {
                var (created, error) = await TryAddFileAsync(picked[0]);
                if (error != null)
                    await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning, error, "Can't add this file");
                else if (created.Count > 0)
                    RevealNewItem(created[0]);
                return;
            }

            var item = _editor.AddImage(picked[0], PlayheadTicks, AddedItemDurationTicks);
            if (item != null)
                RevealNewItem(item);
        }

        /// <summary>Adds a wallpaper on a fresh row behind the picture. Unlike the image button
        /// there is no file to pick and no playhead to respect: a backdrop that started halfway
        /// through the video would be a mistake every time, so it is laid across the whole project
        /// and trimmed afterwards if that is really what was wanted. Every press adds another one,
        /// each in front of the last but still behind everything else, so the newest is the one
        /// that can be seen.</summary>
        private void AddBackground()
        {
            if (!CanAddToProject)
                return;

            // an empty edit has no duration to span, so the backdrop takes the same five seconds
            // every other add uses and is stretched later with the material that arrives after it.
            // An item spanning exactly [0, duration) does not extend the project: GetDurationTicks
            // counts the same items, so this is a fixed point rather than a feedback loop.
            var duration = Math.Max(_editor.DurationTicks, AddedItemDurationTicks);
            var item = _editor.AddBackground(0, duration);
            if (item != null)
                RevealNewItem(item);
        }

        /// <summary>Adds a zoom effect at the playhead — always a new zoom row above the video
        /// block, so stacking zooms is adding another one.</summary>
        private void AddZoomEffect()
        {
            if (!CanAddToProject)
                return;

            var item = _editor.AddZoomEffect(PlayheadTicks, AddedItemDurationTicks);
            if (item != null)
                RevealNewItem(item);
        }

        /// <summary>Adds a speed-change item at the playhead, on the one pinned Speed row (created
        /// on first use, then shared by every later speed change). The session may refuse (null):
        /// the playhead is inside an existing speed item, or the gap it stands in is too small to
        /// hold anything — the same two cases <see cref="RefreshAddSpeedButton"/> disables the
        /// button for.</summary>
        private void AddSpeedEffect()
        {
            if (!CanAddToProject)
                return;

            var item = _editor.AddSpeedEffect(PlayheadTicks, AddedItemDurationTicks);
            if (item != null)
                RevealNewItem(item);
        }

        /// <summary>
        /// The add-speed button follows the <i>playhead</i>, not just the project: the Speed row is
        /// unique but carries any number of items, so the button is live wherever the playhead
        /// stands in a free stretch of that row and disabled only over an existing speed item (or a
        /// gap too small to hold one). Called on every project/history change and on every position
        /// change — hence the cached state, which keeps a playing timeline from re-raising
        /// CanExecuteChanged sixty times a second.
        /// </summary>
        private void RefreshAddSpeedButton()
        {
            var can = _editor != null && !_closing && _editor.CanAddSpeedEffect(PlayheadTicks);
            if (_canAddSpeed == can)
                return;

            _canAddSpeed = can;
            CommandAddSpeedEffect.RaiseCanExecuteChanged();
            tipAddSpeed.DisabledReason = can
                ? null
                : "The playhead is inside an existing speed change. Move it to a free stretch of the Speed row to add another.";
        }

        /// <summary>Adds a cursor overlay row — one per recording, for the first recording that can
        /// take one, mirroring its screen segments. The session refuses (null) when none can, which
        /// is also what the button's CanExecute reads.</summary>
        private void AddCursorTrack()
        {
            if (!CanAddToProject)
                return;

            var item = _editor.AddCursorTrack();
            if (item != null)
                RevealNewItem(item);
        }

        /// <summary>The keystroke overlay's counterpart of <see cref="AddCursorTrack"/>.</summary>
        private void AddKeyboardTrack()
        {
            if (!CanAddToProject)
                return;

            var item = _editor.AddKeyboardTrack();
            if (item != null)
                RevealNewItem(item);
        }

        /// <summary>The two input-overlay buttons on the same terms as
        /// <see cref="RefreshAddSpeedButton"/>: one row per recording, and only offered at all for a
        /// recording that captured input, so the tip's footer says which of the two reasons the
        /// button is disabled for (and clears when it is enabled). Called from the same
        /// project/history change sites (an undo can create or remove either row).</summary>
        private void RefreshInputOverlayButtons()
        {
            CommandAddCursorTrack.RaiseCanExecuteChanged();
            CommandAddKeyboardTrack.RaiseCanExecuteChanged();

            var hasCapture = _editor is { HasInputCapture: true };
            tipAddCursor.DisabledReason = !hasCapture
                ? "This recording has no input capture data, which the cursor overlay needs."
                : _editor is { CanAddCursorTrack: false }
                    ? "Every recording on the timeline already has a Cursor row. Edit the existing row instead."
                    : null;
            tipAddKeyboard.DisabledReason = !hasCapture
                ? "This recording has no input capture data, which the keystroke overlay needs."
                : _editor is { CanAddKeyboardTrack: false }
                    ? "Every recording on the timeline already has a Keys row. Edit the existing row instead."
                    : null;
        }

        /// <summary>Imports an external file as an overlay: probed off the UI thread (the same
        /// probe the recording itself goes through), then handed to the session, which builds the
        /// source, its rows and its items in one undo entry. The import-media and import-audio
        /// buttons are this one flow with a different picker title and filter — a video container
        /// picked through either maps the same streams.</summary>
        private async Task ImportMediaAsync(string title, FilePickerFileType filter)
        {
            if (!CanAddToProject)
                return;

            var picked = await NiceDialog.ShowSelectFilesDialog(this, title,
                filter: new[] { filter, FilePickerFileTypes.All });
            if (picked is not { Length: > 0 } || _closing)
                return;

            var (created, error) = await TryAddFileAsync(picked[0]);
            if (error != null)
            {
                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning, error, "Can't import this file");
                return;
            }

            if (created.Count > 0)
                RevealNewItem(created[0]);
        }

        /// <summary>The probe-and-add half of <see cref="ImportMediaAsync"/>, shared with the
        /// file-drop path: returns the created items, or a message saying why there are none — the
        /// picker flow raises that as a modal, the drop flow as a toast. An empty result with no
        /// message is a window that closed (or a gesture that started) mid-probe: the caller has
        /// nothing to say about that.
        ///
        /// <para>A GIF is routed by what the probe found rather than by its extension (see
        /// <see cref="MediaFileTypes"/>): a single-frame one becomes an image item, because
        /// importing it as media would leave a frame-long sliver on the timeline that nobody can
        /// grab, while an animated one is imported as a source like any other video.</para>
        /// </summary>
        private async Task<(IReadOnlyList<Item> created, string error)> TryAddFileAsync(string path)
        {
            MediaProbeResult probe;
            IReadOnlyCollection<int> silentAudioStreams;
            try
            {
                // the silence scan rides with the probe: same thread, same "reading the file"
                // moment, and a live stream answers within its first chunk of audio.
                (probe, silentAudioStreams) = await Task.Run(() =>
                {
                    var result = MediaProbe.ProbeDetailed(path);
                    return (result, AudioSilenceScan.FindSilentStreams(path, result.AudioStreams));
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Import probe failed: " + ex);
                return (Array.Empty<Item>(), "That file could not be read: " + ex.Message);
            }

            if (!CanAddToProject)
                return (Array.Empty<Item>(), null);

            if (MediaFileTypes.IsGif(path) && MediaFileTypes.IsSingleFrame(probe))
            {
                var still = _editor.AddImage(path, PlayheadTicks, AddedItemDurationTicks);
                return (still != null ? new[] { still } : Array.Empty<Item>(), null);
            }

            var created = _editor.ImportMedia(path, probe, PlayheadTicks, silentAudioStreams);
            if (created.Count == 0)
                return (created, "That file has no video or audio track to import.");

            return (created, null);
        }

        // ====================================================================
        // File drops (Explorer/Finder)
        // ====================================================================

        /// <summary>Any drag carrying files gets the copy cursor, including files this editor
        /// cannot import: refusing the drop outright would leave the user dragging at a window that
        /// says nothing about why. The drop itself sorts them out and says so.</summary>
        private void OnDragOverFiles(object sender, DragEventArgs e)
        {
            if (FileDrop.GetLocalPaths(e).Count == 0)
                return;

            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }

        private void OnDropFiles(object sender, DragEventArgs e)
        {
            var paths = FileDrop.GetLocalPaths(e);
            if (paths.Count == 0)
                return;

            e.Handled = true;
            _ = AddDroppedFilesAsync(paths);
        }

        /// <summary>Adds dropped files at the playhead — images as image items, video, audio and
        /// GIFs through the same probe+import the Import button runs — one file at a time, in drop
        /// order, so a multi-file drop stacks its rows the way importing them one after another
        /// would (and leaves one undo entry per file, not one for the batch). Whatever the editor
        /// can't take is reported in a single toast at the end rather than a modal per file.</summary>
        private async Task AddDroppedFilesAsync(IReadOnlyList<string> paths)
        {
            Item revealed = null;
            string firstError = null;
            var failed = 0;

            foreach (var path in paths)
            {
                if (!CanAddToProject)
                    break;

                // media first: a .gif answers to both tests (see MediaFileTypes), and the probe
                // behind the media path is what tells an animated one from a still — the image
                // path would freeze every GIF on its first frame.
                if (MediaFileTypes.IsMedia(path))
                {
                    var (created, error) = await TryAddFileAsync(path);
                    if (created.Count > 0)
                        revealed = created[0];
                    else if (error != null)
                    {
                        firstError ??= error;
                        failed++;
                    }
                }
                else if (MediaFileTypes.IsImage(path))
                {
                    var item = _editor.AddImage(path, PlayheadTicks, AddedItemDurationTicks);
                    if (item != null)
                        revealed = item;
                    else
                        failed++;
                }
                else
                {
                    firstError ??= "That file could not be added. The editor takes images, video and audio files.";
                    failed++;
                }
            }

            if (revealed != null && CanAddToProject)
                RevealNewItem(revealed);

            if (failed == 0)
                return;

            Toast.Show(this, failed == 1
                ? firstError ?? "That file could not be added."
                : failed + " files could not be added.", NotificationType.Error);
        }

        /// <summary>Selects what was just created and scrolls it into view — an add the user cannot
        /// see, on a row they then have to find, reads as an add that did not happen. (Selecting is
        /// also what opens the properties panel the first time.)</summary>
        private void RevealNewItem(Item item)
        {
            _editor.Select(item.Id);
            timeline.EnsureVisible(item.TimelineStartTicks, item.DurationTicks);
        }

        /// <summary>True when a text field owns the keyboard. Modifier gestures reach their commands
        /// as window <see cref="Window.KeyBindings"/>, which are dispatched ahead of the tunnel
        /// handler's TextBox guard, so <see cref="AddCommandKeyBinding"/> gates on this: undoing (or
        /// splitting) the whole project out from under someone typing an inspector value is never
        /// what they meant, and the text box keeps its own history.</summary>
        private bool IsTextEditorFocused() => FocusManager?.GetFocusedElement() is TextBox;

        // ====================================================================
        // Keyboard
        // ====================================================================

        /// <summary>Binds the command's gesture, and <paramref name="extraGesture"/> when it has a
        /// second one, through the one gate (see <see cref="GatedKeyCommand"/>).</summary>
        private void AddCommandKeyBinding(RelayCommand command, bool mutatesProject, SimpleKeyGesture extraGesture = null)
        {
            var gated = new GatedKeyCommand(command, () => GatedKeyCommand.Allows(IsTextEditorFocused(), mutatesProject,
                _editor is { IsGestureActive: true }, _editor is { IsVoiceTakeActive: true }));

            AddKeyBinding(gated, command.Gesture);
            if (extraGesture != null)
                AddKeyBinding(gated, extraGesture);
        }

        private void AddKeyBinding(ICommand command, SimpleKeyGesture gesture)
        {
            KeyBindings.Add(new KeyBinding { Command = command, Gesture = gesture.ToKeyGesture() });

            // macOS: every Ctrl gesture is also registered with Meta, so ⌘Z/⌘Y/⌘K work (§2.4). In
            // addition rather than instead: Ctrl+Z still works from a Windows keyboard or muscle memory.
            var forApp = gesture.ForApp();
            if (!forApp.Equals(gesture))
                KeyBindings.Add(new KeyBinding { Command = command, Gesture = forApp.ToKeyGesture() });
        }

        /// <summary>Follows the inspector's "Draw crop" toggle onto the preview. Entering the mode
        /// pauses playback (a crop is drawn on a still picture) and, when the playhead is not on
        /// the item, brings it to the item's first frame so there is something to draw on.</summary>
        private void SyncCropDraw()
        {
            var item = Inspector.CropDrawActive ? _editor?.SoleSelectedItem : null;
            preview.CropDrawItemId = item?.Id ?? Guid.Empty;
            if (item == null)
                return;

            if (_player?.State == PlayerState.Playing)
                _player.Pause();

            long position = preview.PositionTicks;
            if (!item.Covers(position))
                SeekTo(item.TimelineStartTicks);

            // the drag surface takes the keyboard, so Escape reaches it (and this window) rather
            // than the toggle that was just clicked in the sidebar
            preview.CropDraw.Focus();
        }

        private void OnTunnelKeyDown(object sender, KeyEventArgs e)
        {
            // Escape leaves "Draw crop" from anywhere, putting the crop the item had back; a drag in
            // flight on the surface is dropped by the same press.
            if (e.Key == Key.Escape && Inspector.CropDrawActive && _editor?.IsGestureActive != true)
            {
                preview.CropDraw.Reset();
                Inspector.CropDrawActive = false;
                e.Handled = true;
                return;
            }

            // Escape leaves crop mode from anywhere — checked ahead of the guards below because
            // the crop toggle itself lives in the sidebar. A drag in progress keeps its own
            // Escape (the gizmo/timeline cancel the drag; a second press then exits the mode).
            if (e.Key == Key.Escape && Inspector.CropModeActive && _editor?.IsGestureActive != true)
            {
                Inspector.CropModeActive = false;
                e.Handled = true;
                return;
            }

            // Escape also ends a voice take from anywhere (the countdown is abandoned, a recording
            // is stopped and kept), on the same terms as crop mode. Space reaches the take through
            // TogglePlayPause below.
            if (e.Key == Key.Escape && IsVoiceTakeBusy && _editor?.IsGestureActive != true)
            {
                if (IsVoiceCountingDown)
                    CancelVoiceCountdown();
                else
                    StopVoiceTake();
                e.Handled = true;
                return;
            }

            if (e.Source is TextBox)
                return; // spinner edits own the keyboard

            // the properties panel's combos/checkboxes/radios need Space (their one activation
            // key) and are not transport surfaces — while focus is inside the sidebar the focused
            // control keeps the keys. A type-based guard would misfire: every toolbar button is a
            // ToolButton (a ToggleButton), and Space re-firing the last-clicked one is exactly
            // what the blanket swallow exists to prevent.
            if (e.Source is Visual v && sidebarBorder.IsVisualAncestorOf(v))
                return;

            if (e.KeyModifiers != KeyModifiers.None)
                return;

            switch (e.Key)
            {
                case Key.Space:
                    TogglePlayPause();
                    e.Handled = true;
                    return;
                case Key.Left:
                    StepFrame(-1);
                    e.Handled = true;
                    return;
                case Key.Right:
                    StepFrame(1);
                    e.Handled = true;
                    return;
                case Key.Delete:
                // the Mac keyboard's Delete key is a backspace: it arrives as Key.Back, and it is
                // the only delete key most Mac laptops have.
                case Key.Back:
                    if (timeline.DeleteSelection())
                        e.Handled = true;
                    return;
                case Key.Home:
                    JumpToStart();
                    e.Handled = true;
                    return;
                case Key.End:
                    JumpToEnd();
                    e.Handled = true;
                    return;
            }
        }

        // ====================================================================
        // Sidebar visibility + persistence scheduling
        // ====================================================================

        /// <summary>Toggles the right-hand properties sidebar. Per-window and transient like the
        /// image editor's layers sidebar — only its width is remembered. The panel is where a
        /// selection becomes editable, so the two are tied together: selecting anything opens it
        /// (<see cref="AutoShowSidebar"/>), and closing it from the toolbar drops the selection
        /// rather than leaving a selected item with no way to edit it.</summary>
        public bool SidebarVisible
        {
            get => _sidebarVisible;
            set
            {
                if (_sidebarVisible == value)
                    return;

                _sidebarVisible = value;
                ApplySidebarVisible(value);

                // clearing re-enters through Editor_SelectionChanged, which sees an empty
                // selection and leaves the now-hidden panel alone.
                if (!value)
                    _editor?.ClearSelection();
            }
        }

        /// <summary>Opens the properties panel whenever something is selected — the panel is where
        /// a selection becomes editable, so a selected item always has its properties in reach.
        /// Deselecting leaves the panel as it is (it says "Nothing selected"); only the toolbar
        /// toggle closes it, and that clears the selection with it.</summary>
        private void Editor_SelectionChanged(object sender, EventArgs e) => AutoShowSidebar();

        private void AutoShowSidebar()
        {
            if (_sidebarVisible || _closing || _editor is not { SelectedItemIds.Count: > 0 })
                return;

            _sidebarVisible = true;
            ApplySidebarVisible(true);
        }

        /// <summary>The editor is chrome around a picture, not a page of prose, so it takes the
        /// backdrop in the light theme too — the bars and the preview are the whole window, and
        /// neither is text the way a settings page is. Same call as the image editor's.</summary>
        protected override bool AllowMicaInLightTheme => true;

        // The legacy flat fill the compact chrome has always been painted with.
        private static readonly IBrush CompactChromeBrush = new SolidColorBrush(Color.FromRgb(0x53, 0x53, 0x53));

        // Holds the modern chrome's Foreground binding so switching back to Compact can drop it —
        // a plain assignment would sit underneath a live binding and never show.
        private IDisposable _foregroundBinding;

        /// <summary>The letterbox checker behind the preview, tinted for the surround it shows
        /// through — white over the dark one, black over the light. The image editor's canvas does
        /// the same thing in Prisc.Drawing.CheckeredBackground, for the same reason: the brush
        /// cannot be stated once in the markup because it depends on the variant.</summary>
        private void ApplyPreviewChecker()
        {
            previewChecker.Background = ActualThemeVariant == ThemeVariant.Light
                ? CheckerBrushes.CanvasLight
                : CheckerBrushes.Canvas;
        }

        private void OnEditorSettingChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or nameof(SettingsEditor.EditorLayout))
                ApplyChrome();
            if (e.PropertyName is null or nameof(SettingsEditor.EditorToolbarOverflow))
                ApplyToolbarOverflow();
        }

        private void ApplyToolbarOverflow()
        {
            ToolBar.HideOverflow = EditorSettings is { EditorToolbarOverflow: ToolbarOverflow.Hide };
        }

        /// <summary>
        /// Puts the chosen chrome's class on the root, which is what the sizes, radii and fills in
        /// VideoEditorWindow.axaml key off, and settles the one thing a style cannot say: whether
        /// the surface the two tool bars sit on paints at all. The modern bars ARE the window's own
        /// background showing through, so they paint nothing and the window supplies it — Mica
        /// where the compositor grants it, otherwise the theme's ApplicationBackgroundBrush, which
        /// SystemThemedWindow already keeps in step with the variant. The compact chrome is the
        /// legacy opaque grey, whatever the theme. See EditorWindow.ApplyChrome, which is the same
        /// method on the image editor.
        /// </summary>
        private void ApplyChrome()
        {
            if (rootGrid == null)
                return;

            var modern = EditorSettings is not { EditorLayout: EditorLayout.Compact };

            rootGrid.Classes.Set("modern", modern);
            rootGrid.Classes.Set("compact", !modern);
            rootGrid.Background = modern ? Brushes.Transparent : CompactChromeBrush;

            // Everything in the window inherits this. The compact chrome is hand-painted dark and
            // needs white on it; the modern bars are the window's own background and want the
            // theme's text colour — and so does every Semi and Ursa control in them, none of which
            // states a foreground of its own. The parts that are still dark slabs in both chromes
            // (transport bar, timeline, properties panel) pin white on themselves in the markup.
            // Set here rather than in the markup because a local value in the markup cannot be
            // restated by a chrome.
            _foregroundBinding?.Dispose();
            _foregroundBinding = null;

            if (modern)
                _foregroundBinding = this.Bind(ForegroundProperty, new DynamicResourceExtension("SemiColorText0"));
            else
                SetValue(ForegroundProperty, Brushes.White);
        }

        // ---- customizable tool strip ----------------------------------------------------

        /// <summary>One entry per button of the left strip that the user may hide or reorder. The
        /// buttons themselves stay in the XAML — they carry rich tips, commands and names the rest
        /// of the window reaches for — so customizing means re-ordering and detaching the controls
        /// that are already there, not generating new ones. Array order is the default order, and
        /// the key is what the settings file remembers.</summary>
        private (string Key, string Label, ToolButton Button)[] StripTools => new[]
        {
            ("ImportMedia", "Video", btnImportMedia),
            ("ImportAudio", "Audio", btnImportAudio),
            ("AddImage", "Image", btnAddImage),
            ("AddText", "Text", btnAddText),
            ("AddShape", "Shape", btnAddShape),
            ("AddObscure", "Obscure", btnAddObscure),
            ("AddZoom", "Zoom", btnAddZoom),
            ("AddSpeed", "Speed", btnAddSpeed),
            ("AddCursor", "Cursor", btnAddCursor),
            ("AddKeyboard", "Keyboard", btnAddKeyboard),
            ("Voice", "Voice-over", btnVoice),
            ("AddBackground", "Background", btnAddBackground),
        };

        private static readonly string[] StripToolKeys =
        {
            "ImportMedia", "ImportAudio", "AddImage", "AddText", "AddShape", "AddObscure",
            "AddZoom", "AddSpeed", "AddCursor", "AddKeyboard", "Voice", "AddBackground",
        };

        /// <summary>Puts the strip's buttons in the resolved order and leaves the hidden ones out
        /// of the panel entirely — a collapsed child would still be a row of the wrap panel's
        /// bookkeeping. Undo, redo and the customize button dock to the end and are never
        /// touched.</summary>
        private void RebuildToolStrip()
        {
            var order = ToolbarConfig.ResolveOrder(Settings?.ToolbarOrder, StripToolKeys);
            var hidden = ToolbarConfig.ResolveHidden(Settings?.HiddenTools, StripToolKeys);
            var tools = StripTools;

            foreach (var tool in tools)
                ToolBar.Children.Remove(tool.Button);

            var index = 0;
            foreach (var key in order)
            {
                if (hidden.Contains(key))
                    continue;

                var button = tools.FirstOrDefault(t => t.Key == key).Button;
                if (button != null)
                    ToolBar.Children.Insert(index++, button);
            }

            ToolBar.PinnedChild = tools.FirstOrDefault(t => t.Key == Settings?.PinnedOverflowTool).Button;

            // the voice recorder's overlay outlives its button: hiding the button while a take is
            // set up would otherwise leave the overlay on the preview with nothing to close it
            if (btnVoice.Parent == null && btnVoice.IsChecked == true)
                btnVoice.IsChecked = false;
        }

        /// <summary>Wires the shared customize flyout to this window: what the rows are, and what
        /// each change means here. The interaction itself is the control's.</summary>
        private void InitCustomizePopup()
        {
            customizePopup.FallbackFocus = preview;
            customizePopup.ItemsProvider = BuildCustomizeItems;

            customizePopup.VisibilityChanged += (_, e) => SetToolHidden(e.Key, !e.IsVisible);
            customizePopup.Moved += (_, e) => MoveTool(e.Keys, e.FromRow, e.ToRow);
            customizePopup.ResetOrderRequested += (_, _) => ResetToolOrder();
        }

        private IReadOnlyList<CustomizeToolbarItem> BuildCustomizeItems()
        {
            var order = ToolbarConfig.ResolveOrder(Settings?.ToolbarOrder, StripToolKeys);
            var hidden = ToolbarConfig.ResolveHidden(Settings?.HiddenTools, StripToolKeys);
            var tools = StripTools;

            return order
                .Select(key => tools.FirstOrDefault(t => t.Key == key))
                .Where(t => t.Button != null)
                .Select(t => new CustomizeToolbarItem(t.Key, t.Label, isVisible: !hidden.Contains(t.Key)))
                .ToList();
        }

        private void SetToolHidden(string key, bool hide)
        {
            if (Settings == null)
                return;

            var hidden = ToolbarConfig.ResolveHidden(Settings.HiddenTools, StripToolKeys);
            if (hide)
                hidden.Add(key);
            else
                hidden.Remove(key);

            Settings.HiddenTools = hidden.ToList();
            RebuildToolStrip();
            TrySaveSettings();
            // no flyout rebuild: the row order is unchanged, and the checkbox already shows the
            // new state — rebuilding would drop the keyboard focus that just toggled it
        }

        /// <summary>Moves the tool on flyout row <paramref name="fromRow"/> so that it ends up on
        /// row <paramref name="toRow"/> (both display indexes), and persists the new order.</summary>
        private void MoveTool(IReadOnlyList<string> keys, int fromRow, int toRow)
        {
            if (Settings == null || fromRow == toRow ||
                fromRow < 0 || toRow < 0 || fromRow >= keys.Count || toRow >= keys.Count)
                return;

            var shown = keys.ToList();
            var key = shown[fromRow];
            shown.RemoveAt(fromRow);
            shown.Insert(toRow, key);

            // The persisted order may carry keys this strip does not show; they keep their place.
            // The moved tool goes just ahead of whichever shown tool now follows it (or to the
            // end, when none does).
            var order = ToolbarConfig.ResolveOrder(Settings.ToolbarOrder, StripToolKeys).ToList();
            order.Remove(key);
            var insertAt = toRow + 1 < shown.Count ? order.IndexOf(shown[toRow + 1]) : order.Count;
            order.Insert(insertAt, key);

            Settings.ToolbarOrder = order.ToList();
            RebuildToolStrip();
            TrySaveSettings();
            customizePopup.Rebuild(focusKey: key);
        }

        private void ResetToolOrder()
        {
            if (Settings == null)
                return;

            Settings.ToolbarOrder = null;
            Settings.HiddenTools = null;
            Settings.PinnedOverflowTool = null;
            RebuildToolStrip();
            TrySaveSettings();
            customizePopup.Rebuild();
        }

        private void customize_Click(object sender, RoutedEventArgs e)
        {
            customizePopup.Open(btnCustomize);
        }

        /// <summary>Lists the tools the strip had to hide, and runs and pins the one picked: it
        /// keeps the strip's last slot from then on, whenever its own place is cut off.</summary>
        private void moreTools_Click(object sender, RoutedEventArgs e)
        {
            var order = ToolbarConfig.ResolveOrder(Settings?.ToolbarOrder, StripToolKeys);
            var tools = StripTools;
            var entries = order
                .Select(key => tools.FirstOrDefault(t => t.Key == key))
                .Where(t => t.Button != null)
                .Select(t => new ToolStripOverflowEntry(t.Key, t.Button, t.Label, null));

            ToolStripOverflowMenu.Show(ToolBar, btnMoreTools, entries, picked =>
            {
                picked.Button.PerformClick();
                if (Settings == null)
                    return;

                Settings.PinnedOverflowTool = picked.Key;
                ToolBar.PinnedChild = picked.Button;
                TrySaveSettings();
            });
        }

        private void ApplySidebarVisible(bool value)
        {
            sidebarBorder.IsVisible = value;
            sidebarSplitter.IsVisible = value;
            // the toggle binds two-way to SidebarVisible, but a plain CLR property on the window
            // raises no change notification — push the auto-show state onto the button by hand
            // (writing an unchanged value back through the binding is a no-op).
            btnInspector.IsChecked = value;

            // a pixel-width column reserves its space even when its content is collapsed; collapse
            // the column when hidden (Width AND MinWidth) and restore the persisted width shown.
            if (value)
            {
                SidebarColumn.MinWidth = SidebarMinWidth;
                SidebarColumn.Width = new GridLength(
                    Math.Clamp(Settings?.SidebarWidth ?? SidebarMinWidth, SidebarMinWidth, SidebarMaxWidth), GridUnitType.Pixel);
            }
            else
            {
                SidebarColumn.MinWidth = 0;
                SidebarColumn.Width = new GridLength(0, GridUnitType.Pixel);
            }
        }

        private void sidebarSplitter_DragCompleted(object sender, VectorEventArgs e)
        {
            UpdateSidebarWidthSetting();
            TrySaveSettings();
        }

        private void UpdateSidebarWidthSetting()
        {
            if (!_sidebarVisible || Settings == null)
                return;

            Settings.SidebarWidth = Math.Clamp(sidebarBorder.Bounds.Width, SidebarMinWidth, SidebarMaxWidth);
        }

        private static void TrySaveSettings()
        {
            try
            {
                if (SettingsRoot.Current != null)
                    SettingsService.Save(SettingsRoot.Current);
            }
            catch {; }
        }

        /// <summary>The session's save scheduler: debounces the session's write callback by 500ms
        /// of quiet (the session is latest-wins internally, so running only the newest callback is
        /// correct). The close path flushes through <see cref="EditorSession.FlushSave"/> instead.</summary>
        private void ScheduleSave(Action save)
        {
            if (_closing)
            {
                save();
                return;
            }

            _pendingSave = save;
            _saveDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
            {
                _saveDebounce.Stop();
                var pending = _pendingSave;
                _pendingSave = null;
                pending?.Invoke();
            });
            _saveDebounce.Stop();
            _saveDebounce.Start();
        }

        // ====================================================================
        // Render
        // ====================================================================

        private async void RenderClicked()
        {
            // while a render is in flight the button doubles as its cancel
            if (_trackedRender != null)
            {
                _trackedRender.Cancel();
                return;
            }

            if (_devRenderRunning)
            {
                var runner = _devRunner;
                if (runner != null)
                {
                    try { await runner.CancelAsync(); }
                    catch (Exception ex) { Debug.WriteLine("Dev render cancel failed: " + ex.Message); }
                }

                return;
            }

            if (_editor == null)
                return;

            if (_editor.DurationTicks <= 0)
            {
                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning,
                    IsProjectEdit
                        ? "There is nothing on the timeline to render — import media and try again."
                        : "This edit keeps nothing of the recording — undo, or add material back, and try again.",
                    "Can't render the video");
                return;
            }

            var missing = _editor.GetMissingSources();
            if (missing.Count > 0)
            {
                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning,
                    "A file this edit uses could not be found. It may have been moved or deleted:" +
                    Environment.NewLine + (String.IsNullOrEmpty(missing[0].Path) ? "(no path)" : missing[0].Path),
                    "Can't render the video");
                return;
            }

            // the pre-checks above run before the flyout opens, so it never offers a render that
            // would fail the moment it was picked.
            OpenRenderFlyout();
        }

        /// <summary>Wires the Render flyout once: the preset rows, keyboard focus on open (the
        /// button is opened with Enter as often as with a click), Up/Down between rows, Escape to
        /// close, and focus back on the Render button afterwards — the image editor's customize
        /// popup keyboard behaviour, which is the app's convention for a button flyout.</summary>
        private void InitRenderPopup()
        {
            RebuildUserPresetRows();

            btnPresetShare.Click += (_, _) => RenderPresetPicked(RenderPreset.Share);
            btnPresetBest.Click += (_, _) => RenderPresetPicked(RenderPreset.BestQuality);
            btnPresetSmall.Click += (_, _) => RenderPresetPicked(RenderPreset.SmallFile);
            btnRenderMore.Click += (_, _) =>
            {
                renderPopup.IsOpen = false;
                _ = ShowRenderOptionsAsync();
            };

            renderPopup.Opened += (_, _) => FocusRenderRow(RowForPreset(LastRenderPreset));

            // covers every close path, light dismiss included
            renderPopup.Closed += (_, _) =>
            {
                if (!_closing && btnRender.IsEffectivelyVisible)
                    btnRender.Focus(NavigationMethod.Tab);
            };

            // The popup lives in its own PopupRoot with its own focus scope, so this window's key
            // handlers never see keys pressed in it. Hook the root itself (it only exists while the
            // popup is open, hence on attach) so the arrows and Escape work whichever row has focus.
            TopLevel keyRoot = null;
            renderPopupRoot.AttachedToVisualTree += (_, _) =>
            {
                keyRoot = TopLevel.GetTopLevel(renderPopupRoot);
                keyRoot?.AddHandler(KeyDownEvent, RenderPopupRoot_KeyDown, RoutingStrategies.Tunnel);
            };
            renderPopupRoot.DetachedFromVisualTree += (_, _) =>
            {
                keyRoot?.RemoveHandler(KeyDownEvent, RenderPopupRoot_KeyDown);
                keyRoot = null;
            };
        }

        private void RenderPopupRoot_KeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Escape:
                    e.Handled = true;
                    renderPopup.IsOpen = false;
                    break;

                case Key.Down:
                case Key.Up:
                    e.Handled = true;
                    MoveRenderRowFocus(e.Key == Key.Down ? 1 : -1);
                    break;
            }
        }

        /// <summary>Opens the preset flyout under the Render button, with the check mark on the
        /// preset the last render used.</summary>
        private void OpenRenderFlyout()
        {
            // another editor window may have saved or deleted a preset since this one last opened
            RebuildUserPresetRows();
            SyncRenderPresetChecks();
            SyncRenderPresetCaptions();
            renderPopup.PlacementTarget = btnRender;
            renderPopup.IsOpen = true;
        }

        /// <summary>The built-in rows' captions, ending in the frame rate each would actually render
        /// this project at — "30 fps" for Share on a 30 fps recording, not the 60 it is capped to,
        /// which the project could never reach. Rebuilt on every open: an import or a relink can
        /// change the fastest clip.</summary>
        private void SyncRenderPresetCaptions()
        {
            captionPresetShare.Text = "Plays everywhere, sensible size · max 1080p · " + DescribeRenderFps(RenderPresets.MaxFpsOf(RenderPreset.Share));
            captionPresetBest.Text = "For YouTube or keeping a master · " + DescribeRenderFps(RenderPresets.MaxFpsOf(RenderPreset.BestQuality));
            captionPresetSmall.Text = "Fits chat upload limits · max 720p · " + DescribeRenderFps(RenderPresets.MaxFpsOf(RenderPreset.SmallFile));
        }

        /// <summary>"60 fps": the rate a render capped at <paramref name="maxFps"/> is encoded at
        /// for this project.</summary>
        private string DescribeRenderFps(int maxFps) =>
            RenderFrameRate.Describe(RenderFrameRate.Resolve(_editor?.Project, maxFps));

        /// <summary>The preset that will render when the flyout is opened and Enter is
        /// pressed — what was rendered last, defaulting to Share.</summary>
        private static RenderPreset LastRenderPreset => Settings?.LastRenderPreset ?? RenderPreset.Share;

        private void SyncRenderPresetChecks()
        {
            var last = LastRenderPreset;
            checkPresetShare.IsVisible = last == RenderPreset.Share;
            checkPresetBest.IsVisible = last == RenderPreset.BestQuality;
            checkPresetSmall.IsVisible = last == RenderPreset.SmallFile;
            // a custom render has no row of its own, so the mark (and the focus) go to the row that
            // would repeat it: the dialog.
            checkRenderMore.IsVisible = last == RenderPreset.Custom;

            var lastUser = LastUserPreset();
            foreach (var (preset, _, check) in _userPresetRows)
                check.IsVisible = ReferenceEquals(preset, lastUser);
        }

        private Button RowForPreset(RenderPreset preset) => preset switch
        {
            RenderPreset.BestQuality => btnPresetBest,
            RenderPreset.SmallFile => btnPresetSmall,
            RenderPreset.Custom => btnRenderMore,
            RenderPreset.User => _userPresetRows.FirstOrDefault(r => ReferenceEquals(r.Preset, LastUserPreset())).Row ?? btnPresetShare,
            _ => btnPresetShare,
        };

        private static List<RenderUserPreset> UserPresets => Settings?.RenderUserPresets ?? new List<RenderUserPreset>();

        /// <summary>The user preset the last render used, or null — also when it has since been
        /// deleted (from this window or another).</summary>
        private static RenderUserPreset LastUserPreset()
        {
            if (Settings?.LastRenderPreset != RenderPreset.User)
                return null;

            var id = Settings.LastUserRenderPresetId;
            return UserPresets.FirstOrDefault(p => p != null && p.Id == id);
        }

        /// <summary>Rebuilds the user presets' rows between the built-ins and "More options…":
        /// a separator, then per preset its name, "Created {date} · {fps}" under it, the last-used check
        /// mark and an X that deletes it. The arrow keys walk them with the built-in rows.</summary>
        private void RebuildUserPresetRows()
        {
            userPresetRows.Children.Clear();
            _userPresetRows.Clear();

            var presets = UserPresets.Where(p => p != null && !String.IsNullOrEmpty(p.Name)).ToList();
            if (presets.Count > 0)
            {
                userPresetRows.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(6, 5),
                    [!Border.BackgroundProperty] = new DynamicResourceExtension("SemiColorBorder"),
                });
            }

            var rowTheme = (ControlTheme)this.FindResource("ActionFlyoutRowTheme");
            var deleteTheme = (ControlTheme)this.FindResource("ActionFlyoutRowDeleteTheme");

            foreach (var preset in presets)
            {
                var caption = new TextBlock
                {
                    FontSize = 11,
                    Text = "Created " + preset.CreatedUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture) +
                           " · " + DescribeRenderFps(preset.MaxFps) +
                           (preset.DeleteSession ? " · deletes session" : ""),
                    TextWrapping = TextWrapping.Wrap,
                    [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("SemiColorText2"),
                };

                var check = new Avalonia.Controls.Shapes.Path
                {
                    Width = 11,
                    Height = 11,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Data = (Geometry)this.FindResource("IconCheckmark"),
                    Stretch = Stretch.Uniform,
                    IsVisible = false,
                    [!Avalonia.Controls.Shapes.Shape.FillProperty] = new DynamicResourceExtension("SemiColorPrimary"),
                };

                var delete = new Button
                {
                    Theme = deleteTheme,
                    Margin = new Thickness(6, 0, -4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Focusable = false,
                };
                ToolTip.SetTip(delete, "Delete preset");
                Grid.SetColumn(check, 1);
                Grid.SetColumn(delete, 2);

                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
                grid.Children.Add(new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { FontWeight = FontWeight.SemiBold, Text = preset.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                        caption,
                    },
                });
                grid.Children.Add(check);
                grid.Children.Add(delete);

                var row = new Button { Theme = rowTheme, Content = grid };
                row.Click += (_, _) => UserPresetPicked(preset);
                delete.Click += (_, e) =>
                {
                    // the X sits inside the row button: the row must not render as well
                    e.Handled = true;
                    DeleteUserPreset(preset);
                };

                userPresetRows.Children.Add(row);
                _userPresetRows.Add((preset, row, check));
            }

            _renderRows = new List<Button> { btnPresetShare, btnPresetBest, btnPresetSmall };
            _renderRows.AddRange(_userPresetRows.Select(r => r.Row));
            _renderRows.Add(btnRenderMore);
        }

        /// <summary>A user preset's row was activated: the same one-click render as a built-in.</summary>
        private void UserPresetPicked(RenderUserPreset preset)
        {
            renderPopup.IsOpen = false;

            if (Settings != null)
            {
                Settings.LastRenderPreset = RenderPreset.User;
                Settings.LastUserRenderPresetId = preset.Id;
                TrySaveSettings();
            }

            _ = StartRenderAsync(RenderPresets.Create(preset));
        }

        /// <summary>The row's X. No confirmation: a preset is three settings and a name, and the
        /// flyout stays open so several can be cleared in a row. Focus moves to the row that took
        /// its place (or Share) so the keyboard is not left on a removed control.</summary>
        private void DeleteUserPreset(RenderUserPreset preset)
        {
            if (Settings == null)
                return;

            var index = _userPresetRows.FindIndex(r => ReferenceEquals(r.Preset, preset));

            Settings.RenderUserPresets = UserPresets.Where(p => !ReferenceEquals(p, preset)).ToList();
            if (Settings.LastRenderPreset == RenderPreset.User && Settings.LastUserRenderPresetId == preset.Id)
            {
                Settings.LastRenderPreset = RenderPreset.Share;
                Settings.LastUserRenderPresetId = null;
            }
            TrySaveSettings();

            RebuildUserPresetRows();
            SyncRenderPresetChecks();

            var next = _userPresetRows.Count == 0 ? btnPresetShare
                : _userPresetRows[Math.Clamp(index, 0, _userPresetRows.Count - 1)].Row;
            FocusRenderRow(next);
        }

        /// <summary>The dialog's "Save current settings as new preset": the request's encoder and
        /// after-render settings under the typed name. A name already in the list (ignoring case) is updated in
        /// place rather than listed twice. Returns the saved preset.</summary>
        private static RenderUserPreset SaveUserPreset(RenderRequest request)
        {
            var presets = UserPresets.Where(p => p != null).ToList();
            var existing = presets.FirstOrDefault(p => String.Equals(p.Name, request.SaveAsPresetName, StringComparison.OrdinalIgnoreCase));
            var preset = new RenderUserPreset
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Name = request.SaveAsPresetName,
                Crf = request.Crf,
                MaxHeight = request.MaxHeight,
                MaxFps = request.MaxFps,
                HardwareEncoder = request.HardwareEncoder,
                Container = request.Container,
                CopyToClipboard = request.CopyToClipboard,
                ShowInFolder = request.ShowInFolder,
                DeleteSession = request.DeleteSession,
                CreatedUtc = DateTime.UtcNow,
            };

            if (existing != null)
                presets[presets.IndexOf(existing)] = preset;
            else
                presets.Add(preset);

            Settings.RenderUserPresets = presets;
            return preset;
        }

        /// <summary>Posted: on open the popup root is still laying out, so an immediate Focus() is
        /// dropped on the way in (the image editor's popups do the same). Skipped if the popup
        /// closed in the meantime.</summary>
        private void FocusRenderRow(Button row)
        {
            if (row == null)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (renderPopup.IsOpen && row.IsLoaded)
                    row.Focus(NavigationMethod.Tab);
            }, DispatcherPriority.Background);
        }

        /// <summary>Moves the keyboard one row down (+1) or up (-1), wrapping — a four-row menu is
        /// quicker to reach the end of by going up than by pressing Down four times.</summary>
        private void MoveRenderRowFocus(int delta)
        {
            if (_renderRows == null || _renderRows.Count == 0)
                return;

            var current = _renderRows.FindIndex(r => r.IsFocused);
            if (current < 0)
                current = delta > 0 ? -1 : 0;

            var next = ((current + delta) % _renderRows.Count + _renderRows.Count) % _renderRows.Count;
            _renderRows[next].Focus(NavigationMethod.Tab);
        }

        /// <summary>A preset row was activated: remember it as the flyout's default and render with
        /// it straight away — the whole point of the flyout is that a preset is one click.</summary>
        private void RenderPresetPicked(RenderPreset preset)
        {
            renderPopup.IsOpen = false;

            if (Settings != null)
            {
                Settings.LastRenderPreset = preset;
                TrySaveSettings();
            }

            _ = StartRenderAsync(RenderPresets.Create(preset, Settings));
        }

        /// <summary>The flyout's "More options…" row: the render dialog, prefilled from the
        /// last-used preset (or the last custom values), and the render it describes.</summary>
        private async Task ShowRenderOptionsAsync()
        {
            if (_editor == null)
                return;

            var project = _editor.Project;

            // how long the *file* will be, which is output (speed-warped) time — the same number
            // the transport reads out, not the project duration a Speed effect stretches or
            // shrinks. With no player open yet the warp is identity, so project time is right.
            var durationTicks = _player?.OutputDurationTicks ?? 0;
            if (durationTicks <= 0)
                durationTicks = _editor.DurationTicks;

            var ceiling = RenderFrameRate.Ceiling(project);
            var info = new RenderProjectInfo(
                project.Output.WidthPx, project.Output.HeightPx,
                ceiling.Num, ceiling.Den,
                TimeSpan.FromTicks(Math.Max(0, durationTicks)));

            // a user preset opens the dialog on its own values; anything else as before
            var lastUser = LastUserPreset();
            var initial = lastUser != null ? RenderPresets.Create(lastUser) : RenderPresets.Create(LastRenderPreset, Settings);
            // a session saved somewhere before opens the dialog on that file's container too:
            // an edit last saved as .mkv is offered as .mkv, not renamed to the preset's .mp4.
            if (IsRecentsSession)
                initial = initial with { Container = RenderTarget.ContainerFor(SaveDestination, InitialFilePath, initial.Container) };
            var request = await RenderOptionsDialog.ShowAsync(this, info, initial, SuggestedRenderOutputPath(initial.Container), IsRecentsSession);
            if (request == null)
                return; // canceled

            if (Settings != null)
            {
                // the dialog's values become the custom ones the next dialog opens on, and the
                // flyout checks the row they amount to (Custom when they match no preset).
                Settings.CustomRenderCrf = request.Crf;
                Settings.CustomRenderMaxHeight = request.MaxHeight;
                Settings.CustomRenderMaxFps = request.MaxFps;
                Settings.CopyToClipboardAfterRender = request.CopyToClipboard;
                Settings.ShowInFolderAfterRender = request.ShowInFolder;
                Settings.HardwareEncodeRender = request.HardwareEncoder;
                Settings.RenderContainer = request.Container;
                Settings.LastRenderPreset = RenderPresets.Match(request.Crf, request.MaxHeight, request.MaxFps);

                // a new preset becomes the last-used row, so the flyout's Enter repeats it
                if (!String.IsNullOrEmpty(request.SaveAsPresetName))
                {
                    var saved = SaveUserPreset(request);
                    Settings.LastRenderPreset = RenderPreset.User;
                    Settings.LastUserRenderPresetId = saved.Id;
                }

                TrySaveSettings();
            }

            await StartRenderAsync(request);
        }

        /// <summary>The path the dialog's "Save to" box opens on: what a preset render would have
        /// written to — the recording settings' output folder and filename pattern, or, in the dev
        /// harnesses, beside the file being edited, or in the session directory when a project has
        /// no file.</summary>
        private string DefaultRenderOutputPath(VideoContainer container) =>
            IsRecentsSession
                ? VideoRenderManager.GetOutputPath(_session, container)
                : VideoRenderManager.GetOutputPathBeside(_videoPath, _session?.FilePath, container);

        /// <summary>What the dialog's "Save to" box opens on: where this edit was last saved, else
        /// the file it was opened from ("Edit with Prisc"), so saving over the original is one
        /// Enter and an overwrite prompt away, as in any editor. A session with neither, or a
        /// harness, gets <see cref="DefaultRenderOutputPath"/>. The quick presets keep rendering to
        /// that default and only the dialog suggests a place.</summary>
        private string SuggestedRenderOutputPath(VideoContainer container) =>
            IsRecentsSession
                ? RenderTarget.SuggestOutputPath(SaveDestination, InitialFilePath, null, container)
                  ?? DefaultRenderOutputPath(container)
                : DefaultRenderOutputPath(container);

        // the shared session fields, read in one place so the dialog's two lookups agree
        private string SaveDestination => _session?.SaveDestination;
        private string InitialFilePath => _session?.InitialFilePath;

        /// <summary>Starts <paramref name="request"/>: through the render manager when this editor
        /// is on a Recents session, in-process when it is not (the dev harnesses).</summary>
        private async Task StartRenderAsync(RenderRequest request)
        {
            if (_editor == null)
                return;

            if (!IsRecentsSession)
            {
                await RunDevRenderAsync(request);
                return;
            }

            // a render of this recording already in flight means the manager starts nothing and just
            // walks the user to it — that render carries its own request, not this one.
            var alreadyRunning = VideoRenderManager.FindExisting(_session)?.ActiveRender != null;

            // a snapshot of the very project the preview is composing, so the render is what was
            // on screen (and later edits cannot race the render job file).
            var created = await VideoRenderManager.StartRenderAsync(_session, _editor.SnapshotForPlayer(), request);
            if (created != null)
            {
                TrackRenderSession(created);

                // the render lives as a Recents row (progress, cancel, and later the file) — take
                // the user to it, whether it was just created or is the one already in flight.
                if (PageManager.Current.GetSettingsPage() is MainWindow main)
                    main.OpenRecents(created);

                // "Delete session": the render works from a snapshot, so the editor has nothing
                // left to do. Closing now flushes the edit and releases the session (the manager
                // skips a session open in an editor); it is deleted once the file is written. Not
                // when the render in flight is an earlier one — its own request decides that.
                if (request.DeleteSession && alreadyRunning)
                    Toast.Show(this, "A render of this video is already running — the session was kept");
                else if (request.DeleteSession && created.ActiveRender != null)
                    Close();
            }
        }

        /// <summary>Points btnRender's ring at <paramref name="renderSession"/>'s ActiveRender and
        /// keeps it in sync as the render finishes (the same tracking shape as the image editor's
        /// upload button).</summary>
        private void TrackRenderSession(SessionInfo renderSession)
        {
            if (!ReferenceEquals(_renderSession, renderSession))
            {
                if (_renderSession != null)
                    _renderSession.PropertyChanged -= RenderSession_PropertyChanged;

                _renderSession = renderSession;

                if (_renderSession != null)
                    _renderSession.PropertyChanged += RenderSession_PropertyChanged;
            }

            SyncRenderProgress();
        }

        private void RenderSession_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SessionInfo.ActiveRender))
                SyncRenderProgress();
        }

        private void SyncRenderProgress()
        {
            var render = _renderSession?.ActiveRender;
            if (ReferenceEquals(render, _trackedRender))
                return;

            if (_trackedRender != null)
                _trackedRender.PropertyChanged -= ActiveRender_PropertyChanged;

            _trackedRender = render;

            if (render != null)
            {
                render.PropertyChanged += ActiveRender_PropertyChanged;
                btnRender.Progress = render.Progress;
                btnRender.ShowProgress = true;
                ToolTip.SetTip(btnRender, CancelRenderTooltip);
            }
            else
            {
                btnRender.ShowProgress = false;
                btnRender.Progress = 0;
                ToolTip.SetTip(btnRender, RenderTooltip);
            }
        }

        private void ActiveRender_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(VideoRender.Progress))
                btnRender.Progress = ((VideoRender)sender).Progress;
        }

        private void UntrackRender()
        {
            if (_renderSession != null)
                _renderSession.PropertyChanged -= RenderSession_PropertyChanged;
            _renderSession = null;

            if (_trackedRender != null)
                _trackedRender.PropertyChanged -= ActiveRender_PropertyChanged;
            _trackedRender = null;
        }

        /// <summary>Dev-mode render (the --video-edit harnesses): writes the same job file the manager
        /// would — quality, size cap and all, from the flyout or the dialog exactly as a real render
        /// gets them — puts the output beside what is being edited, and runs the render tool directly
        /// without creating any Recents entry.</summary>
        private async Task RunDevRenderAsync(RenderRequest request)
        {
            var project = RenderFrameRate.Apply(_editor.SnapshotForPlayer(), request.MaxFps);
            var outputPath = String.IsNullOrEmpty(request.OutputPath)
                ? DefaultRenderOutputPath(request.Container)
                : request.OutputPath;

            // the harness keeps its own player open on what it edits and has no session to rebuild
            // afterwards, so it does not offer the Recents path's render-over-the-original
            if (RenderTarget.IsInput(project, outputPath))
            {
                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning,
                    "This edit reads " + Path.GetFileName(outputPath) + ", so the harness can't render over it. Pick another name.",
                    "Can't render the video");
                return;
            }

            // an existing file is only replaced once the render has succeeded (see RenderTarget)
            var renderPath = RenderTarget.ChooseRenderPath(outputPath, isInput: false);
            var workDir = Path.Combine(Path.GetTempPath(), "prisc-video-edit-" + Guid.NewGuid().ToString("N"));

            try
            {
                Directory.CreateDirectory(workDir);

                var argsPath = ProjectFileWriter.Write(
                    Path.Combine(workDir, VideoRenderManager.RenderArgsFileName), project, renderPath,
                    RenderPresets.ClampCrf(request.Crf),
                    request.HardwareEncoder ? Prisc.VideoSDK.Media.VideoEncoder.Auto : Prisc.VideoSDK.Media.VideoEncoder.Software,
                    Math.Max(0, request.MaxHeight));

                _devRunner = JobRunner.ForVideoRender(argsPath);
                _devRunner.ProgressChanged += (_, percent) => btnRender.Progress = percent;
                _devRenderRunning = true;
                btnRender.ShowProgress = true;
                ToolTip.SetTip(btnRender, CancelRenderTooltip);

                var result = await _devRunner.RunAsync();
                Console.WriteLine($"[video-edit] render result: {result.Outcome} {result.OutputPath} {result.Bytes}");

                switch (result.Outcome)
                {
                    case JobOutcome.Success:
                        var written = result.OutputPath ?? renderPath;
                        if (!RenderTarget.SamePath(renderPath, outputPath))
                        {
                            try
                            {
                                await Task.Run(() => RenderTarget.Replace(written, outputPath));
                                written = outputPath;
                            }
                            catch (RenderReplaceException ex)
                            {
                                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning,
                                    ex.Message + " The render was left at " + written + ".", "Couldn't replace the video");
                                break;
                            }
                        }

                        // the same after-render actions (and the same toast) a real render runs
                        await RenderAfterActions.RunAsync(this, written,
                            request.CopyToClipboard, request.ShowInFolder);
                        break;
                    case JobOutcome.Canceled:
                        DeleteTempRender(renderPath, outputPath);
                        break;
                    default:
                        DeleteTempRender(renderPath, outputPath);
                        await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Error,
                            String.IsNullOrEmpty(result.Message) ? "The video render failed." : result.Message,
                            "Video render failed");
                        break;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Dev render failed: " + ex);
                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Error, ex.Message, "Video render failed");
            }
            finally
            {
                _devRunner?.Dispose();
                _devRunner = null;
                _devRenderRunning = false;
                if (!_closing)
                {
                    btnRender.ShowProgress = false;
                    btnRender.Progress = 0;
                    ToolTip.SetTip(btnRender, RenderTooltip);
                }

                try { Directory.Delete(workDir, recursive: true); }
                catch {; }
            }
        }

        /// <summary>A harness render that did not finish leaves its temporary file behind when the
        /// tool was killed rather than asked to stop. The target itself is never touched.</summary>
        private static void DeleteTempRender(string renderPath, string outputPath)
        {
            if (RenderTarget.SamePath(renderPath, outputPath))
                return;

            try { File.Delete(renderPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine("Failed to delete the temporary render: " + ex.Message);
            }
        }

        // ====================================================================
        // Window state & shutdown
        // ====================================================================

        /// <summary>Restores the last window placement when it still intersects a connected
        /// screen (same format and rules as MainWindow.RestoreWindowBounds).</summary>
        private void RestoreWindowBounds()
        {
            var saved = Settings?.WindowBounds;
            if (String.IsNullOrEmpty(saved))
                return;

            var parts = saved.Split(',');
            if (parts.Length != 4
                || !Int32.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)
                || !Int32.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)
                || !Double.TryParse(parts[2], CultureInfo.InvariantCulture, out var w)
                || !Double.TryParse(parts[3], CultureInfo.InvariantCulture, out var h))
                return;

            if (w < MinWidth || h < MinHeight)
                return;

            var rect = new PixelRect(x, y, (int)w, (int)h);
            if (!DesktopScreens.All(this).Any(s => s.WorkingArea.Intersects(rect)))
                return;

            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(x, y);
            Width = w;
            Height = h;

            if (Settings.WindowMaximized)
                WindowState = WindowState.Maximized;
        }

        private void SaveWindowState()
        {
            var settings = Settings;
            if (settings == null)
                return;

            settings.WindowMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal)
            {
                settings.WindowBounds = String.Create(CultureInfo.InvariantCulture,
                    $"{Position.X},{Position.Y},{Width},{Height}");
            }

            UpdateSidebarWidthSetting();
        }

        private void VideoEditorWindow_Closing(object sender, WindowClosingEventArgs e)
        {
            _closing = true;

#if DEBUG
            _stateDump?.Dispose();
            _stateDump = null;
#endif

            // a voice take in progress is finished (its clip joins the edit flushed below) and
            // the microphone released, ahead of the save so the take is part of it.
            ShutdownVoiceRecorder();

            // flush the (debounced) edit before anything else — the edit is the work. FlushSave
            // hands the newest bytes to the autosave; Flush waits the disk write out.
            _saveDebounce?.Stop();
            _pendingSave = null;
            _editor?.FlushSave();
            _autosave?.Flush();
            // videoedit.json is on disk now, and for a project entry that document IS the content a
            // preview is composed from. Stamped on close rather than on each debounced save: a save
            // fires after every 500ms of quiet while editing, and each stamp raises PropertyChanged
            // -> a full Recents rebuild for a page that is behind this window anyway.
            _session?.NotifyContentChanged();

            var discarded = DiscardEmptyProject();

            // left marked across an unrequested exit, so the next start reopens it
            if (_session != null && !discarded && !App.KeepOpenEditorsOnExit)
                _session.OpenEditor = null;

            SaveWindowState();
            TrySaveSettings();

            // an in-flight render is owned by VideoRenderManager and survives the window; only
            // detach the progress tracking.
            UntrackRender();

            if (_session != null)
                _session.PropertyChanged -= Session_PropertyChanged;

            // sidecar generation belongs to this window's edit: cancel whatever is running.
            Inspector.Analysis = null;
            _analysis?.Dispose();
            _analysis = null;

            // stop composing before the player goes away: a draw operation already queued would
            // otherwise reach a disposed frame source on the render thread.
            preview.AttachPlayer(null);
            preview.SetProject(null);

            // detach the timeline first: canceling the decode passes releases the bitmaps the
            // rows draw from, so nothing may repaint after this point.
            timeline.PreviewProvider = null;
            _preview?.Dispose();
            _preview = null;

            _player?.Dispose();
            _player = null;
        }

        /// <summary>A blank project the user closed without putting anything into it leaves no
        /// Recents row behind — the same rule the image editor applies to a new session that was
        /// never drawn on. A project holding any media or any item is kept, videoedit.json and
        /// all. Returns true when the session was deleted (and is disposed).</summary>
        private bool DiscardEmptyProject()
        {
            if (!IsProjectEdit || !IsRecentsSession)
                return false;

            var project = _editor?.Project;
            if (project != null && (project.Sources.Count > 0 || project.Items.Count > 0))
                return false;

            try
            {
                _session.OpenEditor = null; // DeleteSession refuses sessions marked open in an editor
                SessionManager.Current.DeleteSession(_session);
                return true;
            }
            catch (Exception ex)
            {
                // an undeletable session directory is not worth failing the close over; it just
                // leaves an empty row behind.
                Debug.WriteLine("Failed to discard empty video project: " + ex.Message);
                SentryConfig.CaptureHandled(ex, "videoeditor.discard-project");
                return false;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            // a window closed while focused gets no Deactivated
            MediaKeyTransport.ReleaseTarget(this);

            // the dev harnesses bypass the tray lifetime entirely; closing the window is exit.
            // (A dev render in flight dies with the process — it is a dev tool.)
            if (_exitOnClose)
                Environment.Exit(0);
        }

        // ====================================================================
        // Small UI helpers
        // ====================================================================

        private void ShowStatus(string text)
        {
            txtStatus.Text = text;
            statusOverlay.IsVisible = true;
        }

        private void HideStatus()
        {
            statusOverlay.IsVisible = false;
        }

        /// <summary>The one funnel every position change passes through (playback ticks, scrubs,
        /// edits) — so it is also where the preview learns the playhead, which decides whether the
        /// selected item is on screen and therefore whether its gizmo is. The readout speaks
        /// output time (both halves mapped through the player's speed warp, so elapsed and total
        /// agree with the clock on the wall); everything else — the preview's playhead, the
        /// timeline, the seeks — stays project time. With no warp (or no player yet) both maps are
        /// identity and this is the project-time readout it always was.</summary>
        private void UpdatePositionReadout(TimeSpan position)
        {
            // add-speed is a function of where the playhead stands, so this funnel is also where
            // that button is re-evaluated (it no-ops unless the answer actually flipped).
            RefreshAddSpeedButton();

            var elapsedTicks = _player?.ToOutputTicks(position.Ticks) ?? position.Ticks;
            var totalTicks = _player?.OutputDurationTicks ?? 0;
            if (totalTicks <= 0)
                totalTicks = Duration.Ticks;

            txtPosition.Text = FormatTime(TimeSpan.FromTicks(elapsedTicks)) + " / " +
                FormatTime(TimeSpan.FromTicks(totalTicks));
            preview.PositionTicks = position.Ticks;
        }

        /// <summary>The transport's mute toggle. Muting remembers the slider so unmuting comes
        /// back at the same level; a slider dragged to zero by hand has no remembered level
        /// (<see cref="_volumeBeforeMute"/> stays 0), so unmuting opens it fully.</summary>
        private void ToggleMute()
        {
            if (volumeSlider.Value > 0)
            {
                var restore = volumeSlider.Value;
                volumeSlider.Value = 0;
                // after the slider write: the value handler treats any audible volume as
                // "not muted" and clears the stored level.
                _volumeBeforeMute = restore;
            }
            else
            {
                volumeSlider.Value = _volumeBeforeMute > 0 ? _volumeBeforeMute : 1.0;
            }
        }

        private void UpdateMuteIcon()
        {
            var muted = volumeSlider.Value <= 0;
            btnMute.IconPath = TimelineIcons.Find(muted ? "IconSpeakerDisabled" : "IconSpeakerEnabled");
            ToolTip.SetTip(btnMute, muted ? "Unmute" : "Mute");
        }

        /// <summary>The transport's timeline collapse toggle: hides the whole timeline strip so
        /// the preview takes its space (the chevron flips to point the way back). Per-window and
        /// transient, like the sidebar.</summary>
        private void ToggleTimelineVisible() => SetTimelineVisible(!timelineBorder.IsVisible);

        private void UpdateTimelineSharedHeight() =>
            timeline.SharedHeight = Math.Max(0, rootGrid.Bounds.Height - TopBar.Bounds.Height - transportBar.Bounds.Height);

        /// <summary>Shows or hides the timeline strip, keeping the toggle's chevron and tooltip
        /// pointing the way back.</summary>
        private void SetTimelineVisible(bool show)
        {
            timelineBorder.IsVisible = show;
            btnTimelineCollapse.IconPath = TimelineIcons.Find(show ? "IconChevronDown" : "IconChevronUp");
            ToolTip.SetTip(btnTimelineCollapse, show ? "Hide the timeline" : "Show the timeline");
        }

        /// <summary>Ties the timeline strip to what the project holds: an empty timeline is kept
        /// collapsed (there is nothing to show, so the toggle is disabled too), and an item
        /// arriving opens it again whether it was collapsed by hand or because the project was
        /// empty. Removing items never collapses on its own — only emptying the project does.</summary>
        private void RefreshTimelineCollapse()
        {
            var count = _editor?.Project?.Items?.Count ?? 0;
            var previous = _timelineItemCount;
            _timelineItemCount = count;

            if (count == 0)
            {
                SetTimelineVisible(false);
                btnTimelineCollapse.IsEnabled = false;
                return;
            }

            btnTimelineCollapse.IsEnabled = true;
            if (count > previous)
                SetTimelineVisible(true);
        }

        /// <summary>Fills the speed button's drop-down once; the entries are radio items so the
        /// menu itself shows which speed is live, and the button's label repeats it closed.</summary>
        private void BuildSpeedMenu()
        {
            var flyout = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };
            foreach (var rate in PlaybackRates)
            {
                var item = new MenuItem
                {
                    Header = FormatRate(rate),
                    ToggleType = MenuItemToggleType.Radio,
                    GroupName = "videoEditorPlaybackRate",
                    IsChecked = rate == _playbackRate,
                    Tag = rate,
                };
                item.Click += (s, _) => SetPlaybackRate((double)((MenuItem)s).Tag);
                flyout.Items.Add(item);
                _speedItems.Add(item);
            }

            btnSpeed.Flyout = flyout;
            UpdateSpeedButton();
        }

        /// <summary>Applies a speed to the live player and to the picker. Kept on the window (not
        /// only on the player) so a pipeline rebuild or a re-opened player inherits it.</summary>
        private void SetPlaybackRate(double rate)
        {
            _playbackRate = rate;
            UpdateSpeedButton();
            foreach (var item in _speedItems)
                item.IsChecked = (double)item.Tag == rate;

            // a take in progress keeps the player at 1x; the stop applies the picked rate
            if (_player != null && !IsVoiceRecording)
                _player.PlaybackRate = rate;
        }

        /// <summary>A non-1x speed silently distorts every duration the user sees, so the button
        /// flags itself bold and orange (the timeline's link-badge color) until it's back to 1x.</summary>
        private void UpdateSpeedButton()
        {
            var normal = _playbackRate == 1.0;
            btnSpeed.Content = FormatRate(_playbackRate);
            btnSpeed.FontWeight = normal ? FontWeight.Normal : FontWeight.Bold;
            btnSpeed.Foreground = normal ? Brushes.White : new SolidColorBrush(Color.FromRgb(255, 159, 67));
        }

        private static string FormatRate(double rate)
            => rate.ToString("0.##", CultureInfo.InvariantCulture) + "x";

        /// <summary>The preview's current magnification, as a percentage of the frame's own pixels.
        /// Whole percent only: a fractional digit changes the readout's width as the window is
        /// resized or Fit is toggled, which shoves the Fit box sideways. Blank until the frame size
        /// is known (an editor opened on an empty edit), and never rounded down to 0%.</summary>
        private void UpdateZoomReadout()
        {
            var zoom = preview.ZoomScale;
            txtZoom.Text = zoom > 0
                ? Math.Max(1, Math.Round(zoom * 100)).ToString("0", CultureInfo.InvariantCulture) + "%"
                : "";
        }

        /// <summary>Rebuilds the aspect-ratio picker from the project and re-selects the shape it is
        /// actually set to — the list depends on the media (the native entry) and on the current
        /// size, so undo and an import both have to be able to change it. The tooltip carries the
        /// canvas's pixel size, which the ratio label no longer says.</summary>
        private void RefreshAspectRatioPicker()
        {
            if (_editor == null)
                return;

            _syncingAspectRatio = true;
            try
            {
                _aspectRatioOptions = AspectRatioOptions.Build(_editor.Project, RememberedCustomSize());
                ddAspectRatio.ItemsSource = _aspectRatioOptions;
                ddAspectRatio.SelectedItem = AspectRatioOptions.FindCurrent(_aspectRatioOptions, _editor.Project);

                var output = _editor.Project.Output;
                ToolTip.SetTip(ddAspectRatio, output == null ? null :
                    String.Format(CultureInfo.InvariantCulture, "Aspect ratio · canvas {0}×{1}", output.WidthPx, output.HeightPx));

                // a square has no other orientation
                btnRotateAspect.IsEnabled = output != null && output.WidthPx != output.HeightPx;
                btnFitToContent.IsEnabled = AspectRatioOptions.FitToContentSize(_editor.Project, null, PlayheadTicks) != null;
            }
            finally
            {
                _syncingAspectRatio = false;
            }
        }

        private void AspectRatio_PropertyChanged(object sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (_syncingAspectRatio || _editor == null ||
                e.Property != Prisc.UI.Controls.ThemedDropDown.SelectedItemProperty)
                return;

            if (e.GetNewValue<object>() is not AspectRatioOption option)
                return;

            if (option.IsCustomPrompt)
            {
                _ = PromptCustomResolutionAsync();
                return;
            }

            // a committed resize raises ProjectChanged, which re-selects this entry anyway; a pick
            // of the size already set changes nothing and needs no refresh.
            _editor.SetOutputSize(option.WidthPx, option.HeightPx, this);
        }

        /// <summary>The last "Custom…" size, for the picker's second row; null until one is entered.</summary>
        private static (int WidthPx, int HeightPx)? RememberedCustomSize()
        {
            var settings = Settings;
            return settings is { CustomOutputWidthPx: > 0, CustomOutputHeightPx: > 0 }
                ? (settings.CustomOutputWidthPx, settings.CustomOutputHeightPx)
                : null;
        }

        /// <summary>The "Custom…" row: prompts for an exact width and height, starting from the
        /// canvas's, and remembers what was entered as the picker's second row. The picker is
        /// showing "Custom…" as its label while the dialog is up, so the refresh at the end is what
        /// puts the real selection back — including when the user cancels.</summary>
        private async Task PromptCustomResolutionAsync()
        {
            var output = _editor.Project.Output;
            try
            {
                var size = await CustomResolutionDialog.ShowAsync(this, output.WidthPx, output.HeightPx);
                if (size != null && !_closing && _editor != null)
                {
                    ApplyCustomResolution(size.Value.WidthPx, size.Value.HeightPx);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Custom resolution dialog failed: " + ex);
                SentryConfig.CaptureHandled(ex, "videoeditor.custom-resolution");
            }

            if (!_closing)
                RefreshAspectRatioPicker();
        }

        /// <summary>Resizes the canvas to a size the user chose (the Custom… dialog or Fit to
        /// content) and remembers it as the picker's custom row.</summary>
        private void ApplyCustomResolution(int widthPx, int heightPx)
        {
            var w = EditorSession.ClampOutputDimension(widthPx);
            var h = EditorSession.ClampOutputDimension(heightPx);
            if (Settings != null)
            {
                Settings.CustomOutputWidthPx = w;
                Settings.CustomOutputHeightPx = h;
                TrySaveSettings();
            }

            _editor.SetOutputSize(w, h, this);
        }

        /// <summary>Sizes the canvas to the cropped picture — the selected one, or the main
        /// recording — exactly as if that size had been typed into Custom…. One undoable resize;
        /// the picker follows through ProjectChanged, but is refreshed here too because a fit to
        /// the size already set changes nothing yet still updates the remembered custom row.</summary>
        private void fitToContent_Click(object sender, RoutedEventArgs e)
        {
            if (_editor == null || _closing)
                return;

            var size = AspectRatioOptions.FitToContentSize(_editor.Project, _editor.SoleSelectedItem, PlayheadTicks);
            if (size == null)
                return;

            ApplyCustomResolution(size.Value.WidthPx, size.Value.HeightPx);
            RefreshAspectRatioPicker();
        }

        /// <summary>Swaps the canvas's width and height — whatever shape it is, a standard ratio or
        /// the material's own. One undoable resize, the same as picking the other orientation from
        /// the list; the picker follows through ProjectChanged.</summary>
        private void rotateAspect_Click(object sender, RoutedEventArgs e)
        {
            var output = _editor?.Project.Output;
            if (output == null || output.WidthPx == output.HeightPx)
                return;

            _editor.SetOutputSize(output.HeightPx, output.WidthPx, this);
        }

        private void UpdatePlayPauseButton()
        {
            var playing = _player?.State == PlayerState.Playing;
            btnPlayPause.IconPath = FindIconGeometry(playing ? "IconPause" : "IconPlay");
            ToolTip.SetTip(btnPlayPause, playing ? "Pause (Space)" : "Play (Space)");
        }

        private void Session_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SessionInfo.Starred))
                SyncStarButton(); // the Recent page, or another window, can star the same session
            else if (e.PropertyName == nameof(SessionInfo.Name))
                SyncSessionName(); // ...and rename it
        }

        private void rename_Click(object sender, RoutedEventArgs e) => renamePopup.Open(_session, btnRename);

        /// <summary>Shows the session's name in the top bar and the window title (the video's file
        /// name, or the blank project's, when there is no session or it has none) and in the rename
        /// tooltip.</summary>
        private void SyncSessionName()
        {
            txtSessionName.Text = !String.IsNullOrEmpty(_session?.Name) ? _session.Name : _fallbackSessionName;
            Title = $"{txtSessionName.Text} - Prisc";
            ToolTip.SetTip(btnRename, _session?.RenameTooltip);
        }

        private void star_Click(object sender, RoutedEventArgs e)
        {
            if (_session == null)
                return;

            // the setter persists the flag and raises PropertyChanged, which brings the button back
            // through SyncStarButton — so there is nothing to redraw here.
            _session.Starred = !_session.Starred;
        }

        /// <summary>Draws btnStar in the session's current starred state: the filled gold glyph when
        /// starred, the outline in the top bar's white when not, carrying the Recent page's own
        /// wording in the tooltip so the retention promise is spelled out in both places.</summary>
        private void SyncStarButton()
        {
            var starred = _session?.Starred == true;
            btnStar.IconPath = FindIconGeometry(starred ? "IconStarFilled" : "IconStarOutline");
            btnStar.Classes.Set("starOn", starred);
            ToolTip.SetTip(btnStar, _session?.StarTooltip);
        }

        private Geometry FindIconGeometry(string key)
        {
            return this.TryFindResource(key, ActualThemeVariant, out var value) ? value as Geometry : null;
        }

        /// <summary>"mm:ss.f" with total minutes (the transport readout format, e.g. 01:30.0).</summary>
        internal static string FormatTime(TimeSpan t)
        {
            if (t < TimeSpan.Zero)
                t = TimeSpan.Zero;

            var totalMinutes = (long)t.TotalMinutes;
            return String.Create(CultureInfo.InvariantCulture,
                $"{totalMinutes:00}:{t.Seconds:00}.{t.Milliseconds / 100}");
        }
    }
}
