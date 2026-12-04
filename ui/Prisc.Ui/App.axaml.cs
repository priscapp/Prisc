using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Prisc.Config;
using Prisc.Legacy;
using Prisc.Localization;
using Prisc.UI;
using Prisc.UI.DrawOnScreen;
using Prisc.UI.Helpers;
using Prisc.UI.Legacy;
using Prisc.Util;

namespace Prisc
{
    public partial class App : Application
    {
        public static new App Current => Application.Current as App;

        private MutexArgsForwarder _processor;
        private TrayIcon _trayIcon;
        private bool _trayRebuildQueued;
        private HotkeyManager _hotkeys;
        private CaptureStandbySupervisor _captureStandby;
        private readonly object _captureStandbyLock = new();
        private bool _captureWarmFaulted;
        private bool _exiting;

        /// <summary>
        /// True while the process is going down for a reason the user did not ask for — an OS
        /// shutdown/logoff, or a background update restart. Editors closing under it keep their
        /// session's <see cref="SessionInfo.OpenEditor"/> marker, so the next start reopens them
        /// (Settings ▸ Editor ▸ Restore sessions). A deliberate exit from the tray leaves it false:
        /// the user closed Prisc, and with it the editors.
        /// </summary>
        public static bool KeepOpenEditorsOnExit { get; private set; }

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        /// <summary>Best-effort clipboard access for code with no window of its own (e.g.
        /// UploadManager): borrows the clipboard of any open window.</summary>
        public static IClipboard GetPrimaryClipboard()
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var window = desktop.MainWindow
                             ?? desktop.Windows.FirstOrDefault(w => w.IsActive)
                             ?? desktop.Windows.FirstOrDefault();
                return window?.Clipboard;
            }

            return null;
        }



        public override void OnFrameworkInitializationCompleted()
        {
            SetupExceptionHandling();

            // Text on every top-level (windows, popups, tooltips, the floating strips), tuned for the
            // WPF "Display" look rather than Avalonia's defaults: LCD subpixel antialiasing instead of
            // the grayscale it picks whenever it cannot prove the surface opaque, strong grid-fitting
            // (Avalonia 12.1's TextHintingMode; the default is light) and baselines snapped to whole
            // pixels so a line of 10 px text is never smeared across two rows. Text/RenderOptions are
            // inherited down the visual tree and are plain static setters (not styleable), so the one
            // place to write them is each TopLevel as it loads. Skia still falls back to grayscale where
            // LCD is impossible (a rotated transform, a layer it must composite through). If Strong
            // hinting ever distorts a face at 100 %, Light is the next step down, not None.
            Control.LoadedEvent.AddClassHandler<TopLevel>((topLevel, _) =>
            {
                TextOptions.SetTextRenderingMode(topLevel, TextRenderingMode.SubpixelAntialias);
                TextOptions.SetTextHintingMode(topLevel, TextHintingMode.Strong);
                TextOptions.SetBaselinePixelAlignment(topLevel, BaselinePixelAlignment.Aligned);
                RenderOptions.SetEdgeMode(topLevel, EdgeMode.Antialias);
            });

            // Dims a window for as long as a modal dialog it owns is open. Installed here, once,
            // for every dialog in the app — see ModalDim for why no call site has to opt in.
            ModalDim.Install();

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                // tray-resident lifetime: the tray Exit menu item is the only shutdown path (§6).
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                desktop.ShutdownRequested += OnShutdownRequested;

                MacDockIcon.Initialize(desktop);

                // Windows: park a never-shown window so display changes reach Avalonia's screen
                // cache while Prisc is tray-only (see ScreenCacheSentinel).
                ScreenCacheSentinel.Initialize();

                // Windows: hear about logoff/shutdown even when it is forced and Avalonia's
                // ShutdownRequested never fires, so dying helpers are not reported as crashes.
                SessionEnd.Initialize();

                // before Startup: on macOS, the files a cold launch was opened with can arrive early
                SubscribeFileActivations();

                Startup(desktop.Args ?? Array.Empty<string>());
            }

            base.OnFrameworkInitializationCompleted();
        }

        /// <summary>
        /// Keeps the shell extension (the Win11 sparse package) registered: it is part of an
        /// installed Prisc, not a setting. It carries the "Upload with Prisc" and "Edit with Prisc"
        /// verbs and the Open With associations, and its version tracks the app's, so this
        /// re-registers it whenever the registered one is missing or older. A registration waits on
        /// the deployment service (seconds, not milliseconds), so it always runs off the UI thread;
        /// a no-op in a dev or portable build (<see cref="SparsePackageManager.IsSupported"/>).
        /// <paramref name="userInitiated"/>: the user changed one of the extension's settings, so
        /// a registration this app version already failed is tried again (startup gives up on it,
        /// see <see cref="SparsePackageManager.Sync"/>), and its error reaches the settings page.
        /// </summary>
        private static void SyncShellExtension(bool userInitiated = false)
        {
            SyncShellExtFlags();
            _ = Task.Run(() => SparsePackageManager.Sync(true, userInitiated));
        }

        /// <summary>Which verbs the shell extension shows (<see cref="ShellExtFlags"/>): "Upload
        /// with Prisc" while the Uploads page checkbox is on and uploads are
        /// (<see cref="SettingsRoot.ShouldRegisterExplorerContextMenu"/>), "Edit with Prisc" while the
        /// Image Editor page's is. Cheap registry writes, inline.</summary>
        private static void SyncShellExtFlags() => ShellExtFlags.Sync(SettingsRoot.Current);

        /// <summary>Whether the command line asks for one of the hidden dev harnesses, each of
        /// which takes over startup ahead of the single-instance mutex.</summary>
        internal static bool IsHarnessLaunch(string[] args) =>
            args != null && args.Any(a =>
                String.Equals(a, UI.VideoEditor.VideoSpikeWindow.ArgName, StringComparison.OrdinalIgnoreCase)
                || String.Equals(a, UI.VideoEditor.VideoEditorWindow.ArgName, StringComparison.OrdinalIgnoreCase)
                || String.Equals(a, UI.VideoEditor.VideoEditorWindow.SessionArgName, StringComparison.OrdinalIgnoreCase)
                || String.Equals(a, UI.TraySpike.ArgName, StringComparison.OrdinalIgnoreCase)
                || String.Equals(a, UI.Dialogs.ColorPicker.ColorDialogSnapshot.ArgName, StringComparison.OrdinalIgnoreCase)
                || String.Equals(a, UI.Harness.InteropProbe.ArgName, StringComparison.OrdinalIgnoreCase));

        private async void Startup(string[] args)
        {
            try
            {
                // prisc_interop: found, loaded and ABI-checked now, before the first real caller (the
                // foreground hand-off right after a helper starts runs inside the Windows
                // foreground-lock window and must not pay for a directory walk and a dlopen).
                Prisc.Interop.InteropLibrary.Warm();

                // Each harness below builds a real window, and a real window reads settings: the
                // editor chrome, the toolbar order, the theme. None of that is loaded this early
                // (settings wait on the mutex, which a harness deliberately runs ahead of), so a
                // harness launch reached those constructors with SettingsRoot.Current still null
                // and died there. Loading is a pure parse, and only a harness launch does it this
                // early, so production startup keeps the order it had. Parsing the gestures needs
                // prisc_interop, so without it the probe below reports the library and every other
                // harness gets RequireInterop's notice, not a settings error offering a reset.
                if (IsHarnessLaunch(args) && Prisc.Interop.InteropLibrary.IsAvailable)
                {
                    await SetupSettings();
                    DiscoverUploadProviders();
                    ApplyTheme();
                }

                // hidden interop harness (`--interop-probe out.json`): exercises the native boundary
                // in this real process and writes one JSON result per item (InteropProbe). It reports
                // a missing library itself, so it runs before the requirement below.
                if (UI.Harness.InteropProbe.TryHandleArgs(args))
                    return;

                // prisc_interop is a hard requirement: gesture parsing, colour maths and the native
                // surfaces all live there, so there is no degraded mode to fall back to.
                if (!await RequireInterop())
                    return;

                // the library's callback panics and teardown failures reach the app only here
                InteropLogReporter.Install();

                // hidden spike harness (`--video-spike file.mp4`): a bare playback window used to
                // measure the video engine. Must run BEFORE single-instance forwarding — a spike
                // process must never forward its args to (or be swallowed by) a resident Prisc.
                if (UI.VideoEditor.VideoSpikeWindow.TryHandleArgs(args))
                    return;

                // hidden editor harnesses (`--video-edit file.mp4`, `--video-edit-session
                // session.json`): open the video editor on an arbitrary file, or on one session
                // apart from the session manager. Used by e2e testing; same single-instance rules
                // as the spike above.
                if (UI.VideoEditor.VideoEditorWindow.TryHandleArgs(args))
                    return;

                // hidden tray harness (`--tray-spike generic|glyphs|recording|share|scroll`): the
                // generic controls, or one of the three real strips, with no recorder, driver or
                // capture session behind them. Same single-instance rules as the two harnesses above.
                if (UI.TraySpike.TryHandleArgs(args))
                    return;

                // hidden color dialog harness (`--color-dialog-snapshot out.png`): renders the color
                // dialog off-screen to a PNG and exits. Same single-instance rules as above.
                if (UI.Dialogs.ColorPicker.ColorDialogSnapshot.TryHandleArgs(args))
                    return;

                await SetupMutex(args);

                // only the primary instance gets here. Moves the pre-rename sessions over before
                // anything (SessionManager, the preview cache, the capture standby) opens the
                // sessions folder; a no-op once there is nothing left to move, always on a Windows
                // install upgraded in place (its data root is still its own install root, see
                // PathConstants.AppDataRoot), and beside such an install, whose data that is.
                await Task.Run(() => LegacyClowd.MigrateDataFolder(PathConstants.DataDirectory, PathConstants.AppDataRoot,
                    LegacyClowdShellCleanup.HasSeparateLegacyInstall()));

                bool firstRun = await SetupSettings() || Program.IsVelopackFirstRun;

                // must run before anything resolves a string. An empty Language setting keeps the
                // OS UI language, which Loc captured on first touch just now.
                Loc.ApplyCulture(SettingsRoot.Current.General.Language);

                // the hotkeys come first: until the hook is in, a PrintScreen pressed right after
                // launch goes to the OS (the Snipping Tool) instead. They need only the settings
                // and the culture; every action they fire is posted to this thread, so none runs
                // before the rest of this method has set the app up.
                SetupGlobalHotkeys();

                DiscoverUploadProviders();

                ApplyTheme();

                // the accent the user picked drives the whole app, not only the capture surfaces:
                // it is written over the Semi theme's primary tokens (AccentTheme), so primary
                // buttons, labels and focus rings all follow it.
                AccentTheme.Attach();

                // keeps the windows the user chose out of screen capture, from the first one shown
                // (General > Behavior; see CaptureExclusion)
                CaptureExclusion.Install();

                // the pre-rename app's login item, verbs and shell extension are replaced by ours
                // below; the package removal waits on the deployment service, so it runs in the
                // background.
                LegacyClowdShellCleanup.RunRegistryCleanup();
                LegacyClowdShellCleanup.RunMacCleanup();
                _ = Task.Run(LegacyClowdShellCleanup.RunPackageCleanup);

                // the saved settings are the source of truth for the shell registrations; reconcile
                // them with the OS once at startup, then follow whenever the user toggles a checkbox.
                AutoStartManager.Sync(SettingsRoot.Current.General.RegisterAutoStart);
                ClassicContextMenuCleanup.Run();
                SyncShellExtension();

                // warm the camera list so the first picker to open has one without waiting. Cheap
                // now that enumeration is native (~60 ms), but it also covers the fallback path,
                // where it is the difference between a warm cache and a 5 s stall in front of the
                // user (see CameraDeviceManager).
                _ = CameraDeviceManager.GetCamerasAsync();

                SettingsRoot.Current.General.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(SettingsGeneral.Theme))
                        Dispatcher.UIThread.Post(ApplyTheme);
                    else if (e.PropertyName == nameof(SettingsGeneral.Language))
                        Dispatcher.UIThread.Post(() => Loc.ApplyCulture(SettingsRoot.Current.General.Language));
                    else if (e.PropertyName == nameof(SettingsGeneral.RegisterAutoStart))
                        AutoStartManager.TrySetEnabled(SettingsRoot.Current.General.RegisterAutoStart);
                    else if (e.PropertyName == nameof(SettingsGeneral.RegisterExplorerContextMenu))
                        SyncShellExtension(userInitiated: true);
                };

                // ...and turning uploads off has to take the upload verb out of Explorer with the
                // rest of the upload surface, since it does nothing but start an upload
                // (SettingsRoot.ShouldRegisterExplorerContextMenu). Turning them back on restores
                // it if the checkbox was still ticked.
                SettingsRoot.Current.Uploads.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(SettingsUpload.Mode))
                        SyncShellExtFlags();
                };

                // "Edit with Prisc" (the Image Editor page) is the extension's other verb
                SettingsRoot.Current.Editor.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(SettingsEditor.RegisterExplorerEditVerb))
                        SyncShellExtension(userInitiated: true);
                };

                SetupTrayIcon();

                // the tray menu also follows the hotkeys — their gestures and whether each one is
                // registered — but that subscription is made with the manager, in SetupGlobalHotkeys.

                // …and for the feature modes: Recording Off and Uploads Off each take their items
                // out of the menu (native, so it is rebuilt) and their hotkeys out of the hook.
                WatchFeatureMode(SettingsRoot.Current.Recording, nameof(SettingsRecording.Mode));
                WatchFeatureMode(SettingsRoot.Current.Uploads, nameof(SettingsUpload.Mode));
                WatchFeatureMode(SettingsRoot.Current.ShareRegion, nameof(SettingsShareRegion.Mode));
                WatchFeatureMode(SettingsRoot.Current.DrawOnScreen, nameof(SettingsDrawOnScreen.Mode));

                void WatchFeatureMode(INotifyPropertyChanged settings, string property)
                {
                    settings.PropertyChanged += (s, e) =>
                    {
                        if (e.PropertyName == property)
                            Dispatcher.UIThread.Post(() =>
                            {
                                SetupTrayIcon();
                                ApplyFeatureHotkeys();
                            });
                    };
                }

                // same mechanism for the language: the tray menu is native and cannot be bound, so
                // it is rebuilt in place whenever the UI culture changes.
                Loc.CultureChanged += (s, e) => Dispatcher.UIThread.Post(SetupTrayIcon);

                // macOS: Finder right-click → "Upload with Prisc" (NSServices) delivers the
                // selection here in-process — background handoff, same as forwarded CLI args.
                MacServicesProvider.Initialize(files => Dispatcher.UIThread.Post(() => OnFilesReceived(files)));

                // macOS: relaunching a running app (Dock click, Launchpad, Spotlight, `open -a`)
                // does not start a second process — LaunchServices sends the existing instance a
                // reopen event instead, surfaced by Avalonia as ActivationKind.Reopen. This is
                // the mac counterpart of MutexArgsForwarder.ShowMainWindowRequested.
                if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
                {
                    activatable.Activated += (s, e) =>
                    {
                        if (e.Kind == ActivationKind.Reopen)
                            Dispatcher.UIThread.Post(OnShortcutLaunchedWhileRunning);
                    };
                }

                // macOS: Finder "Open With > Prisc" (CFBundleDocumentTypes) and files dropped on the
                // Dock icon arrive as file activations; those that came before this point waited.
                _fileActivationsReady = true;
                FlushFileActivations();

                // periodic update checks, and (opt-in) downloading + applying them while idle.
                UpdateService.Default.Start();

                // start receiving command line arguments forwarded from secondary instances
                _processor.Ready();

                if (!firstRun && SettingsRoot.Current.Editor.RestoreSessionsOnPriscStart)
                    EditorWindow.ShowAllPreviouslyActiveSessions();

                // who started the process decides whether this is the user's launch at all. An
                // automated launch stays in the tray: the OS login item and the updater's
                // background restart both pass --autostarted, and an Explorer "Upload with Prisc"
                // launch already carries its own work. Anything else is the user starting Prisc,
                // and what that does is theirs to choose (SettingsGeneral.ShortcutClick) — the
                // same choice as clicking the shortcut while Prisc is already running.
                // ...and so does an "Edit with Prisc" / Open With launch, whose window is the
                // editor it opens (as does a macOS launch that came with files to open)
                var startedForCliWork = CliArgs.Parse(args).HasWork || _fileActivationsSeen;

                if (!Program.IsAutoStarted && !startedForCliWork)
                {
                    // first launch after an install opens on System regardless — where the startup
                    // options are — and the restart the user asked for with "Restart to Update"
                    // opens on About, where the version number that just changed is.
                    if (firstRun)
                        PageManager.Current.GetSettingsPage().Open(SettingsPageTab.SettingsSystem);
                    else if (Program.IsUpdateRestart)
                        PageManager.Current.GetSettingsPage().Open(SettingsPageTab.About);
                    else
                        switch (SettingsRoot.Current.General.ShortcutClick)
                        {
                            case ClickAction.CaptureRegion:
                                StartCapture();
                                break;
                            case ClickAction.DoNothing:
                                break;
                            default:
                                PageManager.Current.GetSettingsPage().Open();
                                break;
                        }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Fatal error during startup: " + ex);
                SentryConfig.CaptureHandled(ex, "startup");
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, ex.ToString(),
                    "Error starting Prisc. The program will now exit.");
                ExitApp();
            }
        }

        /// <summary>Stops the app with one dialog and one Sentry event (<c>interop.load</c>) when
        /// prisc_interop is not available; true when it is.</summary>
        private async Task<bool> RequireInterop()
        {
            try
            {
                Prisc.Interop.InteropLibrary.Require();
                return true;
            }
            catch (Prisc.Interop.InteropUnavailableException ex)
            {
                Debug.WriteLine("prisc_interop is not available: " + ex.Reason);
                SentryConfig.CaptureHandled(ex, "interop.load");
                try
                {
                    await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, ex.Reason,
                        "Prisc cannot start: its native library (prisc_interop) is missing or does not match this build. Reinstalling Prisc fixes this.");
                }
                catch (Exception dialogEx)
                {
                    // the exit below must happen whatever the dialog does
                    Debug.WriteLine("The missing-library dialog failed: " + dialogEx);
                }
                finally
                {
                    // nothing has started yet (no mutex, settings or helpers), so there is nothing to wind down
                    Environment.Exit(1);
                }
                return false;
            }
        }

        /// <summary>Returns true when this looks like the first run (no settings file existed).</summary>
        private async Task<bool> SetupSettings()
        {
            // copy the pre-rename settings forward first, so an upgraded install is not mistaken
            // for a first run (SettingsService.Load() would do it too, but only after this check)
            bool firstRun;
            try
            {
                firstRun = !SettingsService.PrepareFile();
            }
            catch
            {
                firstRun = false;
            }

            try
            {
                // Current is assigned explicitly here. An unreadable file (CLOWD-24: zero-filled by
                // a power loss after a save) comes back from the backup instead of the reset
                // dialog below; still reported, since what changed after the backup is lost.
                SettingsRoot.Current = SettingsService.Load(out var recoveredFrom);
                if (recoveredFrom != null)
                {
                    Debug.WriteLine("Settings were restored from the backup: " + recoveredFrom);
                    SentryConfig.CaptureHandled(recoveredFrom, "settings.load-recovered");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to load settings: " + ex);
                SentryConfig.CaptureHandled(ex, "settings.load");
                if (await NiceDialog.ShowDialogAsync(null, NiceDialogIcon.Error,
                        "There was an error loading the application configuration.\r\nWould you like to reset the config to default or exit the application?",
                        "Error loading app config", "Reset Config", "Exit Application", NiceDialogIcon.Information, ex.ToString()))
                {
                    SettingsRoot.Current = new SettingsRoot();
                    SettingsService.Save(SettingsRoot.Current);
                }
                else
                {
                    Environment.Exit(1);
                }
            }

            return firstRun;
        }

        /// <summary>Fills in the upload providers (formerly a hidden side effect of settings
        /// deserialization). A separate step from <see cref="SetupSettings"/> because it scans every
        /// loaded type (~200 ms), which startup runs only once the global hotkeys are in.</summary>
        private static void DiscoverUploadProviders()
        {
            // DiscoverProviders scans loaded assemblies, so Prisc.Upload must be pulled in first.
            _ = typeof(Upload.MimeProvider).Assembly;
            SettingsRoot.Current.Uploads.DiscoverProviders();
        }

        private async Task SetupMutex(string[] args)
        {
            _processor = new MutexArgsForwarder();
            _processor.ArgsReceived += (s, e) => Dispatcher.UIThread.Post(() =>
            {
                if (e.Command == CliCommandKind.Edit)
                    OnEditFilesReceived(e.Args);
                else
                    OnFilesReceived(e.Args);
            });
            _processor.ShowMainWindowRequested += (s, e) => Dispatcher.UIThread.Post(OnShortcutLaunchedWhileRunning);

            try
            {
                if (await _processor.Startup(args) == false)
                {
                    // prisc is already running and we've forwarded our args successfully.
                    Environment.Exit(0);
                }
            }
            catch (TimeoutException)
            {
                // there is an unresponsive prisc process; try to kill it and re-start.
                KillOtherPriscProcess();
                if (await _processor.Startup(args) == false)
                    throw new Exception("Unable to create new startup mutex, a mutex already exists. Another Prisc instance? Uninstaller?");
            }
        }

        private void SetupTrayIcon()
        {
            if (_trayIcon == null)
            {
                _trayIcon = new TrayIcon
                {
                    Icon = AppStyles.TrayIcon,
                    ToolTipText = "Prisc",
                    // the macOS native-menu exporter binds to the first Menu instance and
                    // throws "The menu being updated does not match" if it is replaced, so
                    // this single NativeMenu is only ever mutated in place (below).
                    Menu = new NativeMenu(),
                };

                // decision table #48: no double-click on Avalonia TrayIcon — the single-click
                // action is user-configurable (General settings).
                _trayIcon.Clicked += (s, e) =>
                {
                    switch (SettingsRoot.Current?.General?.TrayClick ?? ClickAction.OpenSettings)
                    {
                        case ClickAction.CaptureRegion:
                            StartCapture();
                            break;
                        case ClickAction.DoNothing:
                            break;
                        default:
                            PageManager.Current.GetSettingsPage().Open();
                            break;
                    }
                };

                TrayIcon.SetIcons(this, new TrayIcons { _trayIcon });
            }

            // An action can have several gestures; the menu shows the first one that is actually
            // registered, and none at all when none is — a key that does nothing (taken by another
            // app, its feature off, the hook not running) must not be advertised as the way to reach
            // the item. NativeMenuItem.Gesture takes an Avalonia KeyGesture, which HotkeyGesture
            // converts to by name; should the key tables ever drift apart the item just goes without
            // its shortcut.
            void ApplyGesture(NativeMenuItem item, HotkeyId id)
            {
                var gesture = _hotkeys?.GetEntry(id).FirstRegisteredGesture;
                if (gesture == null)
                    return;

                var keyGesture = gesture.ToKeyGestureOrNull();
                if (keyGesture != null)
                    item.Gesture = keyGesture;
                else
                    Debug.WriteLine($"[Tray] '{gesture.ToSerializedString()}' has no Avalonia KeyGesture; showing '{item.Header}' without its shortcut");
            }

            var menu = _trayIcon.Menu;
            menu.Items.Clear();

            var capture = new NativeMenuItem("Capture Screen");
            ApplyGesture(capture, HotkeyId.CaptureRegion);
            capture.Click += async (s, e) =>
            {
                // wait long enough for the menu to disappear (matches WPF).
                await Task.Delay(400);
                StartCapture();
            };
            menu.Add(capture);

            // Recording Off (SettingsRecording.Mode) removes both recording and the video editor
            // from the app — here, on the main window and in the capture overlay's strip.
            var recordingEnabled = SettingsRoot.Current.Recording.IsEnabled;

            if (recordingEnabled)
            {
                var record = new NativeMenuItem("Start / Stop Recording");
                ApplyGesture(record, HotkeyId.StartStopRecording);
                record.Click += async (s, e) =>
                {
                    // wait long enough for the menu to disappear (matches WPF).
                    await Task.Delay(400);
                    ToggleRecording();
                };
                menu.Add(record);
            }

            // Shared Region Off (SettingsShareRegion.Mode) removes it here, from the hotkeys and
            // from the overlay's strip.
            if (SettingsRoot.Current.ShareRegion.IsEnabled)
            {
                var share = new NativeMenuItem("Share Region");
                ApplyGesture(share, HotkeyId.ShareRegion);
                share.Click += async (s, e) =>
                {
                    // wait long enough for the menu to disappear (matches WPF) — and here it also
                    // keeps the tray menu out of the region the user is about to pick.
                    await Task.Delay(400);
                    ToggleShareRegion();
                };
                menu.Add(share);
            }

            // Draw on Screen Off (SettingsDrawOnScreen.Mode) removes it here, from the hotkeys and
            // from the recording and share strips.
            if (SettingsRoot.Current.DrawOnScreen.IsEnabled)
            {
                var draw = new NativeMenuItem(Loc.T("Tray_DrawOnScreen"));
                ApplyGesture(draw, HotkeyId.DrawOnScreen);
                draw.Click += async (s, e) =>
                {
                    // let the tray menu disappear first, or it is still on screen under the new overlay
                    await Task.Delay(400);
                    ToggleDrawOnScreen();
                };
                menu.Add(draw);
            }

            // the capture actions above, the tool windows below
            menu.Add(new NativeMenuItemSeparator());

            var colorp = new NativeMenuItem("Color Wheel");
            ApplyGesture(colorp, HotkeyId.ColorWheel);
            colorp.Click += (s, e) => ShowColorWheel();
            menu.Add(colorp);

            var editor = new NativeMenuItem("Image Editor");
            ApplyGesture(editor, HotkeyId.NewImageEditor);
            editor.Click += (s, e) => ShowNewImageEditor();
            menu.Add(editor);

            if (recordingEnabled)
            {
                var videoEditor = new NativeMenuItem("Video Editor");
                ApplyGesture(videoEditor, HotkeyId.NewVideoEditor);
                videoEditor.Click += (s, e) => ShowNewVideoEditor();
                menu.Add(videoEditor);
            }

            menu.Add(new NativeMenuItemSeparator());

            // Uploads Off (SettingsUpload.Mode) removes this whole block, separator included.
            if (SettingsRoot.Current.Uploads.IsEnabled)
            {
                // every supported action that has a global hotkey is also reachable from this menu —
                // the menu is the fallback when a hotkey fails to register (see the Hotkeys page).
                var uploadFile = new NativeMenuItem("Upload File…");
                ApplyGesture(uploadFile, HotkeyId.FileUpload);
                uploadFile.Click += (s, e) => UploadFilePrompt();
                menu.Add(uploadFile);

                var uploadClip = new NativeMenuItem("Upload Clipboard");
                ApplyGesture(uploadClip, HotkeyId.ClipboardUpload);
                uploadClip.Click += (s, e) => UploadClipboard();
                menu.Add(uploadClip);

                menu.Add(new NativeMenuItemSeparator());
            }

            var uploads = new NativeMenuItem("Recents & Uploads");
            uploads.Click += (s, e) => PageManager.Current.GetSettingsPage().Open(SettingsPageTab.RecentSessions);
            menu.Add(uploads);

            var settings = new NativeMenuItem("Settings");
            settings.Click += (s, e) => PageManager.Current.GetSettingsPage().Open(SettingsPageTab.SettingsSystem);
            menu.Add(settings);

            menu.Add(new NativeMenuItemSeparator());

            var exit = new NativeMenuItem("Exit");
            exit.Click += async (s, e) => await ExitAppWithConfirmation();
            menu.Add(exit);
        }

        private void AppMenuAbout_Click(object sender, EventArgs e)
            => PageManager.Current.GetSettingsPage().Open(SettingsPageTab.About);

        private void AppMenuRecents_Click(object sender, EventArgs e)
            => PageManager.Current.GetSettingsPage().Open(SettingsPageTab.RecentSessions);

        private void AppMenuSettings_Click(object sender, EventArgs e)
            => PageManager.Current.GetSettingsPage().Open(SettingsPageTab.SettingsSystem);

        public void StartCapture(CaptureMode mode = CaptureMode.Region, RegionIntent intent = RegionIntent.Capture)
        {
            PageManager.Current.GetScreenCapturePage().Open(mode, intent);
        }

        /// <summary>The Start/Stop Recording hotkey and tray action (DESIGN §4.3): toggles the
        /// active recording session, or launches the capture overlay in video mode to pick a
        /// recording region. Toggle() during the WAIT state is a no-op (§4.2), and so is the
        /// whole action while recording is switched off — the hotkey row stays on the Hotkeys
        /// page, but a gesture bound to a feature the user turned off must not start it.</summary>
        public void ToggleRecording()
        {
            if (VideoCapturePage.ActiveInstance is { } page)
                page.Toggle();
            else if (SettingsRoot.Current.Recording.IsEnabled)
                StartCapture(CaptureMode.Region, RegionIntent.Video);
        }

        /// <summary>
        /// The Share Region hotkey and tray action: ends the live share, or launches the capture
        /// overlay in share mode to pick a region to mirror. Unlike recording there is no third
        /// state to toggle through — a share is either running or it is not — so the second press
        /// simply ends it, exactly as the share strip's "Stop sharing" tile does.
        /// <para>Deliberately independent of <see cref="ToggleRecording"/>: the two sessions are
        /// separate helper processes with separate guards, and sharing a region while recording it
        /// (or the reverse) is a reasonable thing to do, so neither entry point blocks the other.</para>
        /// </summary>
        public void ToggleShareRegion()
        {
            if (ShareRegionPage.ActiveInstance is { } share)
                share.Cancel();
            else if (SettingsRoot.Current.ShareRegion.IsEnabled)
                StartCapture(CaptureMode.Region, RegionIntent.Share);
        }

        /// <summary>
        /// Opens Draw on Screen, or brings the open session's toolbar and overlays back to the front.
        /// Closing is the toolbar's job, so a second click never throws the user's drawing away.
        /// </summary>
        public void ToggleDrawOnScreen() => DrawOnScreenSession.Toggle();

        /// <summary>Opens Draw on Screen over a screenshot taken now (issue #111), or brings the open
        /// session back to the front as <see cref="ToggleDrawOnScreen"/> does.</summary>
        public void ToggleDrawOnScreenshot() => DrawOnScreenSession.ToggleOnScreenshot();

        // the tool windows, for their tray items and hotkeys alike. Each window takes the
        // foreground itself as it opens (WindowNativeExtensions.ForceForeground): a hotkey swallowed
        // by the keyboard hook was never input to us, so a plain Activate would leave it behind the
        // app in front.
        public void ShowColorWheel() => NiceDialog.ShowColorViewer();

        public void ShowNewImageEditor() => EditorWindow.ShowSession(null);

        /// <summary>A no-op while recording is switched off, like <see cref="ToggleRecording"/>: the
        /// video editor leaves the app with it (and its hotkey is unregistered then anyway).</summary>
        public void ShowNewVideoEditor()
        {
            if (SettingsRoot.Current.Recording.IsEnabled)
                Prisc.UI.VideoEditor.VideoEditorWindow.ShowBlankProject();
        }

        /// <summary>One <see cref="SetupTrayIcon"/> for any number of hotkey changes made in the
        /// same dispatcher turn.</summary>
        private void QueueTrayRebuild()
        {
            if (_trayRebuildQueued)
                return;

            _trayRebuildQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _trayRebuildQueued = false;
                // disposing the manager on exit clears every status, which lands here too; the
                // tray is on its way out by then
                if (_hotkeys != null)
                    SetupTrayIcon();
            });
        }

        private void ApplyTheme()
        {
            RequestedThemeVariant = SettingsRoot.Current?.General?.Theme switch
            {
                AppTheme.Light => Avalonia.Styling.ThemeVariant.Light,
                AppTheme.Dark => Avalonia.Styling.ThemeVariant.Dark,
                _ => Avalonia.Styling.ThemeVariant.Default,
            };
        }

        /// <summary>
        /// Creates the <see cref="HotkeyManager"/> over the prisc_hotkeys-backed
        /// <see cref="NativeHotkeyHost"/> and wires the hotkey actions explicitly (mirroring the WPF
        /// App.SetupSettings wiring, adapted to what exists in this build). Gestures are read from
        /// settings; the OS keyboard hook itself starts lazily on the first registration, so no hook
        /// runs if no gestures are set.
        /// </summary>
        private void SetupGlobalHotkeys()
        {
            _hotkeys = new HotkeyManager(new NativeHotkeyHost(), SettingsRoot.Current.Hotkeys);

            // the screenshot hotkeys are this process's too, warm or not: StartCapture hands the
            // press to the standby capturer when one is waiting, else spawns a one-shot capturer
            _hotkeys.SetAction(HotkeyId.CaptureRegion, () => StartCapture(CaptureMode.Region));
            _hotkeys.SetAction(HotkeyId.CaptureFullscreen, () => StartCapture(CaptureMode.Screen));
            _hotkeys.SetAction(HotkeyId.CaptureActive, () => StartCapture(CaptureMode.Window));
            _hotkeys.SetAction(HotkeyId.FileUpload, () => UploadFilePrompt());
            _hotkeys.SetAction(HotkeyId.ClipboardUpload, () => UploadClipboard());
            _hotkeys.SetAction(HotkeyId.StartStopRecording, ToggleRecording);
            _hotkeys.SetAction(HotkeyId.ShareRegion, ToggleShareRegion);
            _hotkeys.SetAction(HotkeyId.DrawOnScreen, ToggleDrawOnScreen);
            _hotkeys.SetAction(HotkeyId.DrawOnScreenshot, ToggleDrawOnScreenshot);
            _hotkeys.SetAction(HotkeyId.ColorWheel, ShowColorWheel);
            _hotkeys.SetAction(HotkeyId.NewImageEditor, ShowNewImageEditor);
            _hotkeys.SetAction(HotkeyId.NewVideoEditor, ShowNewVideoEditor);

            // rebuild the tray menu whenever a gesture or its registration status changes, so the
            // shortcut text beside each item stays current (decision table #48 / §6). Statuses
            // change on their own schedule — the hook failing to start or coming back — and one
            // edit rebinds several actions, so the rebuilds are coalesced.
            _hotkeys.Changed += (s, e) => QueueTrayRebuild();

            HotkeyManager.Current = _hotkeys;
            ApplyFeatureHotkeys();
            ConfigureCaptureStandby();
            QueueTrayRebuild();

            SettingsRoot.Current.Capture.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(SettingsCapture.KeepCapturerWarm))
                    Dispatcher.UIThread.Post(ConfigureCaptureStandby);
            };
        }

        /// <summary>A hotkey for a feature the user switched off (Uploads, Recording, Shared
        /// Region or Draw on Screen Off) is
        /// unregistered rather than left to fire into a guard: it must not swallow its key, and
        /// the Hotkeys page hides its row for the same reason. Called at startup and again
        /// whenever either mode changes.</summary>
        private void ApplyFeatureHotkeys()
        {
            if (_hotkeys == null)
                return;

            var uploads = SettingsRoot.Current.Uploads.IsEnabled;
            _hotkeys.SetEnabled(HotkeyId.FileUpload, uploads);
            _hotkeys.SetEnabled(HotkeyId.ClipboardUpload, uploads);
            _hotkeys.SetEnabled(HotkeyId.StartStopRecording, SettingsRoot.Current.Recording.IsEnabled);
            _hotkeys.SetEnabled(HotkeyId.NewVideoEditor, SettingsRoot.Current.Recording.IsEnabled);
            _hotkeys.SetEnabled(HotkeyId.ShareRegion, SettingsRoot.Current.ShareRegion.IsEnabled);
            _hotkeys.SetEnabled(HotkeyId.DrawOnScreen, SettingsRoot.Current.DrawOnScreen.IsEnabled);
            _hotkeys.SetEnabled(HotkeyId.DrawOnScreenshot, SettingsRoot.Current.DrawOnScreen.IsEnabled);
        }

        /// <summary>
        /// Starts or stops the standby capturer: running while warm capture is on and has not
        /// faulted. It only changes how a capture starts (see <see cref="StartCapture"/>); the
        /// hotkeys stay registered here throughout, so no press falls through to the OS while
        /// the standby comes or goes. Called at startup, when the setting is toggled and on
        /// supervisor fallback, always on the UI thread.
        /// </summary>
        private void ConfigureCaptureStandby()
        {
            if (_hotkeys == null)
                return; // shutdown already ran; nothing left to (re)wire

            bool warm = SettingsRoot.Current.Capture.KeepCapturerWarm && !_captureWarmFaulted && !_exiting;
            lock (_captureStandbyLock)
            {
                if (warm && _captureStandby == null)
                    _captureStandby = new CaptureStandbySupervisor(OnCaptureStandbyFallback);
                else if (!warm && _captureStandby != null)
                {
                    _captureStandby.Dispose();
                    _captureStandby = null;
                }
            }
        }

        /// <summary>The supervisor's give-up signal (missing permission/binary, repeated
        /// crashes). Overrides warm capture off for the rest of this process — the saved
        /// setting is untouched, so a machine with a transient problem heals on restart.</summary>
        private void OnCaptureStandbyFallback() => Dispatcher.UIThread.Post(() =>
        {
            _captureWarmFaulted = true;
            ConfigureCaptureStandby();
        });

        private void ShutdownGlobalHotkeys()
        {
            try
            {
                lock (_captureStandbyLock)
                {
                    _captureStandby?.Dispose();
                    _captureStandby = null;
                }
            }
            catch { }
            try
            {
                _hotkeys?.Dispose(); // also disposes the underlying NativeHotkeyHost
                _hotkeys = null;
            }
            catch { }
        }

        public async Task ExitAppWithConfirmation()
        {
            if (SettingsRoot.Current?.General?.ConfirmClose == true)
            {
                var prompt = await NiceDialog.ShowVerifiableDialogAsync(null, NiceDialogIcon.Warning,
                    "If you close Prisc, it will stop any in-progress uploads and you will be unable to upload anything new.",
                    "Are you sure you wish to close Prisc?", "Close Prisc", "Cancel",
                    "Don't ask again");

                if (prompt.Result)
                {
                    // only honoured when the exit goes ahead: ticking the box and then backing out
                    // should not silently disable the prompt. ExitApp writes the settings file.
                    if (prompt.Verified)
                        SettingsRoot.Current.General.ConfirmClose = false;

                    ExitApp();
                }
            }
            else
            {
                ExitApp();
            }
        }

        /// <param name="keepOpenEditors">The exit is not one the user asked for (see
        /// <see cref="KeepOpenEditorsOnExit"/>): open editors are reopened on the next start.</param>
        public async void ExitApp(bool keepOpenEditors = false)
        {
            if (_exiting)
                return;
            _exiting = true;
            KeepOpenEditorsOnExit = keepOpenEditors;

            // finish/cancel an active recording FIRST (bounded by the capturer's stop timeout):
            // exiting mid-recording otherwise flushes a valid video.mp4 via stdin EOF but never
            // writes session.json — the recording would be invisible in Recents and its
            // directory would leak forever.
            try
            {
                if (VideoCapturePage.ActiveInstance is { } recording)
                    await recording.ShutdownAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Error finishing recording during exit: " + ex);
                SentryConfig.CaptureHandled(ex, "exit.finish-recording");
            }

            // and end an in-flight scrolling capture, for the opposite reason: it has no partial
            // artifact worth keeping, but its driver would otherwise carry on scrolling (and
            // photographing) whatever window it was pointed at after Prisc is gone.
            try
            {
                if (ScrollCapturePage.ActiveInstance is { } scrolling)
                    await scrolling.ShutdownAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Error stopping the scrolling capture during exit: " + ex);
                SentryConfig.CaptureHandled(ex, "exit.stop-scroll-capture");
            }

            // …and a live region share, for a third reason again: it has nothing to save, but its
            // helper owns a window a meeting app is actively broadcasting. Left alone it would keep
            // mirroring the user's screen into that meeting after Prisc is gone (stdin EOF does
            // eventually stop it, but only once this process has really died).
            try
            {
                if (ShareRegionPage.ActiveInstance is { } sharing)
                    await sharing.ShutdownAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Error stopping the region share during exit: " + ex);
                SentryConfig.CaptureHandled(ex, "exit.stop-share-region");
            }

            // Draw on Screen has nothing to save either; this just takes its topmost overlays down
            // in a known order (CloseAllWindows below would get there too, one window at a time).
            try
            {
                if (DrawOnScreenSession.ActiveInstance is { } drawing)
                    await drawing.ShutdownAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Error closing Draw on Screen during exit: " + ex);
                SentryConfig.CaptureHandled(ex, "exit.close-draw-on-screen");
            }

            // close all open windows first so per-window persistence runs before the process dies
            // (EditorWindow.Closing renders the session preview and clears OpenEditor unless
            // KeepOpenEditorsOnExit, §5.7).
            CloseAllWindows();

            ShutdownGlobalHotkeys();

            try { UpdateService.Default.Stop(); }
            catch { }

            try
            {
                if (SettingsRoot.Current != null)
                    SettingsService.Save(SettingsRoot.Current);
            }
            catch { }

            try { _trayIcon?.Dispose(); }
            catch { }

            try { _processor?.Dispose(); }
            catch { }

            Environment.Exit(0);
        }

        private void OnShutdownRequested(object sender, ShutdownRequestedEventArgs e)
        {
            // OS session ending / explicit lifetime shutdown — close editor windows so their
            // Closing persistence runs (§5.7), persist settings, release the single-instance
            // pipe, and let the shutdown proceed.

            // first: from here on every helper exit is the session going away, not a crash, and
            // this stops the standby capturer (SessionEnd.Began) before anything else can stall
            SessionEnd.Begin("ShutdownRequested");

            // the OS is ending the session, not the user closing Prisc: editors stay marked open.
            KeepOpenEditorsOnExit = true;

            // best-effort only (cannot await here without holding up the OS): the mp4 itself is
            // flushed by the recorder on stdin EOF regardless (§1.2); this races to also register
            // the session so the recording shows up in Recents on the next launch.
            try
            {
                _ = VideoCapturePage.ActiveInstance?.ShutdownAsync();
            }
            catch { }

            // likewise best-effort for a live region share: there is nothing to save, only a mirror
            // window to take down before the machine logs out from under it. Even if this does not
            // get to finish, the helper treats stdin EOF as "quit" once our process dies.
            try
            {
                _ = ShareRegionPage.ActiveInstance?.ShutdownAsync();
            }
            catch { }

            try
            {
                _ = DrawOnScreenSession.ActiveInstance?.ShutdownAsync();
            }
            catch { }

            CloseAllWindows();

            ShutdownGlobalHotkeys();

            try { UpdateService.Default.Stop(); }
            catch { }

            try
            {
                if (SettingsRoot.Current != null)
                    SettingsService.Save(SettingsRoot.Current);
            }
            catch { }

            try { _processor?.Dispose(); }
            catch { }
        }

        private void CloseAllWindows()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                return;

            foreach (var window in desktop.Windows.ToArray())
            {
                try { window.Close(); }
                catch { }
            }
        }

        /// <summary>The user "launched" Prisc while it was already running (Windows second
        /// instance with no args, macOS reopen). The shortcut does whatever the user asked it to
        /// (<see cref="SettingsGeneral.ShortcutClick"/>), which is the same set of actions the
        /// tray icon offers and matches what a cold start does in App.Startup.</summary>
        private void OnShortcutLaunchedWhileRunning()
        {
            switch (SettingsRoot.Current?.General?.ShortcutClick ?? ClickAction.OpenSettings)
            {
                case ClickAction.CaptureRegion:
                    StartCapture();
                    break;
                case ClickAction.DoNothing:
                    break;
                default:
                    ShowMainWindowForAppActivation();
                    break;
            }
        }

        /// <summary>Bring back whatever is already on screen: the
        /// main window if it is up (without yanking the user off their tab), otherwise the
        /// editors they have open. Only when nothing is showing does this open the main window
        /// on Recents.</summary>
        private void ShowMainWindowForAppActivation()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                if (desktop.Windows.OfType<MainWindow>().Any(w => w.IsVisible))
                {
                    PageManager.Current.GetSettingsPage().Open();
                    return;
                }

                // no main window, but the user still has editors open — "launch Prisc" then means
                // "show me the Prisc I already have", which is what the Dock does for every other
                // app. Opening a main window nobody asked for on top of them is the wrong answer.
                var open = desktop.Windows.Where(w => w.IsVisible && IsUserEditingWindow(w)).ToArray();
                if (open.Length > 0)
                {
                    // all of them come forward (that is what a mac reopen means), but the one the
                    // user was last in is raised last so it keeps the focus.
                    foreach (var window in open.OrderBy(w => w.IsActive))
                    {
                        if (window.WindowState == WindowState.Minimized)
                            window.WindowState = WindowState.Normal;

                        window.Activate();
                    }

                    return;
                }
            }

            PageManager.Current.GetSettingsPage().Open(SettingsPageTab.RecentSessions);
        }

        /// <summary>Windows the user works in, as opposed to the transient HUD pieces that ride
        /// along with a capture (recording border/toolbar, scroll status) and the dialogs owned by
        /// a parent window. Only these keep an activation from opening the main window.</summary>
        private static bool IsUserEditingWindow(Window window)
            => window is EditorWindow or Prisc.UI.VideoEditor.VideoEditorWindow;

        private async void OnFilesReceived(string[] filePaths)
        {
            Debug.WriteLine("Files received from secondary instance: " + String.Join(", ", filePaths));

            // the Explorer / Finder "Upload with Prisc" entries and the command line have no way
            // of knowing uploads were switched off; a silent drop would look like a lost file.
            if (!SettingsRoot.Current.Uploads.IsEnabled)
            {
                await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Information,
                    "Uploads are turned off in Prisc's settings, so nothing was uploaded. You can turn them back on from the Uploads page.",
                    "Uploads are off");
                return;
            }

            await UploadManager.UploadSeveralFiles(filePaths);
        }

        /// <summary>"Edit with Prisc" / Open With (and the <c>edit</c> command line): opens each
        /// image in the image editor (see <see cref="EditorFileOpener"/>).</summary>
        private static void OnEditFilesReceived(string[] filePaths)
        {
            Debug.WriteLine("Files to edit received: " + String.Join(", ", filePaths));
            _ = EditorFileOpener.OpenFilesAsync(filePaths);
        }

        // macOS file activations (Open With, a drop on the Dock icon). Avalonia raises them as soon
        // as AppKit hands them over, which on a cold start can be before Startup has loaded the
        // settings or the sessions, so they wait here until it has.
        private readonly List<string> _pendingFileActivations = new();
        private bool _fileActivationsReady;
        private bool _fileActivationsSeen;

        private void SubscribeFileActivations()
        {
            if (this.TryGetFeature<IActivatableLifetime>() is not { } activatable)
                return;

            activatable.Activated += (s, e) =>
            {
                if (e is not FileActivatedEventArgs files)
                    return;

                var paths = files.Files?.Select(f => f.TryGetLocalPath()).Where(p => !String.IsNullOrEmpty(p)).ToArray()
                            ?? Array.Empty<string>();
                if (paths.Length == 0)
                    return;

                Dispatcher.UIThread.Post(() =>
                {
                    _fileActivationsSeen = true;
                    _pendingFileActivations.AddRange(paths);
                    FlushFileActivations();
                });
            };
        }

        private void FlushFileActivations()
        {
            if (!_fileActivationsReady || _pendingFileActivations.Count == 0)
                return;

            var paths = _pendingFileActivations.ToArray();
            _pendingFileActivations.Clear();
            OnEditFilesReceived(paths);
        }

        private async void UploadFilePrompt()
        {
            if (!SettingsRoot.Current.Uploads.IsEnabled)
                return;

            var files = await NiceDialog.ShowSelectFilesDialog(null, "Select files to upload",
                SettingsRoot.Current.General.LastSavePath, true);

            if (files != null)
                await UploadManager.UploadSeveralFiles(files);
        }

        /// <summary>Uploads the current clipboard contents (image, else text), mirroring the WPF
        /// Paste() hotkey handler.</summary>
        private async void UploadClipboard()
        {
            if (!SettingsRoot.Current.Uploads.IsEnabled)
                return;

            var clipboard = GetPrimaryClipboard();

            try
            {
                var (bitmap, _) = await ClipboardImpl.GetClipboardCanvasData(clipboard);
                if (bitmap != null)
                {
                    await UploadManager.UploadImage(bitmap, "Clipboard Upload");
                    return;
                }

                var text = clipboard != null ? await clipboard.TryGetTextAsync() : null;
                if (!String.IsNullOrEmpty(text))
                {
                    await UploadManager.UploadText(text, "Clipboard Upload");
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Clipboard upload failed: " + ex);
                SentryConfig.CaptureHandled(ex, "upload.clipboard");
            }

            await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Information,
                "The clipboard does not contain content that can be uploaded.", "Nothing to upload");
        }

        // decision table #68: replaces WPF DispatcherUnhandledException.
        //
        // Sentry's own integrations already cover AppDomain.UnhandledException and
        // TaskScheduler.UnobservedTaskException, so those two are left alone. The Avalonia
        // dispatcher is Sentry's blind spot — nothing else observes it, and marking the event
        // Handled keeps it from ever reaching the AppDomain — so it is reported explicitly.
        // Every SentryConfig call is a no-op in debug builds.
        private void SetupExceptionHandling()
        {
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                if (Debugger.IsAttached) Debugger.Break();
                Debug.WriteLine("AppDomainUnhandledException: " + e.ExceptionObject);
            };

            TaskScheduler.UnobservedTaskException += (sender, e) =>
            {
                Debug.WriteLine("UnobservedTaskException: " + e.Exception);
                e.SetObserved();
            };

            Dispatcher.UIThread.UnhandledException += (sender, e) =>
            {
                if (Debugger.IsAttached) Debugger.Break();
                e.Handled = true;
                Debug.WriteLine("DispatcherUnhandledException: " + e.Exception);
                SentryConfig.CaptureUnhandled(e.Exception, "Dispatcher.UnhandledException");
                NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Error, e.Exception.ToString(), "An error has occurred.");
            };
        }

        private static void KillOtherPriscProcess()
        {
            var current = Process.GetCurrentProcess();
            var processes = Process.GetProcessesByName(current.ProcessName).Where(p => p.Id != current.Id).ToArray();

            foreach (var p in processes)
            {
                try { p.Kill(); }
                catch { }
            }

            foreach (var p in processes)
            {
                try { p.WaitForExit(3000); }
                catch { }
            }
        }
    }
}
