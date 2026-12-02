using System;
using System.IO;
using System.Text.RegularExpressions;
using Prisc.UI;
using Xunit;

namespace Prisc.Ui.Tests
{
    /// <summary>
    /// The Win11 context menu's sparse package names the install root's launcher stub three times
    /// over: the registration guard in <see cref="SparsePackageManager"/>, the manifest's
    /// Application Executable, and (implicitly) release.yml, because vpk names that stub after
    /// <c>--packTitle</c>, not after <c>--mainExe</c>. A mismatch fails silently on every user's
    /// machine (the guard defers the registration forever and logs only a debug line), so the three
    /// are pinned to each other here, read straight off the repo tree.
    /// </summary>
    public class ShellExtensionIdentityTests
    {
        // the sparse package and its registration exist only on Windows; a skip thrown here skips
        // every test in the class
        public ShellExtensionIdentityTests() =>
            Assert.SkipUnless(OperatingSystem.IsWindows(), "The Windows shell extension's packaging is Windows only.");

        private static readonly Lazy<string> _repo = new(() =>
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "crates", "prisc_shell_ext", "msix", "AppxManifest.template.xml")))
                    return dir.FullName;
            }

            throw new DirectoryNotFoundException("Could not find the repo root by walking up from " + AppContext.BaseDirectory);
        });

        private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(_repo.Value, Path.Combine(parts)));

        [Fact]
        public void ManifestExecutable_IsTheRootStubTheGuardWaitsFor()
        {
            var manifest = Read("crates", "prisc_shell_ext", "msix", "AppxManifest.template.xml");
            var executable = Regex.Match(manifest, "<Application\\s[^>]*Executable=\"([^\"]+)\"");

            Assert.True(executable.Success, "no Application Executable in the manifest");
            Assert.Equal(SparsePackageManager.RootStubFileName, executable.Groups[1].Value);
        }

        [Fact]
        public void RootStub_IsNamedAfterTheWindowsPackTitle()
        {
            var release = Read(".github", "workflows", "release.yml");

            // the Windows pack is the one passing an .exe main exe
            var pack = Regex.Match(release, "vpk pack [^\\n]*--packTitle (\\S+)[\\s\\S]*?--mainExe \\S+\\.exe");

            Assert.True(pack.Success, "no Windows vpk pack with --packTitle in release.yml");
            Assert.Equal(SparsePackageManager.RootStubFileName, pack.Groups[1].Value + ".exe");
        }

        // Explorer reads the manifest's logos from the install root, where only the files
        // SparsePackageManager copies out of the MSIX exist: a logo it skipped is a missing icon
        [Fact]
        public void EveryManifestLogo_IsShippedAndCopiedToTheInstallRoot()
        {
            var manifest = Read("crates", "prisc_shell_ext", "msix", "AppxManifest.template.xml");
            var logos = Regex.Matches(manifest, "(?:<(?:uap:)?Logo>([^<]+)</|Logo=\"([^\"]+)\")");

            Assert.NotEmpty(logos);
            foreach (Match logo in logos)
            {
                var path = logo.Groups[1].Success ? logo.Groups[1].Value : logo.Groups[2].Value;
                Assert.True(File.Exists(Path.Combine(_repo.Value, "crates", "prisc_shell_ext", "msix", path)), path + " is not in the package");
                Assert.True(SparsePackageManager.IsPackageAsset(path.Replace('\\', '/')), path + " is not copied to the install root");
            }
        }

        [Theory]
        [InlineData("resources.pri", true)]
        [InlineData("Assets/Square44x44Logo.targetsize-16_altform-unplated.png", true)]
        [InlineData("AppxManifest.xml", false)]
        [InlineData("AppxBlockMap.xml", false)]
        [InlineData("AppxSignature.p7x", false)]
        [InlineData("[Content_Types].xml", false)]
        [InlineData("Assets/", false)]
        [InlineData("Assets/nested/file.png", false)]
        [InlineData("Assets/../Update.exe", false)]
        public void PackageAssets_AreTheLogosAndTheirIndexOnly(string entryName, bool copied)
        {
            Assert.Equal(copied, SparsePackageManager.IsPackageAsset(entryName));
        }
    }
}
