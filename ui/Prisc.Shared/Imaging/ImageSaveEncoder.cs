using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Media;
using Prisc.Config;
using SkiaSharp;

namespace Prisc.Imaging
{
    /// <summary>What <see cref="ImageSaveEncoder.Encode"/> produced.</summary>
    public sealed class ImageSaveResult
    {
        /// <summary>The encoded file.</summary>
        public byte[] Data { get; init; }

        public ImageSaveFormat Format { get; init; }

        /// <summary>The pixel size of the encoded image (after the preset's resize, and any
        /// shrinking the size limit needed).</summary>
        public int Width { get; init; }

        public int Height { get; init; }

        /// <summary>The quality the file was encoded at; the preset's own unless the size limit
        /// traded it down. 0 for PNG and lossless WebP, which have none.</summary>
        public int Quality { get; init; }

        /// <summary>False when the preset has a size limit and even the smallest image the encoder
        /// is willing to make is over it; <see cref="Data"/> is then that smallest image.</summary>
        public bool FitsSizeLimit { get; init; } = true;

        /// <summary>How many times the encoder ran (1 without a size limit).</summary>
        public int Attempts { get; init; }
    }

    /// <summary>
    /// Turns the image editor's flattened canvas into a file the way an
    /// <see cref="ImageSavePreset"/> says: resized, flattened onto a background for JPEG, encoded,
    /// and, under a <see cref="ImageSavePreset.MaxFileSizeKB"/> limit, traded down until it fits.
    /// Platform-free (Skia only) and thread-agnostic: the editor runs it off the UI thread on
    /// a bitmap it owns for the duration.
    /// </summary>
    /// <remarks>
    /// The size search, for a file over the limit:
    /// <list type="number">
    /// <item>A lossy format first binary-searches the quality between the preset's and
    /// <see cref="MinQuality"/> for the highest that fits at full size.</item>
    /// <item>Then, at the lowest quality it was allowed (or the preset's own for a lossless one),
    /// it binary-searches the resolution. File size grows roughly with the pixel count, so the
    /// first guess is the area ratio the last miss implies, and the search narrows from there.</item>
    /// <item>It stops at <see cref="MinLongSide"/> pixels on the longer side and reports the
    /// smallest image it made when even that did not fit.</item>
    /// </list>
    /// Every probe is a real encode, so the count is kept low: about five for the quality and
    /// seven for the size, on images that get smaller as the search goes.
    /// </remarks>
    public static class ImageSaveEncoder
    {
        /// <summary>The lowest quality a size limit may push a lossy format to before it shrinks
        /// the image instead: below this JPEG blocks and WebP smearing make text hard to read.</summary>
        public const int MinQuality = 60;

        /// <summary>The smallest the size limit may shrink the longer side to, in pixels.</summary>
        public const int MinLongSide = 128;

        /// <summary>WebP's lossless "quality" is compression effort, not fidelity: 0 is fast and
        /// big, 100 slow and small. This is most of the size win for a fraction of the time.</summary>
        internal const float LosslessWebpEffort = 75;

        // how close the resolution search gets before it settles (longer side, pixels)
        private const int SizeSearchPrecisionPx = 8;
        private const int MaxQualityProbes = 6;
        private const int MaxSizeProbes = 8;

        /// <summary>A bitmap holding a copy of 32-bit pixels: BGRA, or RGBA when
        /// <paramref name="rgba"/> (what the editor's flattened canvas comes out as natively — BGRA
        /// on Windows, RGBA on macOS), alpha premultiplied unless <paramref name="premultiplied"/>
        /// is false. The caller disposes it.</summary>
        public static SKBitmap FromPixels(byte[] pixels, int width, int height, int stride, bool rgba = false, bool premultiplied = true)
        {
            ArgumentNullException.ThrowIfNull(pixels);
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width), "The image has no pixels.");
            if (stride < width * 4 || pixels.Length < (long)stride * (height - 1) + width * 4)
                throw new ArgumentException("The pixel buffer is smaller than the image.", nameof(pixels));

            var bitmap = new SKBitmap(new SKImageInfo(width, height,
                rgba ? SKColorType.Rgba8888 : SKColorType.Bgra8888,
                premultiplied ? SKAlphaType.Premul : SKAlphaType.Unpremul));
            var rowBytes = width * 4;
            var dest = bitmap.GetPixels();
            for (int y = 0; y < height; y++)
                Marshal.Copy(pixels, y * stride, dest + y * bitmap.RowBytes, rowBytes);

            bitmap.NotifyPixelsChanged();
            return bitmap;
        }

        /// <summary>The size <paramref name="preset"/> resizes a <paramref name="width"/> x
        /// <paramref name="height"/> image to: its scale, then its maximum width and height,
        /// keeping the aspect ratio and never enlarging.</summary>
        public static (int Width, int Height) TargetSize(int width, int height, ImageSavePreset preset)
        {
            double scale = Math.Clamp(preset?.ScalePercent ?? 100, 1, 100) / 100d;
            if (preset?.MaxWidth > 0)
                scale = Math.Min(scale, preset.MaxWidth / (double)width);
            if (preset?.MaxHeight > 0)
                scale = Math.Min(scale, preset.MaxHeight / (double)height);

            return Scaled(width, height, scale);
        }

        /// <summary>Encodes <paramref name="source"/> as <paramref name="preset"/> says. The source
        /// is only read. <paramref name="progress"/> reports 0-1 across the size search.</summary>
        public static ImageSaveResult Encode(SKBitmap source, ImageSavePreset preset,
            IProgress<double> progress = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(preset);

            using var image = SKImage.FromBitmap(source);
            var (baseWidth, baseHeight) = TargetSize(source.Width, source.Height, preset);
            var quality = Math.Clamp(preset.Quality, 1, 100);
            var limit = preset.MaxFileSizeKB > 0 ? preset.MaxFileSizeKB * 1024L : long.MaxValue;
            var attempts = 0;

            // the base-size render is reused by every quality probe
            using var baseBitmap = Render(image, baseWidth, baseHeight, preset);

            byte[] EncodeAt(SKBitmap bitmap, int q)
            {
                cancellationToken.ThrowIfCancellationRequested();
                attempts++;
                progress?.Report(Math.Min(0.95, attempts / (double)(1 + MaxQualityProbes + MaxSizeProbes)));
                return EncodeBitmap(bitmap, preset, q);
            }

            ImageSaveResult Result(byte[] data, int w, int h, int q, bool fits) => new()
            {
                Data = data,
                Format = preset.Format,
                Width = w,
                Height = h,
                Quality = preset.IsLossy ? q : 0,
                FitsSizeLimit = fits,
                Attempts = attempts,
            };

            var first = EncodeAt(baseBitmap, quality);
            if (first.Length <= limit)
            {
                progress?.Report(1);
                return Result(first, baseWidth, baseHeight, quality, true);
            }

            // 1. quality, at full size
            var floorQuality = Math.Min(quality, MinQuality);
            var lastMissSize = (long)first.Length;
            if (preset.IsLossy && quality > floorQuality)
            {
                var atFloor = EncodeAt(baseBitmap, floorQuality);
                if (atFloor.Length <= limit)
                {
                    // the highest quality that fits, between the floor (fits) and the preset's (misses)
                    int lo = floorQuality, hi = quality;
                    var best = atFloor;
                    for (int probe = 0; probe < MaxQualityProbes && hi - lo > 1; probe++)
                    {
                        var mid = (lo + hi) / 2;
                        var data = EncodeAt(baseBitmap, mid);
                        if (data.Length <= limit)
                        {
                            lo = mid;
                            best = data;
                        }
                        else
                        {
                            hi = mid;
                        }
                    }

                    progress?.Report(1);
                    return Result(best, baseWidth, baseHeight, lo, true);
                }

                lastMissSize = atFloor.Length;
            }

            // 2. resolution, at the floor quality (the preset's own for a lossless format)
            var sizeQuality = preset.IsLossy ? floorQuality : quality;
            var baseLong = Math.Max(baseWidth, baseHeight);
            var floorLong = Math.Min(baseLong, MinLongSide);
            var precision = Math.Max(SizeSearchPrecisionPx, baseLong / 100);

            // hiLong is the smallest longer side known to miss; best is the largest known to fit
            int hiLong = baseLong, bestLong = 0;
            byte[] bestData = null, smallestData = first;
            int bestW = 0, bestH = 0, smallestW = baseWidth, smallestH = baseHeight;

            for (int probe = 0; probe < MaxSizeProbes && hiLong > floorLong; probe++)
            {
                int tryLong;
                if (bestData == null)
                {
                    // nothing fits yet. Size grows about with the area, so shrink the side by the
                    // square root of the last overshoot, aiming a little under so the guess lands
                    var guess = hiLong * Math.Sqrt(limit / (double)lastMissSize) * 0.95;
                    tryLong = (int)Math.Clamp(Math.Floor(guess), floorLong, hiLong - 1);
                }
                else
                {
                    if (hiLong - bestLong <= precision)
                        break;
                    tryLong = (bestLong + hiLong) / 2;
                }

                var (w, h) = Scaled(baseWidth, baseHeight, tryLong / (double)baseLong);
                using var scaled = Render(image, w, h, preset);
                var data = EncodeAt(scaled, sizeQuality);

                if (data.Length < smallestData.Length)
                    (smallestData, smallestW, smallestH) = (data, w, h);

                if (data.Length <= limit)
                {
                    (bestData, bestW, bestH, bestLong) = (data, w, h, tryLong);
                }
                else
                {
                    hiLong = tryLong;
                    lastMissSize = data.Length;
                }
            }

            progress?.Report(1);
            return bestData != null
                ? Result(bestData, bestW, bestH, sizeQuality, true)
                : Result(smallestData, smallestW, smallestH, sizeQuality, false);
        }

        /// <summary>The bytes of <paramref name="bitmap"/> as an ordinary PNG, at its own size:
        /// what the clipboard's bitmap formats are made from once a preset has run, so the image
        /// pasted elsewhere shows what the preset did (resize, JPEG background, compression).</summary>
        public static byte[] EncodePng(SKBitmap bitmap)
        {
            using var pixmap = bitmap.PeekPixels();
            using var data = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, 6));
            return data.ToArray();
        }

        /// <summary>Decodes an encoded image (any format Skia reads) to a bitmap; null when it
        /// cannot be decoded. The caller disposes it.</summary>
        public static SKBitmap Decode(byte[] data) => data == null ? null : SKBitmap.Decode(data);

        private static (int Width, int Height) Scaled(int width, int height, double scale)
        {
            scale = Math.Clamp(scale, 0, 1);
            return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
        }

        /// <summary>The image at <paramref name="width"/> x <paramref name="height"/>, flattened
        /// onto the JPEG background when the format has no alpha.</summary>
        private static SKBitmap Render(SKImage image, int width, int height, ImageSavePreset preset)
        {
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888,
                preset.KeepsTransparency ? SKAlphaType.Premul : SKAlphaType.Opaque);
            var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);

            if (preset.KeepsTransparency)
                canvas.Clear(SKColors.Transparent);
            else
                canvas.Clear(ToOpaque(preset.JpegBackground));

            // a downscale reads from mipmaps, which is what keeps a large reduction (a 4K screenshot
            // down to a few hundred pixels) from aliasing text into noise
            var sampling = width == image.Width && height == image.Height
                ? new SKSamplingOptions(SKFilterMode.Nearest)
                : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawImage(image, new SKRect(0, 0, width, height), sampling, paint);
            canvas.Flush();
            return bitmap;
        }

        private static SKColor ToOpaque(Color color) => new(color.R, color.G, color.B, 0xFF);

        private static byte[] EncodeBitmap(SKBitmap bitmap, ImageSavePreset preset, int quality)
        {
            using var pixmap = bitmap.PeekPixels();
            using var data = preset.Format switch
            {
                ImageSaveFormat.Jpeg => pixmap.Encode(new SKJpegEncoderOptions(quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore)),
                ImageSaveFormat.WebP when preset.Lossless => pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, LosslessWebpEffort)),
                ImageSaveFormat.WebP => pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, quality)),
                _ => pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, 6)),
            };

            if (data == null)
                throw new InvalidOperationException($"The image could not be encoded as {ImageSaveFormats.Label(preset.Format)}.");

            return data.ToArray();
        }
    }
}
