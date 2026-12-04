using System;

namespace Prisc.Interop
{
    /// <summary>The current user's MSIX packages through Windows' PackageManager
    /// (<c>prisc_package_*</c>): what <c>Get-AppxPackage</c>, <c>Add-AppxPackage</c> and
    /// <c>Remove-AppxPackage</c> do, without a PowerShell process.</summary>
    /// <remarks>Every deployment failure throws <see cref="InteropException"/> with
    /// <see cref="InteropStatus.Os"/>, the deployment HRESULT in <see cref="InteropException.NativeCode"/>
    /// (<c>DeploymentResult.ExtendedErrorCode</c>: 0x80070005 access denied, 0x80073CF9 install failed,
    /// 0x80073D02 package in use, ...) and the deployment service's own error text in the message;
    /// <see cref="IsDeploymentFailure"/> and <see cref="IsTimeout"/> classify one. Off Windows every call
    /// throws <see cref="InteropStatus.Unsupported"/>, and without the library
    /// <see cref="InteropUnavailableException"/>. Any thread: the native side scopes its own COM
    /// apartment, and an existing STA is fine.</remarks>
    public static unsafe class PackageDeployment
    {
        /// <summary>The <see cref="InteropException.NativeCode"/> of a deployment that did not finish
        /// within its timeout and was cancelled: <c>HRESULT_FROM_WIN32(ERROR_TIMEOUT)</c>.</summary>
        public static int TimeoutHResult => unchecked((int)NativeMethods.PRISC_PACKAGE_TIMEOUT_HRESULT);

        /// <summary>The version (<c>major.minor.build.revision</c>) of the current user's package
        /// named <paramref name="packageName"/>, the highest if several are registered, or null when
        /// none is (<c>prisc_package_registered_version_windows</c>).</summary>
        public static string? RegisteredVersion(string packageName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
            InteropLibrary.Require();
            byte[] name = Utf8.Bytes(packageName);
            PriscString version = default;
            InteropStatus status;
            fixed (byte* p = name)
            {
                status = Native.Check(NativeMethods.prisc_package_registered_version_windows(p, (nuint)name.Length, &version),
                    nameof(NativeMethods.prisc_package_registered_version_windows));
            }

            string value = Utf8.Take(ref version);
            return status == InteropStatus.Ok ? value : null;
        }

        /// <summary>Registers the package at <paramref name="msixPath"/> for the current user, its
        /// content at <paramref name="externalLocation"/> (<c>Add-AppxPackage -ExternalLocation</c>),
        /// and waits for the deployment (<c>prisc_package_add_windows</c>). Both paths are absolute.
        /// <paramref name="forceAppShutdown"/> is <c>-ForceApplicationShutdown</c>;
        /// <paramref name="forceUpdateFromAnyVersion"/> is <c>-ForceUpdateFromAnyVersion</c>, which also
        /// allows a downgrade. A deployment still running after <paramref name="timeout"/> is cancelled
        /// and throws with <see cref="TimeoutHResult"/>.</summary>
        public static void Add(string msixPath, string externalLocation, bool forceAppShutdown, bool forceUpdateFromAnyVersion, TimeSpan timeout)
        {
            ArgumentNullException.ThrowIfNull(msixPath);
            ArgumentNullException.ThrowIfNull(externalLocation);
            uint timeoutMs = TimeoutMs(timeout);
            InteropLibrary.Require();
            byte[] msix = Utf8.Bytes(msixPath);
            byte[] root = Utf8.Bytes(externalLocation);
            fixed (byte* pMsix = msix)
            fixed (byte* pRoot = root)
            {
                Native.Check(NativeMethods.prisc_package_add_windows(pMsix, (nuint)msix.Length, pRoot, (nuint)root.Length,
                        forceAppShutdown ? (byte)1 : (byte)0, forceUpdateFromAnyVersion ? (byte)1 : (byte)0, timeoutMs),
                    nameof(NativeMethods.prisc_package_add_windows));
            }
        }

        /// <summary>Removes every package of the current user named <paramref name="packageName"/>
        /// (<c>Get-AppxPackage -Name x | Remove-AppxPackage</c>, <c>prisc_package_remove_windows</c>),
        /// all within the one <paramref name="timeout"/>. Returns how many were removed: 0 when there
        /// were none, which is not an error.</summary>
        public static int Remove(string packageName, TimeSpan timeout)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
            uint timeoutMs = TimeoutMs(timeout);
            InteropLibrary.Require();
            byte[] name = Utf8.Bytes(packageName);
            uint removed = 0;
            fixed (byte* p = name)
            {
                Native.Check(NativeMethods.prisc_package_remove_windows(p, (nuint)name.Length, timeoutMs, &removed),
                    nameof(NativeMethods.prisc_package_remove_windows));
            }
            return (int)removed;
        }

        /// <summary>Whether <paramref name="ex"/> is a failure the deployment stack itself reported
        /// (<see cref="InteropStatus.Os"/> from one of these calls, a timeout included): an
        /// environment problem such as policy or a broken AppX service, not a fault in the caller's
        /// arguments or in the library.</summary>
        public static bool IsDeploymentFailure(Exception ex)
            => ex is InteropException { Status: InteropStatus.Os } ie && ie.Operation.StartsWith("prisc_package_", StringComparison.Ordinal);

        /// <summary>Whether <paramref name="ex"/> is a deployment that did not finish in time.</summary>
        public static bool IsTimeout(Exception ex) => IsDeploymentFailure(ex) && (int)((InteropException)ex).NativeCode == TimeoutHResult;

        private static uint TimeoutMs(TimeSpan timeout)
        {
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be positive.");
            // rounded up, so a sub-millisecond timeout is not the zero the native side refuses
            return (uint)Math.Min(Math.Ceiling(timeout.TotalMilliseconds), UInt32.MaxValue - 1);
        }
    }
}
