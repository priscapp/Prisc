using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Prisc.Ipc;

namespace Prisc.UI
{
    /// <summary>
    /// Knows when the OS session is ending (logoff, restart, shutdown) or this process is being
    /// shut down with it, so helper processes dying from under us are not reported as crashes and
    /// not restarted into a window station that refuses them.
    /// <para>
    /// Windows tears a session down process by process, in no order we control, so a helper is
    /// often killed before the shell hears anything. Two shell-side signals then arrive late or
    /// not at all: Avalonia raises the lifetime's <c>ShutdownRequested</c> from
    /// WM_QUERYENDSESSION on its message window, but a forced logoff or shutdown (EWX_FORCE, as
    /// Windows Update restarts and <c>shutdown /f</c> use) never sends WM_QUERYENDSESSION, and
    /// Avalonia ignores the WM_ENDSESSION that does follow. So this also listens for both on a
    /// window of its own, and callers that see a helper die are expected to give a session end a
    /// moment to announce itself (<see cref="WaitAsync"/>) before calling it a crash — and to
    /// treat a helper that could not even start (<see cref="HelperFailure.SessionEnded"/>) as the
    /// session ending too.
    /// </para>
    /// </summary>
    internal static class SessionEnd
    {
        private const uint WM_QUERYENDSESSION = 0x0011;
        private const uint WM_ENDSESSION = 0x0016;

        private static readonly object Gate = new();
        private static TaskCompletionSource _ended = NewSignal();
        private static Window _listener;

        /// <summary>Raised (once per session end, on the UI thread when it comes from Windows)
        /// when the session starts ending.</summary>
        public static event Action Began;

        /// <summary>True from the first sign of the session ending (or this process being shut down
        /// with it) until a logoff that was cancelled says so.</summary>
        public static bool IsUnderway
        {
            get
            {
                lock (Gate)
                    return _ended.Task.IsCompleted;
            }
        }

        /// <summary>Listens for WM_QUERYENDSESSION / WM_ENDSESSION. Windows only; call once on the
        /// UI thread after Avalonia is up.</summary>
        public static void Initialize()
        {
            if (!OperatingSystem.IsWindows() || _listener != null)
                return;

            // A never-shown window, like ScreenCacheSentinel's: Avalonia creates its HWND in the
            // constructor, and both messages go to every top-level window, visible or not. Not
            // Avalonia's own message window, which has no hook.
            _listener = new Window
            {
                Title = "Prisc session-end listener",
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            Win32Properties.AddWndProcHookCallback(_listener, WndProcHook);
        }

        private static IntPtr WndProcHook(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // never handled: the answer to WM_QUERYENDSESSION stays the default "yes", and
            // whether a logoff may go ahead is Avalonia's call (it asks the lifetime)
            if (msg == WM_QUERYENDSESSION || (msg == WM_ENDSESSION && wParam != IntPtr.Zero))
                Begin(msg == WM_QUERYENDSESSION ? "WM_QUERYENDSESSION" : "WM_ENDSESSION");
            else if (msg == WM_ENDSESSION)
                Cancelled();
            return IntPtr.Zero;
        }

        /// <summary>Marks the session as ending and raises <see cref="Began"/> the first time.
        /// Also called by the lifetime's shutdown request, which on Windows is the same
        /// WM_QUERYENDSESSION and on macOS the app being quit (logout included).</summary>
        public static void Begin(string source)
        {
            bool first;
            lock (Gate)
                first = _ended.TrySetResult();
            if (!first)
                return;

            Debug.WriteLine("Session ending (" + source + "); helper exits from here on are expected");
            try
            {
                Began?.Invoke();
            }
            catch (Exception ex)
            {
                // nothing may stop the rest of the shutdown handling, and nothing will report it
                Debug.WriteLine("Session-end handler failed: " + ex);
            }
        }

        /// <summary>WM_ENDSESSION(FALSE): another app vetoed the logoff and the session goes on.</summary>
        private static void Cancelled()
        {
            lock (Gate)
            {
                if (_ended.Task.IsCompleted)
                    _ended = NewSignal();
            }
            Debug.WriteLine("Session end cancelled");
        }

        /// <summary>True when <paramref name="failure"/> or <see cref="IsUnderway"/> already says the
        /// session is ending.</summary>
        public static bool Explains(HelperFailure failure) => failure == HelperFailure.SessionEnded || IsUnderway;

        /// <summary>
        /// Gives a session end <paramref name="window"/> to make itself known: true as soon as it
        /// does (or if it already has), false once the window passes. For a helper that just died
        /// with no explanation, before treating that as a crash: during logoff the helper is
        /// routinely killed a moment before the shell is told.
        /// </summary>
        public static async Task<bool> WaitAsync(TimeSpan window, CancellationToken ct = default)
        {
            Task ended;
            lock (Gate)
                ended = _ended.Task;
            if (ended.IsCompleted)
                return true;

            try
            {
                await ended.WaitAsync(window, ct).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
