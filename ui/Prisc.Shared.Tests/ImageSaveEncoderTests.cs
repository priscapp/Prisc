using System;
using System.Diagnostics;
using Avalonia.Media;
using Prisc.Config;
using Prisc.Imaging;
using SkiaSharp;
using Xunit;

namespace Prisc.Shared.Tests
{
    /// <summary>The image editor's save/copy encoder, on synthetic bitmaps: platform-free Skia
    /// only, no Avalonia platform and no prisc_interop.</summary>
    public class ImageSaveEncoderTests
    {
        private readonly ITestOutputHelper _output;

        public ImageSaveEncoderTests(ITestOutputHelper output) => _output = output;

        /// <summary>A screenshot-like image: flat panels, text-like strokes and a gradient, with
        /// a transparent margin when <paramref name="transparentMargin"/> is set.</summary>
        private static SKBitmap Screenshot(int width, int height, bool transparentMargin = false)
        {
            var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);

            var margin = transparentMargin ? 16 : 0;
            var body = new SKRect(margin, margin, width - margin, height - margin);

            // a wallpaper: soft noise, the photographic part of a real desktop that PNG cannot
            // compress and a lossy codec can
            using (var noise = Noise(Math.Max(1, width / 4), Math.Max(1, height / 4), seed: 3))
            using (var noiseImage = SKImage.FromBitmap(noise))
            using (var blur = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(3, 3) })
            {
                canvas.Save();
                canvas.ClipRect(body);
                canvas.DrawImage(noiseImage, body, new SKSamplingOptions(SKFilterMode.Linear), blur);
                canvas.Restore();
            }

            // ...and a window over most of it
            var window = new SKRect(body.Left + body.Width * 0.1f, body.Top + body.Height * 0.1f, body.Right - body.Width * 0.25f, body.Bottom - body.Height * 0.1f);
            using (var fill = new SKPaint { Color = new SKColor(0xF3, 0xF3, 0xF3) })
                canvas.DrawRect(window, fill);
            body = window;

            using (var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, 0),
                       new[] { new SKColor(0x20, 0x60, 0xC0), new SKColor(0xC0, 0x40, 0x60) }, SKShaderTileMode.Clamp))
            using (var bar = new SKPaint { Shader = shader })
                canvas.DrawRect(new SKRect(body.Left, body.Top, body.Right, body.Top + height / 12f), bar);

            using var ink = new SKPaint { Color = new SKColor(0x22, 0x22, 0x22), StrokeWidth = 2, IsAntialias = true };
            var rng = new Random(7);
            for (float y = body.Top + height / 8f; y < body.Bottom - 12; y += 18)
            {
                for (float x = body.Left + 20; x < body.Right - 40;)
                {
                    var word = 10 + rng.Next(50);
                    canvas.DrawLine(x, y, Math.Min(x + word, body.Right - 20), y, ink);
                    canvas.DrawLine(x, y - 5, x + 3, y + 3, ink);
                    x += word + 8;
                }
            }

            canvas.Flush();
            return bitmap;
        }

        /// <summary>Per-pixel noise: the worst case for every encoder, which is what makes a size
        /// limit have to work.</summary>
        private static SKBitmap Noise(int width, int height, int seed = 1)
        {
            var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            var rng = new Random(seed);
            var bytes = new byte[width * height * 4];
            rng.NextBytes(bytes);
            for (int i = 3; i < bytes.Length; i += 4)
                bytes[i] = 0xFF;
            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            bitmap.NotifyPixelsChanged();
            return bitmap;
        }

        private static SKCodec Open(byte[] data) => SKCodec.Create(new SKMemoryStream(data));

        [Theory]
        [InlineData(ImageSaveFormat.Png, false, SKEncodedImageFormat.Png)]
        [InlineData(ImageSaveFormat.Jpeg, false, SKEncodedImageFormat.Jpeg)]
        [InlineData(ImageSaveFormat.WebP, false, SKEncodedImageFormat.Webp)]
        [InlineData(ImageSaveFormat.WebP, true, SKEncodedImageFormat.Webp)]
        public void Encodes_TheFormatThePresetNames(ImageSaveFormat format, bool lossless, SKEncodedImageFormat expected)
        {
            using var source = Screenshot(320, 200);
            var result = ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = format, Lossless = lossless, Quality = 80 }, cancellationToken: TestContext.Current.CancellationToken);

            using var codec = Open(result.Data);
            Assert.NotNull(codec);
            Assert.Equal(expected, codec.EncodedFormat);
            Assert.Equal(320, codec.Info.Width);
            Assert.Equal(200, codec.Info.Height);
            Assert.Equal(format, result.Format);
            Assert.Equal(1, result.Attempts);
            Assert.True(result.FitsSizeLimit);
        }

        [Fact]
        public void LosslessFormats_KeepTransparency_PixelForPixel()
        {
            using var source = Screenshot(200, 120, transparentMargin: true);

            foreach (var preset in new[]
                     {
                         new ImageSavePreset { Format = ImageSaveFormat.Png },
                         new ImageSavePreset { Format = ImageSaveFormat.WebP, Lossless = true },
                     })
            {
                var result = ImageSaveEncoder.Encode(source, preset, cancellationToken: TestContext.Current.CancellationToken);
                using var decoded = SKBitmap.Decode(result.Data);
                Assert.Equal(0, decoded.GetPixel(2, 2).Alpha);
                Assert.Equal(source.GetPixel(100, 60), decoded.GetPixel(100, 60));
                Assert.Equal(source.GetPixel(150, 60), decoded.GetPixel(150, 60)); // the opaque wallpaper
            }
        }

        [Fact]
        public void LossyWebP_KeepsTransparency()
        {
            using var source = Screenshot(200, 120, transparentMargin: true);
            var result = ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = ImageSaveFormat.WebP, Quality = 90 }, cancellationToken: TestContext.Current.CancellationToken);

            using var decoded = SKBitmap.Decode(result.Data);
            Assert.Equal(0, decoded.GetPixel(2, 2).Alpha);
            Assert.Equal(255, decoded.GetPixel(100, 60).Alpha);
        }

        [Fact]
        public void Jpeg_FlattensTransparency_OntoTheBackground()
        {
            using var source = Screenshot(200, 120, transparentMargin: true);
            var background = Color.FromRgb(0x10, 0xA0, 0x30);
            var result = ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = ImageSaveFormat.Jpeg, Quality = 95, JpegBackground = background }, cancellationToken: TestContext.Current.CancellationToken);

            using var decoded = SKBitmap.Decode(result.Data);
            var corner = decoded.GetPixel(3, 3);
            Assert.Equal(255, corner.Alpha);
            Assert.InRange(corner.Red, 0x10 - 8, 0x10 + 8);
            Assert.InRange(corner.Green, 0xA0 - 8, 0xA0 + 8);
            Assert.InRange(corner.Blue, 0x30 - 8, 0x30 + 8);
        }

        [Fact]
        public void Jpeg_DefaultBackground_IsWhite()
        {
            using var source = Screenshot(64, 64, transparentMargin: true);
            var result = ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = ImageSaveFormat.Jpeg, Quality = 95 }, cancellationToken: TestContext.Current.CancellationToken);

            using var decoded = SKBitmap.Decode(result.Data);
            var corner = decoded.GetPixel(2, 2);
            Assert.True(corner.Red > 245 && corner.Green > 245 && corner.Blue > 245, corner.ToString());
        }

        [Theory]
        [InlineData(1000, 600, 50, 0, 0, 500, 300)]
        [InlineData(1000, 600, 100, 800, 0, 800, 480)]
        [InlineData(1000, 600, 100, 0, 300, 500, 300)]
        [InlineData(1000, 600, 50, 800, 0, 500, 300)]  // the scale is already under the cap
        [InlineData(1000, 600, 100, 2000, 2000, 1000, 600)] // never enlarged
        [InlineData(3, 3, 1, 0, 0, 1, 1)]               // never below a pixel
        public void TargetSize_AppliesScaleThenMaxima_KeepingTheAspect(int w, int h, int scale, int maxW, int maxH, int ew, int eh)
        {
            var preset = new ImageSavePreset { ScalePercent = scale, MaxWidth = maxW, MaxHeight = maxH };
            Assert.Equal((ew, eh), ImageSaveEncoder.TargetSize(w, h, preset));
        }

        [Fact]
        public void Scale_ResizesTheEncodedImage()
        {
            using var source = Screenshot(400, 300);
            var result = ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = ImageSaveFormat.Png, ScalePercent = 25 }, cancellationToken: TestContext.Current.CancellationToken);

            using var codec = Open(result.Data);
            Assert.Equal(100, codec.Info.Width);
            Assert.Equal(75, codec.Info.Height);
            Assert.Equal((100, 75), (result.Width, result.Height));
        }

        [Fact]
        public void Balanced_IsClearlySmallerThanPng_OnAScreenshot()
        {
            using var source = Screenshot(1920, 1080);
            var presets = ImageSavePreset.CreateBuiltIns();

            var png = ImageSaveEncoder.Encode(source, presets[0], cancellationToken: TestContext.Current.CancellationToken).Data.Length;
            var lossless = ImageSaveEncoder.Encode(source, presets[1], cancellationToken: TestContext.Current.CancellationToken).Data.Length;
            var balanced = ImageSaveEncoder.Encode(source, presets[2], cancellationToken: TestContext.Current.CancellationToken).Data.Length;
            _output.WriteLine($"png {png / 1024} KB, webp lossless {lossless / 1024} KB, webp q80 {balanced / 1024} KB");

            Assert.True(lossless < png, "lossless WebP should beat PNG");
            Assert.True(balanced < png / 2, "Balanced should be well under half of PNG");
            Assert.True(balanced < lossless, "Balanced should undercut the lossless preset");
        }

        [Fact]
        public void SizeLimit_TradesQualityFirst()
        {
            // a smooth image a quality drop alone can bring under the limit
            using var source = Screenshot(800, 600);
            var full = ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = ImageSaveFormat.Jpeg, Quality = 98 }, cancellationToken: TestContext.Current.CancellationToken).Data.Length;
            var atFloor = ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = ImageSaveFormat.Jpeg, Quality = ImageSaveEncoder.MinQuality }, cancellationToken: TestContext.Current.CancellationToken).Data.Length;
            Assert.True(atFloor < full);

            var limitKB = (int)((atFloor + full) / 2 / 1024);
            var result = ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = ImageSaveFormat.Jpeg, Quality = 98, MaxFileSizeKB = limitKB }, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.FitsSizeLimit);
            Assert.True(result.Data.Length <= limitKB * 1024);
            Assert.Equal((800, 600), (result.Width, result.Height)); // full size kept
            Assert.InRange(result.Quality, ImageSaveEncoder.MinQuality, 97);
            Assert.True(result.Attempts <= 8, $"{result.Attempts} encodes");
        }

        [Theory]
        [InlineData(ImageSaveFormat.Jpeg, false)]
        [InlineData(ImageSaveFormat.WebP, false)]
        [InlineData(ImageSaveFormat.Png, false)]
        [InlineData(ImageSaveFormat.WebP, true)]
        public void SizeLimit_ConvergesOnNoise_ByShrinking(ImageSaveFormat format, bool lossless)
        {
            using var source = Noise(1600, 1000);
            var preset = new ImageSavePreset { Format = format, Lossless = lossless, Quality = 90, MaxFileSizeKB = 200 };

            var sw = Stopwatch.StartNew();
            var result = ImageSaveEncoder.Encode(source, preset, cancellationToken: TestContext.Current.CancellationToken);
            _output.WriteLine($"{format}{(lossless ? " lossless" : "")}: {result.Width}x{result.Height} q{result.Quality} {result.Data.Length / 1024} KB in {result.Attempts} encodes, {sw.ElapsedMilliseconds} ms");

            Assert.True(result.FitsSizeLimit);
            Assert.True(result.Data.Length <= 200 * 1024, $"{result.Data.Length} bytes");
            Assert.True(result.Width < 1600);
            // the aspect survives the shrinking
            Assert.InRange(result.Width / (double)result.Height, 1.55, 1.65);
            // and the search is not a crawl: a quality pass, then a handful of sizes
            Assert.True(result.Attempts <= 16, $"{result.Attempts} encodes");
            // ...that lands close under the limit rather than far below it
            Assert.True(result.Data.Length > 200 * 1024 * 0.6, $"{result.Data.Length} bytes is needlessly small");

            using var codec = Open(result.Data);
            Assert.Equal((result.Width, result.Height), (codec.Info.Width, codec.Info.Height));
        }

        [Fact]
        public void SizeLimit_ThatCannotBeMet_ReportsTheSmallestTry()
        {
            using var source = Noise(800, 800);
            var result = ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = ImageSaveFormat.Png, MaxFileSizeKB = 1 }, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.FitsSizeLimit);
            Assert.NotNull(result.Data);
            Assert.True(Math.Max(result.Width, result.Height) <= ImageSaveEncoder.MinLongSide + 8, $"{result.Width}x{result.Height}");
            Assert.True(Math.Max(result.Width, result.Height) >= ImageSaveEncoder.MinLongSide - 8, $"{result.Width}x{result.Height}");
            Assert.True(result.Attempts <= 16, $"{result.Attempts} encodes");
        }

        [Fact]
        public void SpaceSaver_On_A4KScreenshot_FitsUnderOneMegabyte()
        {
            using var source = Screenshot(3840, 2160);
            var spaceSaver = ImageSavePreset.CreateBuiltIns()[3];

            var sw = Stopwatch.StartNew();
            var result = ImageSaveEncoder.Encode(source, spaceSaver, cancellationToken: TestContext.Current.CancellationToken);
            _output.WriteLine($"{result.Width}x{result.Height} q{result.Quality} {result.Data.Length / 1024} KB in {result.Attempts} encodes, {sw.ElapsedMilliseconds} ms");

            Assert.True(result.FitsSizeLimit);
            Assert.True(result.Data.Length <= 1024 * 1024);
        }

        [Fact]
        public void FromPixels_HonoursTheStride()
        {
            // two pixels per row, padded to 12 bytes
            var pixels = new byte[]
            {
                0, 0, 255, 255, 0, 255, 0, 255, 9, 9, 9, 9,
                255, 0, 0, 255, 0, 0, 0, 0, 9, 9, 9, 9,
            };

            using var bitmap = ImageSaveEncoder.FromPixels(pixels, 2, 2, 12);
            Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 0));
            Assert.Equal(new SKColor(0, 255, 0), bitmap.GetPixel(1, 0));
            Assert.Equal(SKColors.Blue, bitmap.GetPixel(0, 1));
            Assert.Equal(0, bitmap.GetPixel(1, 1).Alpha);
        }

        [Fact]
        public void Progress_EndsAtOne()
        {
            using var source = Noise(300, 300);
            double last = -1;
            var progress = new SyncProgress(v => last = v);
            ImageSaveEncoder.Encode(source, new ImageSavePreset { Format = ImageSaveFormat.Jpeg, MaxFileSizeKB = 20 }, progress, TestContext.Current.CancellationToken);
            Assert.Equal(1, last);
        }

        /// <summary>IProgress that reports inline (Progress&lt;T&gt; posts to a context).</summary>
        private sealed class SyncProgress(Action<double> report) : IProgress<double>
        {
            public void Report(double value) => report(value);
        }
    }
}
