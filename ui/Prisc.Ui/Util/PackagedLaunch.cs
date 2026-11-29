using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Prisc.Interop;

namespace Prisc.Util
{
    /// <summary>
    /// Gets Prisc out of the shell extension's package identity, first thing in Main. The sparse
    /// package (SparsePackageManager) declares Prisc's "Open with" associations, and Windows starts
    /// a packaged association's target with that package's identity: Prisc.exe, the Velopack stub,
    /// runs <c>current\Prisc.Ui.exe edit "path"</c> as <c>Prisc.ShellExtension</c>. A process with
    /// that identity gets the blank taskbar icon of priscapp/Prisc#83, and so would every helper it
    /// starts (identity is inherited inside the package's external location). So a packaged start
    /// hands its arguments on and exits:
    /// <list type="number">
    /// <item>to the Prisc already running, over the single-instance pipe (MutexArgsForwarder). A
    /// sparse package's app is full trust, not an AppContainer, so its named objects are the same
    /// session-wide ones an unpackaged Prisc creates — the mutex and the pipe are found as usual;</item>
    /// <item>else to a fresh <c>Prisc.Ui.exe</c> with the same arguments, started by explorer.exe
    /// (<see cref="ProcessNative.LaunchUnpackaged"/>), which comes up without the identity.</item>
    /// </list>
    /// When there is no desktop shell to ask, this process carries on as itself: a wrong taskbar
    /// icon beats a file that does not open. When Explorer took the request and then reported a
    /// failure, the child may exist already, so this process exits as it would have. The relaunch carries
    /// <see cref="RelaunchedArg"/>, which Program strips, and a process carrying it never hands off
    /// again, so the two can never chase each other.
    /// </summary>
    internal static class PackagedLaunch
    {
        /// <summary>Marks the process <see cref="TryHandOff"/> started; never relaunched from.</summary>
        public const string RelaunchedArg = "--relaunched";

        /// <summary>True when the arguments went elsewhere and this process should exit now.
        /// Never throws.</summary>
        public static bool TryHandOff(string[] args)
        {
            if (!OperatingSystem.IsWindows())
                return false;

            args ??= Array.Empty<string>();

            // the guard against a loop, and Velopack's hook launches, which must run here
            if (args.Any(a => String.Equals(a, RelaunchedArg, StringComparison.OrdinalIgnoreCase)
                              || a.StartsWith("--veloapp", StringComparison.OrdinalIgnoreCase)))
                return false;

            string identity;
            try
            {
                identity = ProcessNative.PackageFullName();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("PackagedLaunch: could not read the package identity: " + ex.Message);
                return false;
            }

            if (identity == null)
                return false;

            AppLog.Info("PackagedLaunch: started with package identity " + identity + "; handing off");

            if (TryForwardToRunningInstance(args))
                return true;

            try
            {
                var exe = Environment.ProcessPath
                          ?? throw new InvalidOperationException("Could not determine the path of the running executable.");
                var relaunchArgs = args.Append(RelaunchedArg).ToArray();
                var outcome = ProcessNative.LaunchUnpackaged(exe, relaunchArgs, out var error);
                if (outcome == UnpackagedLaunchOutcome.Launched)
                    return true;

                if (outcome == UnpackagedLaunchOutcome.ExplorerFailed)
                {
                    // Explorer was reached and may already have created the child, so carrying on
                    // could open the file twice; the shell extension follows the same rule
                    AppLog.Info("PackagedLaunch: Explorer reported a failure after taking the relaunch ("
                                + (error?.Message ?? "no detail") + "); exiting in case it started anyway");
                    return true;
                }

                // ExplorerUnreachable: nothing was launched, so this process opens the file itself
                AppLog.Info("PackagedLaunch: Explorer could not be reached (" + (error?.Message ?? "no detail")
                            + "); carrying on with the package identity");
            }
            catch (Exception ex)
            {
                AppLog.Info("PackagedLaunch: relaunch through Explorer failed: " + ex.Message + "; carrying on with the package identity");
            }

            return false;
        }

        private static bool TryForwardToRunningInstance(string[] args)
        {
            try
            {
                if (!Mutex.TryOpenExisting(Constants.PriscMutex, out var running))
                    return false;
                running.Dispose();

                MutexArgsForwarder.SendArgsToRunningInstanceAsync(args).GetAwaiter().GetResult();
                return true;
            }
            catch (Exception ex)
            {
                // an unresponsive instance: the relaunch below meets it at startup, which knows how
                // to deal with one (App.SetupMutex)
                AppLog.Info("PackagedLaunch: could not hand the arguments to the running Prisc: " + ex.Message);
                return false;
            }
        }
    }
}
