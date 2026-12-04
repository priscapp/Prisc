using System;
using System.Diagnostics;
using System.Threading;
using Prisc.Interop;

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

        /// <summary>Blocks until the interop screen list (<c>CGGetActiveDisplayList</c> on macOS)
        /// reports an active display, for at most a minute. Returns at once when there is one, or
        /// when the list cannot be read (that must never keep the app from starting).</summary>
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
        private static int? ActiveDisplayCount()
        {
            try
            {
                return NativeScreens.List().Length;
            }
            catch (InteropUnavailableException ex)
            {
                // App startup reports a missing interop library on its own; just don't block here
                AppLog.Info("MacDisplayStartup: the interop library is unavailable: " + ex.Message);
                return null;
            }
            catch (InteropException ex)
            {
                AppLog.Info("MacDisplayStartup: listing the screens failed: " + ex.Message);
                return null;
            }
        }
    }
}
