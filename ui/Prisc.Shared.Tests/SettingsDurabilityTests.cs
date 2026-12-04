using System;
using System.IO;
using System.Linq;
using Prisc.Config;
using Prisc.Interop.Testing;
using Xunit;

namespace Prisc.Shared.Tests
{
    /// <summary>The backup <see cref="SettingsService.Save(SettingsRoot, string)"/> keeps and
    /// <see cref="SettingsService.LoadOrRecover"/> falls back to (CLOWD-24: a settings file
    /// zero-filled by a power loss right after a save).</summary>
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

        private string Backup => SettingsService.BackupPathFor(_path);

        /// <summary>A save that can be told apart from the defaults and from the other saves.</summary>
        private static SettingsRoot Marked(double threshold)
        {
            var settings = new SettingsRoot();
            settings.Capture.ObscuredWindowDetectionThreshold = threshold;
            return settings;
        }

        private static double MarkOf(string path) => SettingsService.Load(path).Capture.ObscuredWindowDetectionThreshold;

        [Fact]
        public void Save_RoundTripsAndLeavesNoTempFiles()
        {
            SettingsService.Save(Marked(0.25), _path);

            Assert.Equal(0.25, MarkOf(_path));
            // the first save has nothing to back up
            Assert.False(File.Exists(Backup));
            Assert.Equal(new[] { _path }, Directory.GetFiles(_dir));
        }

        [Fact]
        public void Save_KeepsTheReplacedFileAsTheBackup()
        {
            SettingsService.Save(Marked(0.1), _path);
            SettingsService.Save(Marked(0.2), _path);

            Assert.Equal(0.2, MarkOf(_path));
            Assert.Equal(0.1, MarkOf(Backup));

            SettingsService.Save(Marked(0.3), _path);

            Assert.Equal(0.3, MarkOf(_path));
            Assert.Equal(0.2, MarkOf(Backup));
            Assert.Equal(new[] { Backup, _path }.OrderBy(p => p), Directory.GetFiles(_dir).OrderBy(p => p));
        }

        [Fact]
        public void LoadOrRecover_WithGoodFile_DoesNotRecover()
        {
            SettingsService.Save(Marked(0.1), _path);
            SettingsService.Save(Marked(0.2), _path);

            var loaded = SettingsService.LoadOrRecover(_path, out var recoveredFrom);

            Assert.Null(recoveredFrom);
            Assert.Equal(0.2, loaded.Capture.ObscuredWindowDetectionThreshold);
            Assert.Equal(0.1, MarkOf(Backup));
        }

        [Theory]
        [InlineData(4096)] // zero-filled: the torn write CLOWD-24 reported
        [InlineData(0)]    // the size not committed either
        public void LoadOrRecover_WithBlankFile_RestoresTheBackup(int nulCount)
        {
            SettingsService.Save(Marked(0.1), _path);
            SettingsService.Save(Marked(0.2), _path);
            File.WriteAllBytes(_path, new byte[nulCount]);

            var loaded = SettingsService.LoadOrRecover(_path, out var recoveredFrom);

            Assert.NotNull(recoveredFrom);
            Assert.Equal(0.1, loaded.Capture.ObscuredWindowDetectionThreshold);
            // the main file is readable again, the backup untouched, the bad file set aside
            Assert.Equal(0.1, MarkOf(_path));
            Assert.Equal(0.1, MarkOf(Backup));
            Assert.Equal(new byte[nulCount], File.ReadAllBytes(SettingsService.CorruptPathFor(_path)));
        }

        [Fact]
        public void LoadOrRecover_WithMalformedFile_RestoresTheBackup()
        {
            SettingsService.Save(Marked(0.1), _path);
            SettingsService.Save(Marked(0.2), _path);
            File.WriteAllText(_path, "{ \"General\": { \"ConfirmClose\": fal");

            var loaded = SettingsService.LoadOrRecover(_path, out var recoveredFrom);

            Assert.IsType<InvalidDataException>(recoveredFrom);
            Assert.Equal(0.1, loaded.Capture.ObscuredWindowDetectionThreshold);
            Assert.Equal(0.1, MarkOf(_path));
        }

        [Fact]
        public void LoadOrRecover_WithOnlyTheBackup_RestoresIt()
        {
            // a save cut off between File.Replace's two renames
            SettingsService.Save(Marked(0.1), _path);
            SettingsService.Save(Marked(0.2), _path);
            File.Delete(_path);

            var loaded = SettingsService.LoadOrRecover(_path, out var recoveredFrom);

            Assert.IsType<FileNotFoundException>(recoveredFrom);
            Assert.Equal(0.1, loaded.Capture.ObscuredWindowDetectionThreshold);
            Assert.Equal(0.1, MarkOf(_path));
        }

        [Fact]
        public void LoadOrRecover_WithBothUnreadable_ThrowsTheMainFilesError()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllBytes(_path, new byte[64]);
            File.WriteAllText(Backup, "not json");

            Assert.Throws<InvalidDataException>(() => SettingsService.LoadOrRecover(_path, out _));
            // nothing was rewritten: the reset dialog decides
            Assert.Equal(new byte[64], File.ReadAllBytes(_path));
        }

        [Fact]
        public void LoadOrRecover_WithNoFiles_ReturnsDefaults()
        {
            var loaded = SettingsService.LoadOrRecover(_path, out var recoveredFrom);

            Assert.Null(recoveredFrom);
            Assert.Equal(new SettingsRoot().Capture.ObscuredWindowDetectionThreshold, loaded.Capture.ObscuredWindowDetectionThreshold);
            Assert.False(File.Exists(_path));
        }

        [Fact]
        public void Save_WhileTheFileIsHeldOpen_WritesInPlaceAndBacksUpTheNewContents()
        {
            SettingsService.Save(Marked(0.1), _path);

            // an editor or scanner holding the file without delete sharing denies the swap on
            // Windows (elsewhere the rename simply succeeds)
            using (new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                SettingsService.Save(Marked(0.2), _path);

            Assert.Equal(0.2, MarkOf(_path));
            Assert.Equal(OperatingSystem.IsWindows() ? 0.2 : 0.1, MarkOf(Backup));
            Assert.Equal(new[] { Backup, _path }.OrderBy(p => p), Directory.GetFiles(_dir).OrderBy(p => p));
        }
    }
}
