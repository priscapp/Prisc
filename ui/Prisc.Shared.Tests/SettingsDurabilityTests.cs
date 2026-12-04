using System;
using System.IO;
using Prisc.Config;
using Prisc.Interop.Testing;
using Xunit;

namespace Prisc.Shared.Tests
{
    /// <summary><see cref="SettingsService.Save(SettingsRoot, string)"/> writes through a flushed temp
    /// file (CLOWD-24: a settings file zero-filled by a power loss right after a save), and an
    /// unreadable file still reaches the caller's reset dialog as a load error. Saving over a file
    /// held open is covered by <see cref="UploadSettingsTests"/>.</summary>
    public class SettingsDurabilityTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "PriscSettingsTests", Guid.NewGuid().ToString("N"));
        private readonly string _path;

        // settings loads and saves format the hotkey gestures through prisc_interop
        public SettingsDurabilityTests()
        {
            InteropTestGate.Require();
            _path = Path.Combine(_dir, "Prisc.Settings.json");
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_dir))
                    Directory.Delete(_dir, recursive: true);
            }
            catch { }
        }

        /// <summary>A save that can be told apart from the defaults and from the other saves.</summary>
        private static SettingsRoot Marked(double threshold)
        {
            var settings = new SettingsRoot();
            settings.Capture.ObscuredWindowDetectionThreshold = threshold;
            return settings;
        }

        private static double MarkOf(string path) => SettingsService.Load(path).Capture.ObscuredWindowDetectionThreshold;

        [Fact]
        public void Save_OverwritesAndLeavesNoTempFiles()
        {
            SettingsService.Save(Marked(0.1), _path);
            Assert.Equal(0.1, MarkOf(_path));

            SettingsService.Save(Marked(0.2), _path);
            Assert.Equal(0.2, MarkOf(_path));
            Assert.Equal(new[] { _path }, Directory.GetFiles(_dir));
        }

        [Theory]
        [InlineData(4096)] // zero-filled: the torn write CLOWD-24 reported
        [InlineData(0)]    // the size not committed either
        public void Load_WithBlankFile_Throws(int nulCount)
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllBytes(_path, new byte[nulCount]);

            // a load error, not silent defaults: App offers the reset dialog for it
            Assert.Throws<InvalidDataException>(() => SettingsService.Load(_path));
        }
    }
}
