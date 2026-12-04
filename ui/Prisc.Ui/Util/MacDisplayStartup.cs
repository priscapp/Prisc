using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Prisc
{
    /// <summary>
    /// macOS start-up with no display to render to (CLOWD-K). Avalonia.Native's render timer
    /// (<c>PlatformRenderTimer.mm</c>, 12.1.5) is a <c>CVDisplayLinkCreateWithActiveCGDisplays</c>,
    /// whose CVReturn reaches managed code as "Avalonia.Native was not able to start the
    /// RenderTimer. Native error code is: -6661" (<c>kCVReturnInvalidArgument</c>) from inside
    /// <c>AppBuilder.Setup</c>, crashing the app. It happens to the login item: launched before the
    /// displays are up, or on a closed-lid/headless Mac with none at all. So: wait for an active
    /// display before Avalonia starts, and should the timer still fail, relaunch a few times
    /// rather than crash.
    /// </summary>
    internal static class MacDisplayStartup
    {
        private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

        /// <summary>How long a relaunch waits after this process has exited, on top of its own
        /// display wait.</summary>
        private const int RelaunchDelaySeconds = 10;

        /// <summary>Relaunches in one chain before giving up: with the wait in each, a display
        /// that has not come up in roughly four minutes is not coming.</summary>
        private const int MaxRelaunches = 3;

        /// <summary><c>--display-retry=N</c>: carried by the Nth relaunch, stripped by
        /// Program.ConsumeStartupFlags like the other launch-origin flags.</summary>
        private const string RetryArgPrefix = "--display-retry=";

        private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

        // CGError CGGetActiveDisplayList(uint32_t maxDisplays, CGDirectDisplayID *activeDisplays, uint32_t *displayCount);
        // a null list with max 0 only counts
        [DllImport(CoreGraphics)]
        private static extern int CGGetActiveDisplayList(uint maxDisplays, IntPtr activeDisplays, out uint displayCount);

        public static bool IsRetryArg(string arg) =>
            arg != null && arg.StartsWith(RetryArgPrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>Blocks until CoreGraphics reports an active display, for at most a minute.
        /// Returns at once when there is one, or when the count cannot be read (that must never
        /// keep the app from starting).</summary>
        public static void WaitForActiveDisplay()
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                var count = ActiveDisplayCount();
                if (count != 0)
                {
                    if (waited.Elapsed >= PollInterval)
                        AppLog.Info($"MacDisplayStartup: an active display appeared after {waited.Elapsed.TotalSeconds:0} s");
                    return;
                }

                if (waited.Elapsed >= MaxWait)
                {
                    AppLog.Info($"MacDisplayStartup: still no active display after {MaxWait.TotalSeconds:0} s; starting anyway");
                    return;
                }

                Thread.Sleep(PollInterval);
            }
        }

        /// <summary>The number of active displays, or null when it cannot be read.</summary>
        private static uint? ActiveDisplayCount()
        {
            try
            {
                var error = CGGetActiveDisplayList(0, IntPtr.Zero, out var count);
                if (error == 0)
                    return count;

                AppLog.Info("MacDisplayStartup: CGGetActiveDisplayList failed with CGError " + error);
                return null;
            }
            catch (Exception ex)
            {
                // the framework is part of every macOS; failing to bind it is a defect worth seeing
                SentryConfig.CaptureHandled(ex, "startup.display-probe");
                return null;
            }
        }

        /// <summary>True for the render-timer failure of Avalonia.Native, matched on its own
        /// (English, not localized) message anywhere in the chain.</summary>
        public static bool IsRenderTimerFailure(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is InvalidOperationException && e.Message.Contains("not able to start the RenderTimer", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// After the render timer failed: starts a shell that waits for this process to exit, then
        /// a little longer, and opens the app again with the same arguments plus a retry count —
        /// unless this chain already relaunched <see cref="MaxRelaunches"/> times, in which case the
        /// app just exits. Reported on the first failure of a chain and when it gives up, not on
        /// every relaunch in between. The caller returns from Main straight after.
        /// </summary>
        public static void RelaunchOrGiveUp(Exception ex, string[] launchArgs)
        {
            var attempt = launchArgs.Where(IsRetryArg)
                                    .Select(a => Int32.TryParse(a.AsSpan(RetryArgPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
                                    .DefaultIfEmpty(0)
                                    .Max();

            if (attempt == 0)
                SentryConfig.CaptureHandled(ex, "startup.render-timer");

            if (attempt >= MaxRelaunches)
            {
                AppLog.Info($"MacDisplayStartup: the render timer failed again after {attempt} relaunches; giving up");
                SentryConfig.CaptureHandled(ex, "startup.render-timer-gave-up");
                return;
            }

            try
            {
                var target = OwnBundle() ?? Environment.ProcessPath
                             ?? throw new InvalidOperationException("Could not determine the path of the running executable.");

                // $1 pid, $2 delay, $3 bundle or executable, the rest are the app's own arguments
                const string script =
                    "pid=$1; delay=$2; target=$3; shift 3; " +
                    "while kill -0 \"$pid\" 2>/dev/null; do sleep 0.2; done; " +
                    "sleep \"$delay\"; " +
                    "if [ -d \"$target\" ]; then exec /usr/bin/open -n \"$target\" --args \"$@\"; else exec \"$target\" \"$@\"; fi";

                var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
                foreach (var a in new[] { "-c", script, "sh", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                             RelaunchDelaySeconds.ToString(CultureInfo.InvariantCulture), target })
                    psi.ArgumentList.Add(a);
                foreach (var a in launchArgs.Where(a => !IsRetryArg(a)))
                    psi.ArgumentList.Add(a);
                psi.ArgumentList.Add(RetryArgPrefix + (attempt + 1).ToString(CultureInfo.InvariantCulture));

                using var _ = Process.Start(psi);
                AppLog.Info($"MacDisplayStartup: the render timer failed ({ex.Message}); relaunching ({attempt + 1}/{MaxRelaunches})");
            }
            catch (Exception relaunchEx)
            {
                AppLog.Info("MacDisplayStartup: could not relaunch: " + relaunchEx);
                SentryConfig.CaptureHandled(relaunchEx, "startup.render-timer-relaunch");
            }
        }

        /// <summary>The <c>.app</c> bundle this executable runs from
        /// (<c>X.app/Contents/MacOS/exe</c>), or null outside one (a dev build).</summary>
        private static string OwnBundle()
        {
            var macOs = Path.GetDirectoryName(Environment.ProcessPath ?? "");
            var contents = Path.GetDirectoryName(macOs ?? "");
            var bundle = Path.GetDirectoryName(contents ?? "");
            return bundle != null && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                   && String.Equals(Path.GetFileName(macOs), "MacOS", StringComparison.Ordinal)
                   && String.Equals(Path.GetFileName(contents), "Contents", StringComparison.Ordinal)
                ? bundle
                : null;
        }
    }
}
