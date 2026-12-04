using System;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Skia;
using Prisc.Config;
using Prisc.Drawing;
using Prisc.Legacy;
using Prisc.UI;
using Prisc.UI.Legacy;
using Velopack;

namespace Prisc
{
    internal static class Program
    {
        /// <summary>Set by the Velopack first-run hook: this is the first launch after an install,
        /// so the settings window opens instead of going straight to the tray.</summary>
        public static bool IsVelopackFirstRun { get; private set; }

        /// <summary>Marks a launch nobody asked for: the OS login item (AutoStartManager registers
        /// it with this flag) and the updater's restart after a background update both carry it, and
        /// it is the only thing that keeps a window from opening. Every other launch is a user
        /// action — clicking the icon has to look like it did something.</summary>
        public const string AutoStartedArg = "--autostarted";

        /// <summary>Restart argument for an explicit "Restart to Update": the relaunched process
        /// opens the About page, where the freshly installed version is shown.</summary>
        public const string UpdatedRestartArg = "--updated";

        /// <summary>What builds before <see cref="AutoStartedArg"/> passed for a background update
        /// restart. Still consumed so an update applied by the old build comes up in the tray.</summary>
        private const string LegacySilentUpdateRestartArg = "--applied-background-update";

        /// <summary>True when the process was started by the OS at login or relaunched by the
        /// updater in the background — no window should open.</summary>
        public static bool IsAutoStarted { get; private set; }

        /// <summary>True when the process was relaunched by an explicit "Restart to Update" click.</summary>
        public static bool IsUpdateRestart { get; private set; }

        // Initialization code. Don't use any Avalonia, third-party APIs or any
        // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
        // yet and stuff might break.
        [STAThread]
        public static void Main(string[] args)
        {
            // first of all: an "Open with" launch arrives with the shell extension's package
            // identity, which must not stay with the app (priscapp/Prisc#83). It hands its
            // arguments to the running Prisc or to an unpackaged relaunch and exits, before
            // anything else in this process has started.
            // Velopack's log is not set up yet this early (VelopackApp.Run below does that), so
            // its lines are held by AppLog: written to that log here when this process exits, or
            // flushed once Run has returned when it carries on.
            if (Prisc.Util.PackagedLaunch.TryHandOff(args))
            {
                AppLog.FlushPendingToDefaultLog();
                return;
            }

            // the legacy migrations (settings copy-forward in the Velopack update hook, sessions at
            // startup) log what they did or skipped to a log that survives a Release build.
            LegacyClowd.LogSink = AppLog.Info;

            // a telemetry opt-out set under the old variable name keeps working; set at process
            // level before anything reads it, so child processes inherit the new name too.
            LegacyClowd.BridgeTelemetryOptOut(SentryConfig.OptOutVariable);

            // First thing in the process, so a crash anywhere below is reported — including inside
            // the Velopack hooks. Disposing flushes the queue on a normal exit; the hook paths
            // terminate the process instead, which is why the panic-time flush lives in the SDK's
            // own shutdown handling rather than here.
            using var sentry = SentryConfig.Init();

            // Velopack hooks (install/update/uninstall) must run before anything else; Run()
            // exits the process when invoked with a hook argument.
            var velopack = VelopackApp.Build()
                                      .OnFirstRun(_ => IsVelopackFirstRun = true);

            // fast callbacks are Windows-only, which is exactly the platform where auto-start is on
            // by default (SettingsGeneral.DefaultRegisterAutoStart). Registering here means the login
            // item exists before Prisc first runs, and is gone again after an uninstall even though
            // the settings file lingers.
            if (OperatingSystem.IsWindows())
            {
                velopack = velopack
                    .OnAfterInstallFastCallback(_ =>
                    {
                        AutoStartManager.TrySetEnabled(true);
                        // the verbs default on (an older settings file that says otherwise is
                        // reconciled at first startup); the cheap flag writes go first
                        ShellExtFlags.Sync(new SettingsRoot());
                        SparsePackageManager.TrySetEnabled(true);
                    })
                    // the sparse package embeds the app version, so every update has to re-register
                    // the bumped MSIX (which also retro-installs the Win11 menu on installs that
                    // predate it). Hooks run in a fresh process before App ever loads settings, so
                    // read the file directly — unlike install, an update must respect a user who
                    // turned these off (a corrupt file falls back to the same defaults install uses).
                    .OnAfterUpdateFastCallback(_ =>
                    {
                        // an update from the pre-rename app leaves its Run value behind
                        LegacyClowdShellCleanup.RunRegistryCleanup();

                        // also copies the pre-rename settings forward (SettingsService.Load())
                        SettingsRoot settings;
                        try
                        {
                            // a recovery here repairs the file before App's load sees it, so it
                            // is reported here or not at all
                            settings = SettingsService.Load(out var recoveredFrom);
                            if (recoveredFrom != null)
                                SentryConfig.CaptureHandled(recoveredFrom, "settings.load-recovered");
                        }
                        catch { settings = new SettingsRoot(); }

                        AutoStartManager.Sync(settings.General.RegisterAutoStart);

                        // the shell extension is part of the install (its verbs and Open With), so
                        // it is always re-registered at the new version; the settings only decide
                        // which of its verbs show, through the flags.
                        ClassicContextMenuCleanup.Run();
                        ShellExtFlags.Sync(settings);
                        SparsePackageManager.Sync(true);

                        // last: it can wait on the deployment service, and the hook is killed after
                        // 15s, which must never cost the registrations above. Startup retries whatever it misses.
                        LegacyClowdShellCleanup.RunPackageCleanup();
                    })
                    // the settings file outlives an uninstall, so all registrations have to be torn
                    // down explicitly here or they linger pointing at a deleted executable.
                    .OnBeforeUninstallFastCallback(_ =>
                    {
                        AutoStartManager.TrySetEnabled(false);
                        ClassicContextMenuCleanup.Run();
                        ShellExtFlags.Remove();
                        SparsePackageManager.TrySetEnabled(false);
                        LegacyClowdShellCleanup.RunRegistryCleanup();
                        LegacyClowdShellCleanup.RunPackageCleanup();
                    });
            }

            velopack.Run();

            // the lines logged before Velopack's locator existed (PackagedLaunch)
            AppLog.FlushPending();

            // a macOS install upgraded across the rename still lives at Clowd.app; the first start
            // moves it to Prisc.app and comes back from there with the same arguments.
            if (LegacyClowdShellCleanup.TryRelaunchFromRenamedBundle(args))
                return;

            // Records whether this process was accidentally started with the shell extension's
            // package identity (priscapp/Prisc#83) — the one launch-origin difference that is
            // invisible from the outside once the app is running.
            if (OperatingSystem.IsWindows())
                SparsePackageManager.ReportProcessIdentity();

            // what a relaunch after a failed render-timer start passes on (see below)
            var launchArgs = args ?? Array.Empty<string>();

            args = ConsumeStartupFlags(args);

            // the editor stores fonts by plain family name; these two ship with the app, so
            // resolve their names to the embedded faces instead of whatever the OS has installed
            FontUtil.RegisterEmbeddedFamily(EditorFonts.Text, "fonts:Inter#Inter");
            FontUtil.RegisterEmbeddedFamily(EditorFonts.Numeric, "avares://Prisc.Ui/Assets/Fonts#Cascadia Mono");

            // single-instance enforcement (MutexArgsForwarder) and argument forwarding happens
            // in App.OnFrameworkInitializationCompleted (NiceDialog needs the Avalonia platform
            // initialized for the unresponsive-instance error paths).
            // macOS: Avalonia's render timer is a CVDisplayLink over the active displays, which
            // cannot be created while there are none (CLOWD-K) — so wait for one first.
            if (OperatingSystem.IsMacOS())
                MacDisplayStartup.WaitForActiveDisplay();

            try
            {
                BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            }
            catch (Exception ex) when (OperatingSystem.IsMacOS() && MacDisplayStartup.IsRenderTimerFailure(ex))
            {
                // the display went away again, or the wait ran out. Avalonia cannot retry in this
                // process (the timer marks itself registered before trying, and setup runs once),
                // so a fresh process tries again; nothing single-instance is held yet to block it.
                MacDisplayStartup.RelaunchOrGiveUp(ex, launchArgs);
            }
        }

        /// <summary>Strips the launch-origin flags off the command line and records them. What is
        /// left is the app's CLI surface, <c>upload "path" ...</c> or legacy bare paths (see
        /// <see cref="CliArgs"/> / MutexArgsForwarder), so a forwarded second instance never carries
        /// them across.</summary>
        private static string[] ConsumeStartupFlags(string[] args)
        {
            if (args == null || args.Length == 0)
                return args;

            bool IsFlag(string arg, string flag) => String.Equals(arg, flag, StringComparison.OrdinalIgnoreCase);

            IsAutoStarted = args.Any(a => IsFlag(a, AutoStartedArg) || IsFlag(a, LegacySilentUpdateRestartArg));
            IsUpdateRestart = args.Any(a => IsFlag(a, UpdatedRestartArg));

            return args.Where(a => !IsFlag(a, AutoStartedArg)
                                   && !IsFlag(a, LegacySilentUpdateRestartArg)
                                   && !IsFlag(a, UpdatedRestartArg)
                                   && !IsFlag(a, Prisc.Util.PackagedLaunch.RelaunchedArg)
                                   && !MacDisplayStartup.IsRetryArg(a))
                       .ToArray();
        }

        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<App>()
                         .UsePlatformDetect()
                         // Inter 4.1's text cut, embedded from Assets/Fonts/Inter (written by
                         // tools/capture-fonts/build.py) under the same "fonts:Inter" key the
                         // Avalonia.Fonts.Inter package used, so "fonts:Inter#Inter" resolves as before.
                         .ConfigureFonts(fonts => fonts.AddFontCollection(new EmbeddedFontCollection(
                             new Uri("fonts:Inter", UriKind.Absolute),
                             new Uri("avares://Prisc.Ui/Assets/Fonts/Inter", UriKind.Absolute))))
                         // Registering only adds the family; this makes it what every control
                         // without its own FontFamily draws in, on every OS. The Rust capture
                         // overlay bundles the same Inter release (crates/prisc_capture/assets/fonts),
                         // so its button panel reads like the C# strips.
                         .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
                         // tray-resident: launch without a dock icon; MacDockIcon flips the
                         // activation policy to Regular whenever a real window opens.
                         .With(new MacOSPlatformOptions { ShowInDock = false })
                         // Stencil buffers make Skia rasterise paths with multisampling instead of its
                         // analytic coverage, which is what turned every 16 px stroked icon soft in
                         // Avalonia 12.1.0 (AvaloniaUI/Avalonia#21899; the default flipped back to
                         // false in 12.1.2). Pinned here so a future default cannot flip it again —
                         // the strips and the editors are icon-heavy and the clipping speed-up is
                         // not worth the blur.
                         .With(new SkiaOptions { UseStencilBuffers = false })
                         .LogToTrace();
    }
}
