using System;

namespace Prisc.Ipc
{
    /// <summary>Why a helper run did not end with a terminal event (HELPER_PROTOCOL.md §7.2).</summary>
    public enum HelperFailure
    {
        /// <summary>The run ended with a terminal non-error event.</summary>
        None,

        /// <summary>The process could not be started, or exited before <c>hello</c>.</summary>
        StartFailed,

        /// <summary>No <c>hello</c> within <see cref="HelperStartOptions.HelloTimeout"/>.</summary>
        HelloTimeout,

        /// <summary><c>hello</c> named another envelope version, catalog or catalog hash: a broken
        /// install or a stale dev build.</summary>
        ProtocolMismatch,

        /// <summary>The helper reported a fatal <c>error</c>.</summary>
        FatalError,

        /// <summary>Exit code 3 with no terminal event: macOS Screen Recording is not granted.</summary>
        NoScreenPermission,

        /// <summary>Exit code 4 with no terminal event: the desktop screenshot failed.</summary>
        CaptureFailed,

        /// <summary>Exit code 7 with no terminal event: inference is unavailable.</summary>
        InferenceUnavailable,

        /// <summary>The process exited without a terminal event, for any other reason.</summary>
        Crashed,

        /// <summary>Windows would not let the process start because the session is logging off
        /// (<see cref="HelperExitCodes.DllInitFailedLogoff"/>). Not a crash: nothing a restart or
        /// a crash report can do anything about.</summary>
        SessionEnded,

        /// <summary><see cref="HelperClient{TEvent, TCommand}.StopAsync"/> had to kill it.</summary>
        Timeout,
    }

    /// <summary>How a helper run ended: the terminal event (or fatal error) if there was one, the exit
    /// code, the failure classification and the tail of the helper's log.</summary>
    /// <param name="Terminal">The terminal event or fatal error; null when none arrived.</param>
    /// <param name="ExitCode">Null when the process could not be observed exiting.</param>
    /// <param name="Failure"><see cref="HelperFailure.None"/> only when <paramref name="Terminal"/> is a
    /// non-error terminal event.</param>
    public sealed record HelperOutcome<TEvent>(TEvent Terminal, int? ExitCode, HelperFailure Failure, string StderrTail)
    {
        /// <summary>The fatal error, when that is how the run ended.</summary>
        public IIpcError Error => Terminal as IIpcError;

        /// <summary>A one-line description for logs and error reports.</summary>
        public string Describe()
        {
            var exit = ExitCode is int code ? FormattableString.Invariant($"exit code {code}") : "exit code unknown";
            return Failure switch
            {
                HelperFailure.None => "finished (" + exit + ")",
                HelperFailure.FatalError => Error?.Message ?? "failed",
                HelperFailure.Timeout => "did not stop in time and was killed",
                _ => Failure + " (" + exit + ")",
            };
        }
    }

    /// <summary>Helper exit codes as reports show them, including those that do not come from
    /// the helper itself (<see cref="HelperExit"/> holds the ones it chooses).</summary>
    public static class HelperExitCodes
    {
        /// <summary><c>STATUS_DLL_INIT_FAILED_LOGOFF</c> (0xC000026B): the loader refused to
        /// initialize user32 in a process created while its window station was shutting down. A
        /// helper (re)started during logoff or shutdown ends with it before running any code.</summary>
        public const int DllInitFailedLogoff = unchecked((int)0xC000026B);

        /// <summary>An exit code as Sentry tags and logs show it: always hex, since the codes
        /// that matter most here are Windows NTSTATUS values (0xC0000005, 0xC000026B), which are
        /// unrecognizable as signed decimals.</summary>
        public static string Format(int? exitCode) =>
            exitCode is int code ? "0x" + unchecked((uint)code).ToString("X8", System.Globalization.CultureInfo.InvariantCulture) : "unknown";
    }

    /// <summary>A helper could not be started: it failed to spawn, never said <c>hello</c>, said the wrong
    /// one, or exited first. The process has already been killed.</summary>
    public sealed class HelperStartException : Exception
    {
        public HelperStartException(HelperFailure failure, string message, int? exitCode = null, Exception inner = null)
            : base(message, inner)
        {
            Failure = failure;
            ExitCode = exitCode;
        }

        public HelperFailure Failure { get; }

        public int? ExitCode { get; }
    }

    /// <summary>The helper answered a command with a non-fatal <c>error</c> (<c>bad_command</c>,
    /// <c>rejected</c> or <c>failed</c>) instead of its reply.</summary>
    public sealed class HelperCommandException : Exception
    {
        public HelperCommandException(IIpcError error)
            : base(error?.Message ?? "The helper refused the command.")
        {
            Error = error;
        }

        public IIpcError Error { get; }
    }

    /// <summary>The run's terminal event (a final <c>done</c>, a fatal error) arrived while a command
    /// was still waiting for its reply. <see cref="Terminal"/> is that event, so a caller can report
    /// why the helper ended (a <c>done{failed}</c> carries the reason) instead of only that it did.</summary>
    public sealed class HelperEndedException : InvalidOperationException
    {
        public HelperEndedException(object terminal)
            : base(terminal is IIpcError error && !String.IsNullOrEmpty(error.Message)
                ? error.Message
                : "The helper ended before it answered.")
        {
            Terminal = terminal;
        }

        /// <summary>The terminal event, as the helper's event type.</summary>
        public object Terminal { get; }
    }
}
