using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Prisc.Interop;
using Velopack.Locators;

namespace Prisc.UI
{
    /// <summary>
    /// Registers the shell extension: "Upload with Prisc" and "Edit with Prisc" in Explorer's
    /// right-click menu, and Prisc's "Open with" entries for images and videos. The package is part
    /// of an installed Prisc rather than a setting: it is registered on install and kept at the
    /// app's version (startup and the update hook re-register it), and only the uninstall hook
    /// removes it. The settings — <see cref="Prisc.Config.SettingsRoot.ShouldRegisterExplorerContextMenu"/>
    /// and <see cref="Prisc.Config.SettingsEditor.RegisterExplorerEditVerb"/> — only show or hide the
    /// two verbs, through <see cref="ShellExtFlags"/>.
    ///
    /// Windows 11 only shows packaged apps in its compact right-click menu, so this registers a
    /// sparse MSIX package: an unpackaged manifest-only package whose ExternalLocation points at the
    /// Velopack install root, declaring the IExplorerCommand COM server in <c>prisc_shell_ext.dll</c>.
    /// This is the only kind of entry Prisc registers: Explorer lists a packaged command under
    /// "Show more options" too, so the classic registry verb earlier builds wrote would only
    /// duplicate it there (<see cref="ClassicContextMenuCleanup"/> removes those). On Windows 10
    /// and in dev builds this manager is simply unsupported, every operation is a quiet no-op, and
    /// there is no Explorer entry at all.
    ///
    /// Registration goes through Windows' PackageManager in prisc_interop
    /// (<see cref="PackageDeployment"/>): the plain net11.0 TFM has no WinRT projection for it, and
    /// the <c>powershell.exe</c> this used to spawn is missing or blocked on some machines. The DLL
    /// ships named for the extension crate's own version
    /// (<c>PriscShellExt_1.2.0.dll</c>, independent of the app version) and is copied out of
    /// <c>current\</c> to the install root under that same name: Explorer's file lock can never
    /// block Velopack's directory swap, an unchanged extension needs no copy at all across app
    /// updates, and a changed one arrives under a fresh filename that a lock on the old copy
    /// cannot block. Stale copies are swept opportunistically once nothing references them.
    /// </summary>
    public static class SparsePackageManager
    {
        private const string PackageName = "Prisc.ShellExtension";
        private const string MsixFileName = "PriscShellExt.msix";

        // CI names the shipped dll PriscShellExt_<crate version>.dll and stamps the same name
        // into the manifest's com:Class Path; this pattern must match both (it also catches the
        // unversioned name from pre-1.0 development builds, so those get swept too).
        private const string DllSearchPattern = "PriscShellExt*.dll";

        // the manifest's Application Executable, resolved against ExternalLocation (the install
        // root): Velopack's root launcher stub. vpk names that stub after --packTitle (falling back
        // to --packId), NOT after --mainExe, so it is Prisc.exe; keep this, the manifest's
        // Executable and release.yml's --packTitle in step. Velopack runs the --veloapp-updated
        // hook before it extracts the new root stub, so on a root upgraded from the old name the
        // stub does not exist yet during that hook; registration then waits for the next startup.
        public const string RootStubFileName = "Prisc.exe";

        // Velopack fast-callback hooks are killed after 15s, but the interactive paths (settings
        // checkbox, startup sync) can afford to wait out a slow deployment service. A deployment
        // still running at this point is cancelled, and fails as a timeout.
        internal static readonly TimeSpan DeploymentTimeout = TimeSpan.FromSeconds(90);

        // in the install root (PathConstants.AppDataRoot), so an uninstall takes it along and every
        // process of the install (the Velopack hooks included) shares it
        private const string FailureRecordFileName = ".shellext-deployment.txt";

        // Deployment refuses concurrent operations on one package, and the settings checkbox can
        // be toggled faster than a registration takes: serialize the work behind this lock and
        // let whichever state was requested last be the one that ends up applied.
        private static readonly object _packageLock = new object();
        private static volatile bool _requestedEnabled;

        /// <summary>Raised after every <see cref="TrySetEnabled"/> (and whenever a read changes
        /// <see cref="LastKnownIsEnabled"/>), so the settings page can show <see cref="LastError"/>
        /// or update its caption.</summary>
        public static event EventHandler StateChanged;

        /// <summary>The error from the most recent failed apply, or null if the last one worked.</summary>
        public static string LastError { get; private set; }

        /// <summary>
        /// Records this process's package identity (Sentry tag <c>package_identity</c> plus a
        /// debug line): "none" for a normal launch, the sparse package's full name when the
        /// process was created as that package's application. The latter is the priscapp/Prisc#83
        /// failure — the shell extension's surrogate carries the package identity, and Windows
        /// hands it to any child a packaged process creates inside the package's external
        /// location (the install root) regardless of the breakaway attribute, which is why the
        /// extension launches the app through Explorer instead (prisc_platform::launch).
        /// Never throws.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static void ReportProcessIdentity()
        {
            string identity;
            try
            {
                // sized natively in two passes, so no name is too long for a buffer
                identity = Prisc.Interop.ProcessNative.PackageFullName() ?? "none";
            }
            catch (Prisc.Interop.InteropException ex) when (ex.NativeCode != 0)
            {
                // the Win32 code GetCurrentPackageFullName returned, as this tag always carried it
                identity = "error " + ex.NativeCode;
            }
            catch (Exception ex)
            {
                identity = "error " + ex.GetType().Name;
            }

            Debug.WriteLine("SparsePackageManager: process package identity: " + identity);
            SentryConfig.SetTag("package_identity", identity);
        }

        /// <summary>The registration state as of the last read or apply. UI code renders this —
        /// <see cref="IsEnabled"/> asks the deployment service and must stay off the UI thread.</summary>
        public static bool LastKnownIsEnabled { get; private set; }

        /// <summary>Sparse packages need Win11, a real Velopack install to point ExternalLocation
        /// at, and the MSIX shipped next to the executable — dev builds fail all three, so nothing
        /// here ever touches the machine's package registrations in a debug session.</summary>
        public static bool IsSupported
        {
            get
            {
                if (!OperatingSystem.IsWindows() || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                    return false;

                var locator = VelopackLocator.Current;
                if (locator == null || locator.CurrentlyInstalledVersion == null || String.IsNullOrEmpty(locator.RootAppDir))
                    return false;

                return File.Exists(Path.Combine(AppContext.BaseDirectory, MsixFileName));
            }
        }

        /// <summary>Whether the sparse package is currently registered. Returns false (rather than
        /// throwing) if the state can't be read. Asks the deployment service — never call on the UI
        /// thread; UI code should render <see cref="LastKnownIsEnabled"/> instead.</summary>
        public static bool IsEnabled() => GetRegisteredVersion() != null;

        /// <summary>The version of the registered package (e.g. "4.1.5.0"), or null when it is not
        /// registered or the state can't be read. Asks the deployment service — never call on the
        /// UI thread.</summary>
        public static string GetRegisteredVersion()
        {
            try
            {
                // the platform analyzer only flows OperatingSystem.IsWindows() guards written out
                // in full, so this cannot be phrased as a check against IsSupported alone.
                if (OperatingSystem.IsWindows() && IsSupported)
                    return GetRegisteredVersionWindows();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SparsePackageManager: failed to read sparse package state: " + ex);
                Report(ex, "shellreg.read-sparse-package");
            }

            return null;
        }

        /// <summary>Registers or unregisters the sparse package. Returns false and sets
        /// <see cref="LastError"/> on failure; the modern context menu is a convenience, so no
        /// call site treats a failure as fatal. An explicit request (the install and uninstall
        /// hooks, a settings toggle through <see cref="Sync"/>): it always tries, even when this
        /// version already failed to register. Asks the deployment service — never call on the UI
        /// thread.</summary>
        public static bool TrySetEnabled(bool enabled)
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                    return false;

                // Win10, dev builds and loose builds quietly do nothing rather than error — the
                // settings page hides the checkbox on those machines.
                if (!IsSupported)
                    return false;

                // publish the request before queueing so a caller that overtakes us in the lock
                // can see it, and re-read it inside: an older request must not undo a newer one.
                _requestedEnabled = enabled;
                bool applied, completed;
                lock (_packageLock)
                {
                    applied = _requestedEnabled;
                    completed = SetEnabledWindows(applied);
                }

                // a deferred registration leaves the state as it was; the next Sync retries it
                if (completed)
                {
                    UpdateLastKnown(applied);
                    if (applied)
                        UpdateFailureRecord(r => r.ClearFailedRegistration());
                }
                LastError = null;
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SparsePackageManager: failed to apply sparse package: " + ex);
                LastError = ex.Message;

                // the deployment service refused (policy, a broken AppX service): retrying on every
                // start changes nothing, so automatic syncs stop for this app version. A timeout is
                // not such a refusal: the service waits on processes that still have the package
                // loaded (Explorer's dllhost surrogate after a right-click; seen past 90 s on a
                // dev machine, "Failed to reach state PackagesInUseClosed"), which a later start
                // usually finds gone, so startup keeps retrying it.
                if (enabled && PackageDeployment.IsDeploymentFailure(ex) && !PackageDeployment.IsTimeout(ex))
                {
                    AppLog.Info("SparsePackageManager: registration failed; startup stops retrying it until the next "
                                + "app version or a settings change: " + ex.Message);
                    UpdateFailureRecord(r => r.SetFailedRegistration(ex.Message));
                }

                Report(ex, "shellreg.apply-sparse-package");
                return false;
            }
            finally
            {
                StateChanged?.Invoke(null, EventArgs.Empty);
            }
        }

        /// <summary>Reconciles the deployment state with the saved setting — at startup and after
        /// every update, since the package version tracks the app version and a stale registration
        /// keeps launching whatever the manifest was generated against. Never throws. Asks the
        /// deployment service — call from a background thread (or a Velopack hook).
        ///
        /// Once the deployment service has refused this app version's registration, an automatic
        /// sync (startup, the update hook) no longer tries: the failure is an environment problem
        /// that a retry on every start only re-reports. A registration that timed out is not
        /// recorded (the service was most likely waiting on a process that had the package
        /// loaded), so the next start tries again, in the background, at the cost of up to
        /// <see cref="DeploymentTimeout"/>. It leaves the recorded error in <see cref="LastError"/>
        /// for the settings page instead. A new app version tries once more, and
        /// <paramref name="userInitiated"/> (the user changed one of the extension's settings)
        /// always tries.</summary>
        public static void Sync(bool enabled, bool userInitiated = false)
        {
            if (!IsSupported)
                return;

            // hold the gate across the read and the apply so a toggle cannot land between them
            // and get reverted by a decision made from the older state (the lock is reentrant,
            // so the TrySetEnabled calls below re-enter it on this thread).
            lock (_packageLock)
            {
                // a read is cheap (milliseconds) and is what notices a registration that came
                // about some other way, so even a sync that will not retry makes it
                var registered = GetRegisteredVersion();

                if (enabled)
                {
                    if (registered != null && registered == ExpectedPackageVersion())
                    {
                        // registered after all (a later attempt, the install hook, by hand): a
                        // recorded failure is stale
                        UpdateFailureRecord(r => r.ClearFailedRegistration());
                        if (LastError != null)
                        {
                            LastError = null;
                            StateChanged?.Invoke(null, EventArgs.Empty);
                        }
                    }
                    else if (!userInitiated && LoadFailureRecord().FailedRegistration is { } failed)
                    {
                        Debug.WriteLine("SparsePackageManager: this version's registration already failed; not retrying: " + failed);
                        LastError = failed;
                        StateChanged?.Invoke(null, EventArgs.Empty);
                    }
                    else
                    {
                        TrySetEnabled(true);
                    }
                }
                else if (registered != null)
                {
                    TrySetEnabled(false);
                }
            }
        }

        /// <summary>Applies the requested state. Returns false when a registration was deferred
        /// because the install root has no <see cref="RootStubFileName"/> yet.</summary>
        [SupportedOSPlatform("windows")]
        private static bool SetEnabledWindows(bool enabled)
        {
            var root = VelopackLocator.Current.RootAppDir;

            if (!enabled)
            {
                PackageDeployment.Remove(PackageName, DeploymentTimeout);

                // best-effort: Explorer/dllhost may still have the extension loaded; a leftover
                // DLL is inert once the package is gone and is swept again on the next apply.
                SweepStaleDllsWindows(root, null);
                return true;
            }

            if (!File.Exists(Path.Combine(root, RootStubFileName)))
            {
                Debug.WriteLine("SparsePackageManager: " + RootStubFileName + " is not in " + root
                                + " yet; registration deferred to the next startup");
                return false;
            }

            var sourceDll = FindShippedDllWindows();
            var installedDll = Path.Combine(root, Path.GetFileName(sourceDll));

            // same filename = same extension version = same bytes in any real install, so app
            // updates that don't touch the extension never write (or fight a lock on) the root
            // copy at all; the hash check only matters for dev builds rebuilt without a bump.
            CopyExtensionDll(sourceDll, installedDll);

            // the copy tolerates a locked target because the DLL already there still works, but
            // with no DLL at all the registration would only produce a menu entry that does
            // nothing — fail loudly instead, so the settings page reports it.
            if (!File.Exists(installedDll))
                throw new FileNotFoundException("The shell extension could not be copied to " + installedDll
                                                + ", so the context menu was not registered.", installedDll);

            // the logos Explorer draws for the package, before the registration that may read them
            CopyPackageAssetsWindows(root);

            // adding a package updates it in place when the version went up, but re-adding the same
            // version is an error — and the DLL refresh above is all a same-version apply needs.
            var registered = GetRegisteredVersionWindows();
            if (registered != ExpectedPackageVersion())
            {
                // opting out of experimental builds can move the app *down* a version, which a
                // plain add refuses; sideloaded packages take this in either direction.
                var forceUpdateFromAnyVersion = registered != null;

                // Explorer's dllhost surrogate keeps the extension loaded long after a
                // right-click, and an update of an in-use package either fails (0x80073D02) or
                // waits on it indefinitely; shutting the surrogate down (ForceAppShutdown) is
                // harmless — the menu handler just reloads on the next right-click.
                PackageDeployment.Add(Path.Combine(AppContext.BaseDirectory, MsixFileName), root, forceAppShutdown: true,
                    forceUpdateFromAnyVersion, DeploymentTimeout);
            }

            // only sweep once the fresh registration is in force, so a failed apply never
            // deletes the copy an older still-active registration is pointing at
            SweepStaleDllsWindows(root, Path.GetFileName(installedDll));
            return true;
        }

        /// <summary>The version-named extension DLL shipped in <c>current\</c> next to the app
        /// (e.g. <c>PriscShellExt_1.2.0.dll</c>). Its filename doubles as the install-root target
        /// name and matches the manifest's <c>com:Class Path</c>, both stamped by CI from the
        /// crate version.</summary>
        [SupportedOSPlatform("windows")]
        private static string FindShippedDllWindows()
        {
            string best = null;
            foreach (var candidate in Directory.EnumerateFiles(AppContext.BaseDirectory, DllSearchPattern))
            {
                if (best == null || String.CompareOrdinal(candidate, best) > 0)
                    best = candidate;
            }

            if (best == null)
                throw new FileNotFoundException("No " + DllSearchPattern + " found next to the app; the package ships one per build.");

            return best;
        }

        /// <summary>Copies the package's logos (<c>Assets\</c>) and their <c>resources.pri</c> out
        /// of the shipped MSIX into the install root. Explorer resolves the package's logo paths
        /// against its effective location, which for a package with an external location is that
        /// root, not the package's own folder under WindowsApps: without these copies Prisc has no
        /// icon in Open With or on the context-menu flyout. The PRI copy is a precaution: the
        /// targetsize variants it indexes are what keeps the 16 px icon sharp, and the package
        /// carries the same file. Unchanged files are not rewritten; a file that cannot be written
        /// is logged and skipped, because a missing logo only costs an icon.</summary>
        [SupportedOSPlatform("windows")]
        private static void CopyPackageAssetsWindows(string root)
        {
            ZipArchive package;
            try
            {
                package = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, MsixFileName));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SparsePackageManager: could not read the package's logos: " + ex.Message);
                return;
            }

            using var _ = package;
            foreach (var entry in package.Entries)
            {
                if (!IsPackageAsset(entry.FullName))
                    continue;

                var target = Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    if (File.Exists(target) && EntryMatchesFile(entry, target))
                        continue;

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("SparsePackageManager: could not copy " + entry.FullName + " to " + target + ": " + ex.Message);
                }
            }
        }

        /// <summary>Whether an MSIX entry is one <see cref="CopyPackageAssetsWindows"/> copies:
        /// a file under <c>Assets/</c> or the root <c>resources.pri</c>, never the manifest,
        /// block map or signature.</summary>
        public static bool IsPackageAsset(string entryName)
        {
            if (String.Equals(entryName, "resources.pri", StringComparison.OrdinalIgnoreCase))
                return true;

            const string assetsPrefix = "Assets/";
            return entryName.StartsWith(assetsPrefix, StringComparison.OrdinalIgnoreCase)
                   && entryName.Length > assetsPrefix.Length
                   && entryName.IndexOf('/', assetsPrefix.Length) < 0
                   && !entryName.Contains("..", StringComparison.Ordinal);
        }

        private static bool EntryMatchesFile(ZipArchiveEntry entry, string path)
        {
            if (new FileInfo(path).Length != entry.Length)
                return false;

            using var sha = SHA256.Create();
            using var entryStream = entry.Open();
            var entryHash = sha.ComputeHash(entryStream);

            using var fileStream = File.OpenRead(path);
            return entryHash.AsSpan().SequenceEqual(sha.ComputeHash(fileStream));
        }

        /// <summary>Best-effort removal of extension DLLs at the install root other than
        /// <paramref name="keepFileName"/> (null keeps nothing). Locked files — an old copy still
        /// loaded in Explorer's surrogate — simply survive until a later sweep; once nothing
        /// references them they are inert.</summary>
        [SupportedOSPlatform("windows")]
        private static void SweepStaleDllsWindows(string root, string keepFileName)
        {
            foreach (var dll in Directory.EnumerateFiles(root, DllSearchPattern))
            {
                if (keepFileName != null && String.Equals(Path.GetFileName(dll), keepFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    File.Delete(dll);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("SparsePackageManager: could not delete " + dll + ": " + ex.Message);
                }
            }
        }

        [SupportedOSPlatform("windows")]
        private static string GetRegisteredVersionWindows()
        {
            var version = PackageDeployment.RegisteredVersion(PackageName);
            UpdateLastKnown(version != null);
            return version;
        }

        /// <summary>The package version the MSIX shipped with this build carries: the app's
        /// three-part Velopack version with the mandatory fourth component pinned to 0 (CI
        /// generates the manifest from the same nbgv version).</summary>
        private static string ExpectedPackageVersion()
        {
            var version = VelopackLocator.Current?.CurrentlyInstalledVersion;
            return version == null ? null : version.Major + "." + version.Minor + "." + version.Patch + ".0";
        }

        /// <summary>Refreshes the install-root copy of the extension DLL from <c>current\</c>.
        /// A locked target is logged and ignored: the old DLL's only job is spawning the exe, so
        /// it keeps working until Explorer lets go and a later apply refreshes it.</summary>
        private static void CopyExtensionDll(string sourceDll, string targetDll)
        {
            try
            {
                if (File.Exists(targetDll) && FilesAreIdentical(sourceDll, targetDll))
                    return;

                File.Copy(sourceDll, targetDll, true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SparsePackageManager: could not refresh " + targetDll + ": " + ex.Message);
            }
        }

        private static bool FilesAreIdentical(string pathA, string pathB)
        {
            var infoA = new FileInfo(pathA);
            var infoB = new FileInfo(pathB);
            if (infoA.Length != infoB.Length)
                return false;

            using var sha = SHA256.Create();
            using var streamA = File.OpenRead(pathA);
            var hashA = sha.ComputeHash(streamA);

            using var streamB = File.OpenRead(pathB);
            return hashA.AsSpan().SequenceEqual(sha.ComputeHash(streamB));
        }

        private static void UpdateLastKnown(bool registered)
        {
            if (LastKnownIsEnabled == registered)
                return;

            LastKnownIsEnabled = registered;
            StateChanged?.Invoke(null, EventArgs.Empty);
        }

        /// <summary>Reports a failure to Sentry, except a deployment failure (<see
        /// cref="PackageDeployment.IsDeploymentFailure"/>: policy, a broken AppX service, a hang)
        /// already reported for this app version, which every later start would only repeat. Any
        /// other failure (the interop library missing, a bug of ours) is reported every time.</summary>
        private static void Report(Exception ex, string operation)
        {
            if (PackageDeployment.IsDeploymentFailure(ex))
            {
                var key = DeploymentFailureRecord.ReportKey(operation, ((InteropException)ex).NativeCode);
                var first = false;
                UpdateFailureRecord(r => first = r.MarkReported(key));
                if (!first)
                {
                    Debug.WriteLine("SparsePackageManager: " + key + " was already reported for this version");
                    return;
                }
            }

            SentryConfig.CaptureHandled(ex, operation);
        }

        private static string FailureRecordPath => Path.Combine(PathConstants.AppDataRoot, FailureRecordFileName);

        private static string CurrentAppVersion => VelopackLocator.Current?.CurrentlyInstalledVersion?.ToString() ?? "";

        /// <summary>This app version's record; empty when there is none, it belongs to another
        /// version, or it cannot be read.</summary>
        private static DeploymentFailureRecord LoadFailureRecord()
        {
            string text = null;
            try
            {
                if (File.Exists(FailureRecordPath))
                    text = File.ReadAllText(FailureRecordPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SparsePackageManager: could not read " + FailureRecordPath + ": " + ex.Message);
            }

            return DeploymentFailureRecord.Parse(text, CurrentAppVersion);
        }

        /// <summary>Applies <paramref name="change"/> to this version's record and writes it back
        /// when it changed. Best-effort: a record that cannot be written only costs a repeated
        /// report or retry.</summary>
        private static void UpdateFailureRecord(Action<DeploymentFailureRecord> change)
        {
            lock (_packageLock)
            {
                var record = LoadFailureRecord();
                var before = record.Serialize();
                change(record);
                var after = record.Serialize();
                if (after == before)
                    return;

                try
                {
                    if (record.IsEmpty)
                        File.Delete(FailureRecordPath);
                    else
                        File.WriteAllText(FailureRecordPath, after);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("SparsePackageManager: could not write " + FailureRecordPath + ": " + ex.Message);
                }
            }
        }
    }
}
