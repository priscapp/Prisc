using System;
using System.Collections.Generic;
using System.IO;
using Prisc.Config;
using Prisc.Imaging;
using SkiaSharp;
using Xunit;

namespace Prisc.Shared.Tests
{
    /// <summary>The pure rules behind the image editor's save flow and "Edit with Prisc": which
    /// session a file belongs to, which preset a save uses, and what extension it gets.</summary>
    public class SaveDestinationTests
    {
        private sealed record Item(string Destination, DateTime Modified);

        [Fact]
        public void Normalize_MakesThePathFull()
        {
            var relative = Path.Combine("a", "b.png");
            Assert.Equal(Path.GetFullPath(relative), SaveDestinations.Normalize(relative));
            Assert.Null(SaveDestinations.Normalize(null));
            Assert.Null(SaveDestinations.Normalize("  "));
        }

        [Fact]
        public void PathsEqual_IgnoresCase_OnWindowsAndMac()
        {
            var a = Path.Combine(Path.GetTempPath(), "Shot.PNG");
            var b = Path.Combine(Path.GetTempPath(), "shot.png");
            Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), SaveDestinations.PathsEqual(a, b));
            Assert.True(SaveDestinations.PathsEqual(a, a));
            Assert.False(SaveDestinations.PathsEqual(a, null));
        }

        [Fact]
        public void PathsEqual_SeesThroughRelativeSegments()
        {
            var dir = Path.GetTempPath();
            Assert.True(SaveDestinations.PathsEqual(Path.Combine(dir, "x", "..", "shot.png"), Path.Combine(dir, "shot.png")));
        }

        [Fact]
        public void FindByDestination_PicksTheLatestSessionThatSavedThere()
        {
            var path = Path.Combine(Path.GetTempPath(), "shot.png");
            var older = new Item(path, new DateTime(2026, 1, 1));
            var newer = new Item(path, new DateTime(2026, 2, 1));
            var other = new Item(Path.Combine(Path.GetTempPath(), "other.png"), new DateTime(2026, 3, 1));
            var none = new Item(null, new DateTime(2026, 4, 1));

            var found = SaveDestinations.FindByDestination(new[] { older, other, newer, none }, path, i => i.Destination, i => i.Modified);
            Assert.Same(newer, found);

            Assert.Null(SaveDestinations.FindByDestination(new[] { other, none }, path, i => i.Destination, i => i.Modified));
        }

        [Fact]
        public void IsUserFile_ProtectsARenderOverAFileThatWasAlreadyThere()
        {
            var dir = Path.Combine(Path.GetTempPath(), "prisc-owner-test");
            var clip = Path.Combine(dir, "clip.mp4");
            var render = Path.Combine(dir, "clip-edited.mp4");

            // a render to a fresh name, from a file nobody opened: Prisc made it
            Assert.False(SaveDestinations.IsUserFile(render, false, new[] { clip }));
            Assert.False(SaveDestinations.IsUserFile(render, false, null));

            // a render that replaced whatever was at its path
            Assert.True(SaveDestinations.IsUserFile(render, true, null));

            // the file a session was opened from, however the path is spelled
            Assert.True(SaveDestinations.IsUserFile(clip, false, new[] { null, Path.Combine(dir, "sub", "..", "CLIP.mp4") })
                        == (SaveDestinations.PathComparison == StringComparison.OrdinalIgnoreCase));
            Assert.True(SaveDestinations.IsUserFile(clip, false, new[] { clip }));
        }

        [Fact]
        public void Decide_OpensTheSession_OnlyWhileTheFileIsWhatPriscSaved()
        {
            var saved = new FileStamp { Size = 100, LastWriteUtc = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc) };
            var same = saved with { };
            var touched = saved with { LastWriteUtc = saved.LastWriteUtc.AddSeconds(1) };
            var resized = saved with { Size = 101 };

            Assert.Equal(EditFileDecision.NewSession, SaveDestinations.Decide(false, saved, same));
            Assert.Equal(EditFileDecision.OpenSession, SaveDestinations.Decide(true, saved, same));
            Assert.Equal(EditFileDecision.Ask, SaveDestinations.Decide(true, saved, touched));
            Assert.Equal(EditFileDecision.Ask, SaveDestinations.Decide(true, saved, resized));
            // a session with no stamp cannot vouch for the file
            Assert.Equal(EditFileDecision.Ask, SaveDestinations.Decide(true, null, same));
        }

        [Fact]
        public void FileStamp_ReadsSizeAndWriteTime_AndNullForNoFile()
        {
            var path = Path.Combine(Path.GetTempPath(), "PriscStampTest-" + Guid.NewGuid() + ".bin");
            try
            {
                File.WriteAllBytes(path, new byte[123]);
                var stamp = FileStamp.Read(path);
                Assert.Equal(123, stamp.Size);
                Assert.Equal(File.GetLastWriteTimeUtc(path), stamp.LastWriteUtc);
                Assert.Equal(stamp, FileStamp.Read(path));
            }
            finally
            {
                File.Delete(path);
            }

            Assert.Null(FileStamp.Read(path));
        }

        // ---- presets and extensions ----------------------------------------------------------

        [Theory]
        [InlineData("a.png", ImageSaveFormat.Png)]
        [InlineData("a.JPG", ImageSaveFormat.Jpeg)]
        [InlineData("a.jpeg", ImageSaveFormat.Jpeg)]
        [InlineData("a.webp", ImageSaveFormat.WebP)]
        [InlineData("a.bmp", null)]
        [InlineData("a", null)]
        public void FromPath_ReadsTheFormatFromTheExtension(string path, ImageSaveFormat? expected)
        {
            Assert.Equal(expected, ImageSaveFormats.FromPath(path));
        }

        [Theory]
        [InlineData("shot.png", ImageSaveFormat.Png, "shot.png")]
        [InlineData("shot.jpeg", ImageSaveFormat.Jpeg, "shot.jpeg")] // either JPEG extension is kept
        [InlineData("shot.png", ImageSaveFormat.Jpeg, "shot.jpg")]   // another image format's is replaced
        [InlineData("shot.bmp", ImageSaveFormat.WebP, "shot.webp")]
        [InlineData("shot", ImageSaveFormat.WebP, "shot.webp")]      // none is appended
        [InlineData("v1.2 notes", ImageSaveFormat.Png, "v1.2 notes.png")] // a dot in the name is not an extension
        public void WithExtension_MakesTheNameSayTheFormat(string path, ImageSaveFormat format, string expected)
        {
            Assert.Equal(expected, ImageSaveFormats.WithExtension(path, format));
        }

        private static readonly List<ImageSavePreset> Presets = ImageSavePreset.CreateBuiltIns();

        [Fact]
        public void ResolveForDestination_KeepsTheRememberedPreset_WhileItWritesThatFormat()
        {
            var balanced = Presets[2];
            Assert.Same(balanced, ImageSaveFormats.ResolveForDestination(Presets, balanced.Id, null, "x.webp"));

            // the preset writes another format than the file's name says: the first that writes .webp
            Assert.Same(Presets[1], ImageSaveFormats.ResolveForDestination(Presets, Presets[3].Id, null, "x.webp"));
        }

        [Fact]
        public void ResolveForDestination_FallsBackForADeletedPreset()
        {
            var onlyPng = new List<ImageSavePreset> { Presets[0] };

            Assert.Same(Presets[0], ImageSaveFormats.ResolveForDestination(onlyPng, Guid.NewGuid(), null, "x.png"));

            // no preset writes JPEG any more: plain encoder defaults for the file's own format
            var jpeg = ImageSaveFormats.ResolveForDestination(onlyPng, Presets[3].Id, null, "x.jpg");
            Assert.Equal(ImageSaveFormat.Jpeg, jpeg.Format);
            Assert.Equal(Guid.Empty, jpeg.Id);
            Assert.Equal(0, jpeg.MaxFileSizeKB);
            Assert.Equal(100, jpeg.ScalePercent);
        }

        [Fact]
        public void ResolveForDestination_UsesTheSessionsOwnOptions()
        {
            var options = new ImageSavePreset { Id = Guid.Empty, Format = ImageSaveFormat.WebP, Quality = 55, ScalePercent = 50 };

            Assert.Same(options, ImageSaveFormats.ResolveForDestination(Presets, Guid.Empty, options, "x.webp"));

            // the file was renamed to another format since: by format, never the options
            Assert.Same(Presets[0], ImageSaveFormats.ResolveForDestination(Presets, Guid.Empty, options, "x.png"));
        }

        [Fact]
        public void ResolveForDestination_SessionOptions_IgnoredWhenSessionPresetIdSet()
        {
            // a later save with a preset wins over options left over from an earlier dialog save
            var options = new ImageSavePreset { Id = Guid.Empty, Format = ImageSaveFormat.WebP, Quality = 55 };

            Assert.Same(Presets[2], ImageSaveFormats.ResolveForDestination(Presets, Presets[2].Id, options, "x.webp"));
        }

        [Fact]
        public void ResolveForDestination_LegacyEmptyId_NoSessionOptions_FallsBackByFormat()
        {
            // a session 17f73f7d saved with no preset (an empty id) and nothing else recorded
            Assert.Same(Presets[1], ImageSaveFormats.ResolveForDestination(Presets, Guid.Empty, null, "x.webp"));
            Assert.Same(Presets[3], ImageSaveFormats.ResolveForDestination(Presets, Guid.Empty, null, "x.jpeg"));
        }

        [Fact]
        public void ResolveForDestination_UnknownExtension_TakesOptionsThenRememberedThenMaximumQuality()
        {
            var options = new ImageSavePreset { Id = Guid.Empty, Format = ImageSaveFormat.Jpeg };

            Assert.Same(options, ImageSaveFormats.ResolveForDestination(Presets, Guid.Empty, options, "x.tiff"));
            Assert.Same(Presets[3], ImageSaveFormats.ResolveForDestination(Presets, Presets[3].Id, options, "x.tiff"));
            Assert.Same(ImageSavePreset.MaximumQuality, ImageSaveFormats.ResolveForDestination(Presets, Guid.NewGuid(), null, "x.tiff"));
            Assert.Same(ImageSavePreset.MaximumQuality, ImageSaveFormats.ResolveForDestination(Presets, Guid.Empty, null, null));
        }

        [Fact]
        public void IsNewLocation_ComparesNormalizedPaths()
        {
            var dir = Path.GetTempPath();
            var destination = Path.Combine(dir, "Shot.png");

            Assert.False(ImageSaveFormats.IsNewLocation(Path.Combine(dir, "sub", "..", "Shot.png"), destination));
            Assert.True(ImageSaveFormats.IsNewLocation(Path.Combine(dir, "Other.png"), destination));
            // no destination yet: every save is somewhere new
            Assert.True(ImageSaveFormats.IsNewLocation(destination, null));
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                Assert.False(ImageSaveFormats.IsNewLocation(Path.Combine(dir, "shot.PNG"), destination));
        }

        [Fact]
        public void FileTypeLabel_NamesTheFormat()
        {
            Assert.Equal("PNG image", ImageSaveFormats.FileTypeLabel(ImageSaveFormat.Png));
            Assert.Equal("JPEG image", ImageSaveFormats.FileTypeLabel(ImageSaveFormat.Jpeg));
            Assert.Equal("WebP image", ImageSaveFormats.FileTypeLabel(ImageSaveFormat.WebP));
        }

        [Fact]
        public void ResolveImagePath_ABareNameGoesInTheDefaultFolder_WithTheFormatsExtension()
        {
            var dir = Path.GetTempPath();

            Assert.Equal(Path.Combine(dir, "shot.webp"), ImageSaveFormats.ResolveImagePath("shot", dir, ImageSaveFormat.WebP, out var problem));
            Assert.Null(problem);
            Assert.Equal(Path.Combine(dir, "shot.jpeg"), ImageSaveFormats.ResolveImagePath("  shot.jpeg ", dir, ImageSaveFormat.Jpeg, out _));
            // a leftover image extension of another format is replaced, any other kept and appended to
            Assert.Equal(Path.Combine(dir, "shot.png"), ImageSaveFormats.ResolveImagePath("shot.bmp", dir, ImageSaveFormat.Png, out _));
            Assert.Equal(Path.Combine(dir, "v1.2 notes.png"), ImageSaveFormats.ResolveImagePath("v1.2 notes", dir, ImageSaveFormat.Png, out _));

            var full = Path.Combine(dir, "elsewhere", "a.png");
            Assert.Equal(full, ImageSaveFormats.ResolveImagePath(full, Path.Combine(dir, "ignored"), ImageSaveFormat.Png, out _));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        [InlineData(".png")]
        public void ResolveImagePath_RejectsAMissingName(string text)
        {
            Assert.Null(ImageSaveFormats.ResolveImagePath(text, Path.GetTempPath(), ImageSaveFormat.Png, out var problem));
            Assert.False(String.IsNullOrEmpty(problem));
        }

        [Fact]
        public void ResolveImagePath_RejectsAnInvalidFileName()
        {
            var bad = OperatingSystem.IsWindows() ? "a<b>.png" : "a\0b.png";
            Assert.Null(ImageSaveFormats.ResolveImagePath(bad, Path.GetTempPath(), ImageSaveFormat.Png, out var problem));
            Assert.Contains("can't be used", problem);
        }

        // ---- importing a file ----------------------------------------------------------------

        [Theory]
        [InlineData(SKEncodedOrigin.TopLeft, 3, 2, 0, 0)]
        [InlineData(SKEncodedOrigin.TopRight, 3, 2, 2, 0)]
        [InlineData(SKEncodedOrigin.BottomRight, 3, 2, 2, 1)]
        [InlineData(SKEncodedOrigin.BottomLeft, 3, 2, 0, 1)]
        [InlineData(SKEncodedOrigin.LeftTop, 2, 3, 0, 0)]
        [InlineData(SKEncodedOrigin.RightTop, 2, 3, 1, 0)]
        [InlineData(SKEncodedOrigin.RightBottom, 2, 3, 1, 2)]
        [InlineData(SKEncodedOrigin.LeftBottom, 2, 3, 0, 2)]
        public void Orient_TurnsTheImageUpright(SKEncodedOrigin origin, int w, int h, int redX, int redY)
        {
            // a 3x2 image with its top-left pixel red: where the red pixel lands names the turn
            using var source = new SKBitmap(new SKImageInfo(3, 2, SKColorType.Bgra8888, SKAlphaType.Premul));
            source.Erase(SKColors.White);
            source.SetPixel(0, 0, SKColors.Red);

            using var upright = ImageFileImport.Orient(source, origin);
            Assert.Equal((w, h), (upright.Width, upright.Height));
            Assert.Equal(SKColors.Red, upright.GetPixel(redX, redY));
        }

        [Theory]
        [InlineData(SKEncodedImageFormat.Png, "png")]
        [InlineData(SKEncodedImageFormat.Jpeg, "jpg")]
        [InlineData(SKEncodedImageFormat.Webp, "webp")]
        public void Decode_ReadsTheFormatsTheEditorOpens(SKEncodedImageFormat format, string extension)
        {
            var path = Path.Combine(Path.GetTempPath(), "PriscImportTest-" + Guid.NewGuid() + "." + extension);
            try
            {
                using (var bitmap = new SKBitmap(new SKImageInfo(40, 30, SKColorType.Bgra8888, SKAlphaType.Premul)))
                {
                    bitmap.Erase(SKColors.CornflowerBlue);
                    using var image = SKImage.FromBitmap(bitmap);
                    using var data = image.Encode(format, 95);
                    File.WriteAllBytes(path, data.ToArray());
                }

                using var decoded = ImageFileImport.Decode(path);
                Assert.Equal((40, 30), (decoded.Width, decoded.Height));
                var px = decoded.GetPixel(20, 15);
                Assert.InRange(px.Blue, SKColors.CornflowerBlue.Blue - 6, SKColors.CornflowerBlue.Blue + 6);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void Decode_ReturnsNullForAFileThatIsNotAnImage()
        {
            var path = Path.Combine(Path.GetTempPath(), "PriscImportTest-" + Guid.NewGuid() + ".png");
            try
            {
                File.WriteAllText(path, "not an image");
                Assert.Null(ImageFileImport.Decode(path));
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
