using System;
using System.IO;
using Prisc.UI;
using Xunit;

namespace Prisc.Ui.Tests
{
    /// <summary>"Save a copy of every screenshot" (issue #186): the file it writes, and how it names
    /// and places it.</summary>
    public sealed class ScreenshotCopyTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "prisc-shotcopy-" + Guid.NewGuid().ToString("N"));

        public ScreenshotCopyTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, true); }
            catch (IOException) { }
        }

        private string Source(string name = "cropped.png")
        {
            var path = Path.Combine(_root, name);
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
            return path;
        }

        [Fact]
        public void Copies_the_image_into_a_new_folder_named_by_the_pattern()
        {
            var dir = Path.Combine(_root, "shots", "nested");
            var copy = ScreenshotCopy.Save(Source(), dir, "'shot'");

            Assert.Equal(Path.Combine(dir, "shot.png"), copy);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(copy));
        }

        [Fact]
        public void A_taken_name_gets_a_number_and_nothing_is_overwritten()
        {
            var dir = Path.Combine(_root, "shots");
            var source = Source();
            var first = ScreenshotCopy.Save(source, dir, "'shot'");
            var second = ScreenshotCopy.Save(source, dir, "'shot'.png");

            Assert.Equal(Path.Combine(dir, "shot.png"), first);
            Assert.Equal(Path.Combine(dir, "shot (1).png"), second);
        }

        [Fact]
        public void A_pattern_that_cannot_name_a_file_falls_back_to_a_timestamp()
        {
            var dir = Path.Combine(_root, "shots");
            var copy = ScreenshotCopy.Save(Source(), dir, "'a/b'");

            Assert.NotNull(copy);
            Assert.Equal(dir, Path.GetDirectoryName(copy));
            Assert.StartsWith("screenshot_", Path.GetFileName(copy));
        }

        [Theory]
        [InlineData("dd.MM.yyyy", "dd.MM.yyyy")]
        [InlineData("yyyy.MM.dd HH.mm.ss", "yyyy.MM.dd HH.mm.ss")]
        [InlineData("dd.MM.yyyy.png", "dd.MM.yyyy")]
        [InlineData("yyyy-MM-dd.MP4", "yyyy-MM-dd")]
        public void Only_a_media_extension_is_taken_off_a_pattern(string pattern, string expected) =>
            Assert.Equal(expected, PathConstants.GetPatternWithoutExtension(pattern));

        [Fact]
        public void A_dotted_pattern_names_the_file_in_full()
        {
            var copy = ScreenshotCopy.Save(Source(), Path.Combine(_root, "shots"), "'05'.'03'.'2025'");
            Assert.Equal("05.03.2025.png", Path.GetFileName(copy));
        }

        [Fact]
        public void A_missing_image_writes_nothing()
        {
            var dir = Path.Combine(_root, "shots");
            Assert.Null(ScreenshotCopy.Save(Path.Combine(_root, "gone.png"), dir, "'shot'"));
            Assert.False(Directory.Exists(dir));
        }
    }
}
