using System;
using System.IO;
using SkiaSharp;

namespace Prisc.Imaging
{
    /// <summary>
    /// Reads an image file the user asked to edit into the bitmap the editor starts from: any
    /// format Skia decodes (png, jpg, webp, bmp, gif — the first frame of an animated one),
    /// converted to sRGB BGRA and turned upright by the file's EXIF orientation, which is how
    /// every photo viewer shows a phone picture. Platform-free.
    /// </summary>
    public static class ImageFileImport
    {
        /// <summary>The upright image in <paramref name="path"/>, or null when the file is not an
        /// image Skia can read. The caller disposes it.</summary>
        public static SKBitmap Decode(string path)
        {
            using var stream = File.OpenRead(path);
            using var codec = SKCodec.Create(stream);
            if (codec == null)
                return null;

            var alpha = codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, alpha, SKColorSpace.CreateSrgb());

            var decoded = new SKBitmap(info);
            // frame 0 by default, which is the whole of a still and the first frame of an animation
            var result = codec.GetPixels(info, decoded.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                decoded.Dispose();
                return null;
            }

            decoded.NotifyPixelsChanged();

            var origin = codec.EncodedOrigin;
            if (origin is SKEncodedOrigin.TopLeft)
                return decoded;

            using (decoded)
                return Orient(decoded, origin);
        }

        /// <summary>The upright copy of <paramref name="source"/>, which is stored rotated or
        /// mirrored as <paramref name="origin"/> says.</summary>
        public static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
        {
            int w = source.Width, h = source.Height;
            var swaps = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            int dw = swaps ? h : w, dh = swaps ? w : h;

            // x' = scaleX*x + skewX*y + transX, y' = skewY*x + scaleY*y + transY
            var matrix = origin switch
            {
                SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),     // mirrored
                SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1), // 180°
                SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),   // flipped
                SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),       // transposed
                SKEncodedOrigin.RightTop => new SKMatrix(0, -1, dw, 1, 0, 0, 0, 0, 1),    // 90° clockwise
                SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, dw, -1, 0, dh, 0, 0, 1), // transverse
                SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, dh, 0, 0, 1),  // 90° counter-clockwise
                _ => SKMatrix.Identity,
            };

            var result = new SKBitmap(new SKImageInfo(dw, dh, source.ColorType, source.AlphaType, source.ColorSpace));
            using var canvas = new SKCanvas(result);
            canvas.Clear(SKColors.Transparent);
            canvas.SetMatrix(matrix);
            canvas.DrawBitmap(source, 0, 0);
            canvas.Flush();
            return result;
        }
    }
}
