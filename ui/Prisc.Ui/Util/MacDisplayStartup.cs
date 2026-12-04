using System;
using System.Diagnostics;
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
    /// display before Avalonia starts.
    /// </summary>
    internal static class MacDisplayStartup
    {
        private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

        private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

        // CGError CGGetActiveDisplayList(uint32_t maxDisplays, CGDirectDisplayID *activeDisplays, uint32_t *displayCount);
        // a null list with max 0 only counts
        [DllImport(CoreGraphics)]
        private static extern int CGGetActiveDisplayList(uint maxDisplays, IntPtr activeDisplays, out uint displayCount);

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
    }
}
