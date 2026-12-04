using System;
using Prisc.Interop.Testing;
using Xunit;

namespace Prisc.Interop.Tests
{
    /// <summary>The package exports through <see cref="PackageDeployment"/>. Read-only against the
    /// machine: nothing here registers or removes a real package (a removal of a name nobody has
    /// registered only reads the package list), so the add path is covered by its refusals alone.</summary>
    public sealed class PackageDeploymentTests
    {
        private const string Unregistered = "Prisc.Test.NoSuchPackage.6f1d";

        [Fact]
        public void An_unregistered_package_has_no_version_and_removes_nothing()
        {
            InteropTestGate.Require();
            if (!OperatingSystem.IsWindows())
            {
                var e = Assert.Throws<InteropException>(() => PackageDeployment.RegisteredVersion(Unregistered));
                Assert.Equal(InteropStatus.Unsupported, e.Status);
                return;
            }

            Assert.Null(PackageDeployment.RegisteredVersion(Unregistered));
            Assert.Equal(0, PackageDeployment.Remove(Unregistered, TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public void A_relative_path_is_refused_before_the_deployment_service_sees_it()
        {
            InteropTestGate.Require();
            var root = OperatingSystem.IsWindows() ? @"C:\Prisc" : "/opt/prisc";
            var e = Assert.Throws<InteropException>(() =>
                PackageDeployment.Add("PriscShellExt.msix", root, forceAppShutdown: true, forceUpdateFromAnyVersion: false, TimeSpan.FromSeconds(5)));
            Assert.Equal(InteropStatus.InvalidArg, e.Status);
            Assert.False(PackageDeployment.IsDeploymentFailure(e), "an argument refusal is not the deployment service's");
        }

        [Fact]
        public void A_non_positive_timeout_and_an_empty_name_are_refused_in_managed_code()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => PackageDeployment.Remove(Unregistered, TimeSpan.Zero));
            Assert.Throws<ArgumentException>(() => PackageDeployment.RegisteredVersion(" "));
        }

        [Fact]
        public void Deployment_failures_are_os_failures_of_the_package_exports()
        {
            var timeout = new InteropException(InteropStatus.Os, PackageDeployment.TimeoutHResult, "prisc_package_add_windows", "timed out");
            var denied = new InteropException(InteropStatus.Os, unchecked((int)0x80070005), "prisc_package_remove_windows", "denied");
            Assert.True(PackageDeployment.IsDeploymentFailure(timeout));
            Assert.True(PackageDeployment.IsTimeout(timeout));
            Assert.True(PackageDeployment.IsDeploymentFailure(denied));
            Assert.False(PackageDeployment.IsTimeout(denied));

            Assert.False(PackageDeployment.IsDeploymentFailure(
                new InteropException(InteropStatus.Panic, 0, "prisc_package_add_windows", "")));
            Assert.False(PackageDeployment.IsDeploymentFailure(
                new InteropException(InteropStatus.Os, 5, "prisc_window_set_click_through", "")));
            Assert.False(PackageDeployment.IsDeploymentFailure(new InvalidOperationException()));
            Assert.Equal(unchecked((int)0x800705B4), PackageDeployment.TimeoutHResult);
        }
    }
}
