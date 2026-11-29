using System;
using System.Collections.Generic;

namespace Prisc.Interop
{
    /// <summary>Process-wide native state: the FFmpeg library directory, the package identity and the
    /// launch that sheds it (<c>prisc_process_*</c>).</summary>
    public static unsafe class ProcessNative
    {
        /// <summary>
        /// Makes the FFmpeg libraries in <paramref name="directory"/> loadable by absolute path, on
        /// every OS (<c>prisc_process_prepare_ffmpeg_dir</c>): Windows adds the directory to the DLL
        /// search path (process-wide, last caller wins; empty restores the default) so avcodec's own
        /// imports resolve beside it; macOS loads the closure of the FFmpeg dylibs over their
        /// <c>@rpath</c> dependencies first, since the payload carries no rpath of its own. Returns
        /// the number of images loaded (0 on Windows and Linux, and for a directory without FFmpeg).
        /// Throws <see cref="InteropException"/> for a path with a NUL or when Windows refuses the
        /// directory. Any thread.
        /// </summary>
        public static int PrepareFfmpegDirectory(string directory)
        {
            InteropLibrary.Require();
            byte[] utf8 = Utf8.Bytes(directory ?? String.Empty);
            uint loaded;
            fixed (byte* p = utf8)
            {
                Native.Check(NativeMethods.prisc_process_prepare_ffmpeg_dir(p, (nuint)utf8.Length, &loaded),
                    "prisc_process_prepare_ffmpeg_dir");
            }
            return (int)loaded;
        }

        /// <summary>
        /// The MSIX package full name this process was created under, or null when it has no package
        /// identity (a normal launch). Windows only: elsewhere, and when Windows refuses to answer,
        /// throws <see cref="InteropException"/> (<see cref="InteropStatus.Unsupported"/>,
        /// <see cref="InteropStatus.Os"/> with the code). Any thread.
        /// </summary>
        public static string? PackageFullName()
        {
            InteropLibrary.Require();
            PriscString name = default;
            var status = Native.Check(NativeMethods.prisc_process_package_full_name_windows(&name),
                "prisc_process_package_full_name_windows");
            string value = Utf8.Take(ref name);
            return status == InteropStatus.Ok ? value : null;
        }

        /// <summary>
        /// Starts <paramref name="exePath"/> (absolute) with <paramref name="arguments"/> without this
        /// process's package identity, by having explorer.exe do the CreateProcess
        /// (<c>prisc_process_launch_unpackaged_windows</c>). A process this one creates itself from inside
        /// the sparse package's install root would inherit the identity, and with it the package's
        /// taskbar identity. Each argument arrives in the child's argv exactly as given (the native side
        /// quotes them); the working directory is the exe's directory. There is no handle to the child.
        /// <list type="bullet">
        /// <item><see cref="UnpackagedLaunchOutcome.Launched"/>: Explorer accepted the request.</item>
        /// <item><see cref="UnpackagedLaunchOutcome.ExplorerUnreachable"/>: no desktop shell to ask;
        /// nothing was launched. <paramref name="error"/> says why.</item>
        /// <item><see cref="UnpackagedLaunchOutcome.ExplorerFailed"/>: Explorer was asked and reported a
        /// failure, which may have come after it created the process. <paramref name="error"/> carries
        /// the HRESULT.</item>
        /// </list>
        /// Throws <see cref="InteropException"/> for a relative or empty path, a NUL in any string
        /// (<see cref="InteropStatus.InvalidArg"/>) and off Windows (<see cref="InteropStatus.Unsupported"/>).
        /// Any thread: the native side scopes its own COM apartment, and an existing STA is fine.
        /// </summary>
        public static UnpackagedLaunchOutcome LaunchUnpackaged(string exePath, IReadOnlyList<string> arguments, out InteropException? error)
        {
            ArgumentNullException.ThrowIfNull(exePath);
            ArgumentNullException.ThrowIfNull(arguments);
            InteropLibrary.Require();
            byte[] exe = Utf8.Bytes(exePath);
            // NUL-separated; an argument holding a NUL itself throws, as the field count no longer matches
            byte[] args = Utf8.Bytes(String.Join('\0', arguments));
            byte reached = 0;
            int status;
            fixed (byte* pExe = exe)
            fixed (byte* pArgs = args)
            {
                status = NativeMethods.prisc_process_launch_unpackaged_windows(pExe, (nuint)exe.Length, pArgs, (nuint)args.Length,
                    (uint)arguments.Count, &reached);
            }

            if (status == (int)InteropStatus.Os)
            {
                error = Native.Failure(status, nameof(NativeMethods.prisc_process_launch_unpackaged_windows));
                return reached != 0 ? UnpackagedLaunchOutcome.ExplorerFailed : UnpackagedLaunchOutcome.ExplorerUnreachable;
            }

            Native.Check(status, nameof(NativeMethods.prisc_process_launch_unpackaged_windows));
            error = null;
            return UnpackagedLaunchOutcome.Launched;
        }
    }

    /// <summary>How <see cref="ProcessNative.LaunchUnpackaged"/> ended.</summary>
    public enum UnpackagedLaunchOutcome
    {
        /// <summary>Explorer accepted the request; the process starts without package identity.</summary>
        Launched = 0,

        /// <summary>Explorer could not be reached (not running or restarting, another user): nothing
        /// was launched, so the caller may carry on another way.</summary>
        ExplorerUnreachable = 1,

        /// <summary>Explorer was asked and reported a failure; the process may or may not have
        /// started.</summary>
        ExplorerFailed = 2,
    }
}
