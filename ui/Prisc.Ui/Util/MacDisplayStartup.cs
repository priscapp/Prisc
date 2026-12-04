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
    public static class MacDisplayStartup
    {
        private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

        /// <summary>Blocks until the interop screen list (<c>CGGetActiveDisplayList</c> on macOS)
        /// reports an active display, for at most a minute. See the overload.</summary>
        public static bool WaitForActiveDisplay() =>
            WaitForActiveDisplay(() => NativeScreens.List().Length, MaxWait, PollInterval);

        /// <summary>
        /// Polls <paramref name="countDisplays"/> until it reports at least one display, for at most
        /// <paramref name="maxWait"/>. An <see cref="InteropException"/> from it counts as "not yet"
        /// (the list can fail while the displays are coming up); an
        /// <see cref="InteropUnavailableException"/> returns at once, since no wait fixes a missing
        /// library and App startup reports that on its own. True when a display was found; false
        /// when the caller should start anyway.
        /// </summary>
        public static bool WaitForActiveDisplay(Func<int> countDisplays, TimeSpan maxWait, TimeSpan pollInterval)
        {
            ArgumentNullException.ThrowIfNull(countDisplays);
            var waited = Stopwatch.StartNew();
            string lastError = null;
            while (true)
            {
                try
                {
                    if (countDisplays() > 0)
                    {
                        if (waited.Elapsed >= pollInterval)
                            AppLog.Info($"MacDisplayStartup: an active display appeared after {waited.Elapsed.TotalSeconds:0.#} s");
                        return true;
                    }
                }
                catch (InteropUnavailableException ex)
                {
                    AppLog.Info("MacDisplayStartup: the interop library is unavailable, not waiting for a display: " + ex.Message);
                    return false;
                }
                catch (InteropException ex)
                {
                    // log each distinct failure once, not every poll
                    if (ex.Message != lastError)
                        AppLog.Info("MacDisplayStartup: listing the screens failed: " + ex.Message);
                    lastError = ex.Message;
                }

                if (waited.Elapsed >= maxWait)
                {
                    AppLog.Info($"MacDisplayStartup: still no active display after {maxWait.TotalSeconds:0.#} s; starting anyway");
                    return false;
                }

                Thread.Sleep(pollInterval);
            }
        }
    }
}
