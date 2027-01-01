using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Prisc.Drawing.Tools
{
    /// <summary>
    /// The brush's cursor: a ring the width of an ordinary stroke (see ToolBrush.CursorPressure; in device
    /// pixels at the current zoom), drawn as a thin white ring inside a thin black one so it reads on
    /// any artwork. Each is as wide as <see cref="PixelsPerPoint(DrawingCanvas)"/>.
    /// Rasterised by hand with analytic coverage rather than through a DrawingContext,
    /// so the result is exact and needs no render pass. Ring cursors are cached per diameter and never
    /// disposed: several canvases (one per monitor, each at its own scaling) hold rings of different
    /// sizes at once, and disposing the previous diameter's cursor broke the one another canvas was
    /// still showing. Diameters are whole pixels below <see cref="MaxSize"/>, so the cache is bounded.
    /// The highlighter's is the same two bands around its rectangular tip (<see cref="GetRect"/>).
    /// </summary>
    internal static class BrushCursor
    {
        /// <summary>Below this diameter the ring would close up into a blob.</summary>
        internal const int MinDiameter = 7;

        /// <summary>Windows draws larger cursors unreliably; a bigger brush keeps a 256px ring.
        /// In points on macOS, like the other two limits.</summary>
        internal const int MaxSize = 256;

        /// <summary>Below this width a rectangle's two white sides would touch.</summary>
        internal const int MinRectWidth = 3;

        private static readonly Dictionary<(int Diameter, int PixelsPerPoint), Cursor> _rings = new();

        private static (PixelSize Tip, int PixelsPerPoint) _cachedRectKey;
        private static Cursor _cachedRect;

        /// <summary>
        /// Device pixels per unit of cursor size. Windows HCURSORs are sized in device pixels, so
        /// that is 1. macOS sizes cursors, and places their hotspots, in whole points, two pixels each
        /// on a Retina screen: the outline is that much heavier there, to look the same.
        /// </summary>
        public static int PixelsPerPoint(DrawingCanvas canvas) => PixelsPerPoint(canvas.DpiZoom, OperatingSystem.IsMacOS());

        internal static int PixelsPerPoint(double renderScaling, bool isMacOS) =>
            isMacOS ? Math.Max(1, (int)Math.Round(renderScaling)) : 1;

        /// <summary>The cursor for a brush <paramref name="diameterPx"/> device pixels across.</summary>
        public static Cursor Get(double diameterPx, int pixelsPerPoint)
        {
            int diameter = Quantize(diameterPx, pixelsPerPoint);
            if (_rings.TryGetValue((diameter, pixelsPerPoint), out var cached))
                return cached;

            var pixels = Rasterize(diameter, out int size, pixelsPerPoint);
            var cursor = CreateCursor(pixels, size, size, pixelsPerPoint);
            _rings[(diameter, pixelsPerPoint)] = cursor;
            return cursor;
        }

        /// <summary>The cursor for a rectangular tip <paramref name="widthPx"/> by
        /// <paramref name="heightPx"/> device pixels, hotspot at its centre.</summary>
        public static Cursor GetRect(double widthPx, double heightPx, int pixelsPerPoint)
        {
            var tip = QuantizeRect(widthPx, heightPx, pixelsPerPoint);
            if ((tip, pixelsPerPoint) == _cachedRectKey && _cachedRect != null)
                return _cachedRect;

            var pixels = RasterizeRect(tip.Width, tip.Height, out int w, out int h, pixelsPerPoint);
            var previous = _cachedRect;
            _cachedRect = CreateCursor(pixels, w, h, pixelsPerPoint);
            _cachedRectKey = (tip, pixelsPerPoint);
            previous?.Dispose();
            return _cachedRect;
        }

        private static Cursor CreateCursor(byte[] pixels, int w, int h, int pixelsPerPoint)
        {
            var bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var fb = bitmap.Lock())
            {
                for (int y = 0; y < h; y++)
                    Marshal.Copy(pixels, y * w * 4, fb.Address + y * fb.RowBytes, w * 4);
            }

            if (pixelsPerPoint == 1)
                return new Cursor(bitmap, new PixelPoint(w / 2, h / 2));

            using var png = new MemoryStream();
            using (bitmap)
                bitmap.Save(png, PngBitmapEncoderOptions.Default);
            return new Cursor(new MacCursorBitmap(png.ToArray(), pixelsPerPoint),
                              new PixelPoint(w / 2 / pixelsPerPoint, h / 2 / pixelsPerPoint));
        }

        /// <summary>Whole pixels, each side clamped like <see cref="Quantize"/> (the width to
        /// <see cref="MinRectWidth"/>, so a thin tip still shows a white core).</summary>
        internal static PixelSize QuantizeRect(double widthPx, double heightPx, int pixelsPerPoint = 1) =>
            new PixelSize(Quantize(widthPx, MinRectWidth, pixelsPerPoint), Quantize(heightPx, MinDiameter, pixelsPerPoint));

        /// <summary>
        /// Premultiplied BGRA pixels of a bitmap centred on a <paramref name="width"/> by
        /// <paramref name="height"/> rectangle: its outermost pixel row/column white, and a 1px
        /// black band just outside (each <paramref name="band"/> wide). The rectangle is
        /// pixel-aligned, so both bands are crisp.
        /// </summary>
        internal static byte[] RasterizeRect(int width, int height, out int w, out int h, int band = 1)
        {
            w = BitmapSize(width, band);
            h = BitmapSize(height, band);
            var pixels = new byte[w * h * 4];
            int left = (w - width) / 2, top = (h - height) / 2;

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    // how far inside the rectangle's nearest edge, negative outside
                    int depth = Math.Min(Math.Min(x - left, left + width - 1 - x), Math.Min(y - top, top + height - 1 - y));
                    if (depth < -band || depth >= band)
                        continue;

                    byte grey = depth >= 0 ? (byte)255 : (byte)0;
                    int i = (y * w + x) * 4;
                    pixels[i] = grey;
                    pixels[i + 1] = grey;
                    pixels[i + 2] = grey;
                    pixels[i + 3] = 255;
                }
            }

            return pixels;
        }

        /// <summary>Whole pixels, clamped so the ring is visible and the bitmap stays within
        /// <see cref="MaxSize"/> (the black ring sits outside the diameter, plus one pixel of AA).</summary>
        internal static int Quantize(double diameterPx, int pixelsPerPoint = 1) => Quantize(diameterPx, MinDiameter, pixelsPerPoint);

        // even where a point is two pixels, for the centre to come out at a whole point
        private static int Quantize(double px, int min, int pixelsPerPoint) =>
            Math.Clamp((int)Math.Round(px / pixelsPerPoint) * pixelsPerPoint, min * pixelsPerPoint, (MaxSize - 4) * pixelsPerPoint);

        /// <summary>Room for the black band and as much slack on each side. Where a point is several
        /// pixels the centre, which is the hotspot, has to be at a whole one.</summary>
        private static int BitmapSize(int extent, int band)
        {
            int size = extent + 4 * band;
            return band == 1 ? size : (size + 2 * band - 1) / (2 * band) * (2 * band);
        }

        /// <summary>
        /// Premultiplied BGRA pixels of a square bitmap centred on the ring. The white ring covers
        /// radii [r − 1, r] and the black ring [r, r + 1] (or <paramref name="band"/> in place of 1),
        /// r = diameter / 2; coverage is the overlap
        /// of each band with a 1px box filter on the distance. The bitmap's size has the diameter's
        /// parity, so the centre lands on a pixel corner (even) or a pixel centre (odd) and every
        /// band edge falls between pixels where the ring crosses the axes: crisp, not half-blurred.
        /// The hotspot is the pixel at or just below-right of the centre.
        /// </summary>
        internal static byte[] Rasterize(int diameter, out int size, int band = 1)
        {
            double r = diameter / 2.0;
            size = BitmapSize(diameter, band);
            double c = size / 2.0;
            var pixels = new byte[size * size * 4];

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    double dx = x + 0.5 - c, dy = y + 0.5 - c;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    double white = Band(d, r - band, r);
                    double black = Band(d, r, r + band);
                    double alpha = white + black;
                    if (alpha <= 0)
                        continue;

                    byte grey = (byte)Math.Round(255 * white); // premultiplied: white contributes its coverage
                    int i = (y * size + x) * 4;
                    pixels[i] = grey;
                    pixels[i + 1] = grey;
                    pixels[i + 2] = grey;
                    pixels[i + 3] = (byte)Math.Round(255 * Math.Min(1, alpha));
                }
            }

            return pixels;
        }

        // coverage of the band [inner, outer] by a pixel whose centre is d from the ring's centre
        private static double Band(double d, double inner, double outer) =>
            Math.Clamp(outer - d + 0.5, 0, 1) - Math.Clamp(inner - d + 0.5, 0, 1);
    }
}
