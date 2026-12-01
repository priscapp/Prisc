using System;
using System.Collections.Generic;
using System.Diagnostics;
using Velopack.Locators;
using Velopack.Logging;

namespace Prisc
{
    /// <summary>
    /// A line that has to survive a Release build. <c>Debug.WriteLine</c> compiles away there, so a
    /// one-off decision on a user's machine (a migration skipped, an update ignored) would leave no
    /// trace; this also writes it to Velopack's own log file, the one persistent text log the
    /// shell has (on Windows <c>%LOCALAPPDATA%\velopack\velopack_&lt;AppId&gt;.log</c>), next to
    /// what the installer and updater record.
    /// </summary>
    /// <remarks>
    /// <para>For rare, decision-level lines only: Sentry stays exceptions-only
    /// (<see cref="SentryConfig"/>), and anything chatty belongs in <c>Debug.WriteLine</c>.</para>
    /// <para>Velopack's log exists only once <c>VelopackApp.Run()</c> has set up its locator, and
    /// some lines come earlier (<see cref="Util.PackagedLaunch"/>, the first thing in
    /// <see cref="Program.Main"/>). Those are held here: <see cref="FlushPending"/> writes them out
    /// once the locator is set, and a process that exits before that point hands them to
    /// <see cref="FlushPendingToDefaultLog"/>, which opens the same log the locator would.</para>
    /// </remarks>
    internal static class AppLog
    {
        // a few lines at most in practice; the cap only guards a build whose locator never appears
        private const int MaxPending = 200;
        private static readonly List<string> _pending = new();

        public static void Info(string message)
        {
            Debug.WriteLine(message);

            try
            {
                if (VelopackLocator.IsCurrentSet && VelopackLocator.Current?.Log is { } log)
                {
                    // keep the order: whatever waited goes out before this line
                    WritePending(log);
                    log.Info(message);
                    return;
                }

                lock (_pending)
                {
                    if (_pending.Count < MaxPending)
                        _pending.Add(DateTime.Now.ToString("HH:mm:ss.fff") + " (before startup) " + message);
                }
            }
            catch
            {
                // logging must never take down the caller
            }
        }

        /// <summary>Writes the lines held from before Velopack's locator existed. Call once
        /// <c>VelopackApp.Run()</c> has returned; a no-op until the locator is set.</summary>
        public static void FlushPending()
        {
            try
            {
                if (VelopackLocator.IsCurrentSet && VelopackLocator.Current?.Log is { } log)
                    WritePending(log);
            }
            catch
            {
                // logging must never take down the caller
            }
        }

        /// <summary>For a process that exits before <c>VelopackApp.Run()</c>: writes the held lines
        /// through a locator built the way Velopack builds its own (the same log file), without
        /// making it the process's current one.</summary>
        public static void FlushPendingToDefaultLog()
        {
            try
            {
                lock (_pending)
                {
                    if (_pending.Count == 0)
                        return;
                }

                if (VelopackLocator.CreateDefaultForPlatform()?.Log is { } log)
                    WritePending(log);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("AppLog: the early lines could not be written: " + ex.Message);
            }
        }

        private static void WritePending(IVelopackLogger log)
        {
            string[] lines;
            lock (_pending)
            {
                if (_pending.Count == 0)
                    return;
                lines = _pending.ToArray();
                _pending.Clear();
            }

            foreach (var line in lines)
                log.Info(line);
        }
    }
}
