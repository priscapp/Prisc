using System;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Prisc.Drawing.Graphics;
using ObscuredShape = Prisc.Drawing.Graphics.GraphicImage.ObscuredShape;

namespace Prisc.Drawing.Tests
{
    /// <summary>
    /// A verbatim copy of how obscured areas were drawn before image effects existed: an overlay
    /// over the image. Sessions from then must keep looking the same, so the effect tests compare
    /// against it. Do not update it to match the current renderer.
    /// </summary>
    internal sealed class LegacyObscureOverlay
    {
        private readonly Bitmap _imageSource;
        private readonly ObscuredShape[] _obscuredShapes;
        private Bitmap _imageObscured;

        private LegacyObscureOverlay(Bitmap source, ObscuredShape[] shapes)
        {
            _imageSource = source;
            _obscuredShapes = shapes;
        }

        public static Bitmap Render(Bitmap source, params ObscuredShape[] shapes)
        {
            var overlay = new LegacyObscureOverlay(source, shapes);
            overlay.UpdateObscureCache();

            var size = source.PixelSize;
            using var rtb = new RenderTargetBitmap(size, new Vector(96, 96));
            var all = new Rect(0, 0, size.Width, size.Height);
            using (var ctx = rtb.CreateDrawingContext())
            {
                ctx.DrawImage(source, all, all);
                ctx.DrawImage(overlay._imageObscured, all, all);
            }

            return TryCopyPixels(rtb);
        }

        private Geometry ShapeToGeometry(ObscuredShape obr)
        {
            StreamGeometry geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(obr.P0, true);
                ctx.LineTo(obr.P1);
                ctx.LineTo(obr.P2);
                ctx.LineTo(obr.P3);
                ctx.EndFigure(true);
            }

            return geo;
        }

        private static Bitmap TryCopyPixels(Bitmap source)
        {
            if (source.Format == null)
                return null;

            var format = source.Format.Value;
            var size = source.PixelSize;
            var stride = (size.Width * format.BitsPerPixel + 7) / 8;
            var buffer = Marshal.AllocHGlobal(stride * size.Height);
            try
            {
                source.CopyPixels(new PixelRect(size), buffer, stride * size.Height, stride);
                return new Bitmap(format, AlphaFormat.Premul, buffer, size, new Vector(96, 96), stride);
            }
            catch (NotSupportedException)
            {
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }


        private bool TryDrawBlurred(DrawingContext ctx, ObscuredShape shape, int pixelW, int pixelH)
        {
            if (_imageSource.Format is not { BitsPerPixel: 32 })
                return false;

            var format = _imageSource.Format.Value;
            var sigma = shape.BlurRadius > 0 ? shape.BlurRadius : 8;
            var region = ShapeRegion(shape, pixelW, pixelH, (int)Math.Ceiling(sigma * 3) + 1);
            if (region.Width <= 0 || region.Height <= 0)
                return true; // entirely off-image: nothing to obscure, but not a failure

            var stride = region.Width * 4;
            var pixels = new byte[stride * region.Height];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                _imageSource.CopyPixels(region, handle.AddrOfPinnedObject(), pixels.Length, stride);
            }
            catch (NotSupportedException)
            {
                return false;
            }
            finally
            {
                handle.Free();
            }

            BoxBlur.Blur3(pixels, region.Width, region.Height, sigma, 4);

            handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                // the raw-data constructor copies the buffer, so the pin ends with this scope
                using var blurred = new Bitmap(format, AlphaFormat.Premul, handle.AddrOfPinnedObject(), region.Size,
                                               new Vector(96, 96), stride);
                using (ctx.PushGeometryClip(ShapeToGeometry(shape)))
                    ctx.DrawImage(blurred, region.ToRect());
            }
            finally
            {
                handle.Free();
            }

            return true;
        }

        /// <summary>Shape bounds in image pixel space, inflated by <paramref name="pad"/> and
        /// clamped to the image.</summary>
        private static PixelRect ShapeRegion(ObscuredShape shape, int pixelW, int pixelH, int pad)
        {
            var minX = Math.Min(Math.Min(shape.P0.X, shape.P1.X), Math.Min(shape.P2.X, shape.P3.X));
            var maxX = Math.Max(Math.Max(shape.P0.X, shape.P1.X), Math.Max(shape.P2.X, shape.P3.X));
            var minY = Math.Min(Math.Min(shape.P0.Y, shape.P1.Y), Math.Min(shape.P2.Y, shape.P3.Y));
            var maxY = Math.Max(Math.Max(shape.P0.Y, shape.P1.Y), Math.Max(shape.P2.Y, shape.P3.Y));

            // clamp before narrowing: the points are unvalidated doubles and may sit far outside
            // int range (a NaN survives the clamp and narrows to 0, giving an empty region)
            var x0 = (int)Math.Clamp(Math.Floor(minX) - pad, 0, pixelW);
            var y0 = (int)Math.Clamp(Math.Floor(minY) - pad, 0, pixelH);
            var x1 = (int)Math.Clamp(Math.Ceiling(maxX) + pad, 0, pixelW);
            var y1 = (int)Math.Clamp(Math.Ceiling(maxY) + pad, 0, pixelH);

            return new PixelRect(x0, y0, x1 - x0, y1 - y0);
        }

        private bool UpdateObscureCache()
        {
            if (_obscuredShapes?.Any() != true)
            {
                _imageObscured = null;
                return false;
            }

            double blurScale = 0;
            Bitmap blurCache = null;

            var pixelW = _imageSource.PixelSize.Width;
            var pixelH = _imageSource.PixelSize.Height;

            // decision #24: NearestNeighbor visual scaling → PushRenderOptions(BitmapInterpolationMode.None)
            var obscured = new RenderTargetBitmap(new PixelSize(pixelW, pixelH), new Vector(96, 96));
            using (var ctx = obscured.CreateDrawingContext())
            using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
            {
                foreach (var o in _obscuredShapes)
                {
                    if (o.Mode == ObscureMode.Solid)
                    {
                        using (ctx.PushGeometryClip(ShapeToGeometry(o)))
                            ctx.DrawRectangle(Brushes.Black, null, new Rect(0, 0, pixelW, pixelH));
                        continue;
                    }

                    // Blur needs a pixel read-back, which a Bitmap is allowed not to support; fall
                    // through to mosaic when it fails, because an obscured region must never render
                    // unobscured.
                    if (o.Mode == ObscureMode.Blur && TryDrawBlurred(ctx, o, pixelW, pixelH))
                        continue;

                    var sc = o.BlurRadius > 0 ? 1 / o.BlurRadius : 0.125;

                    if (sc != blurScale || blurCache == null)
                    {
                        // decision #23: TransformedBitmap downscale → CreateScaledBitmap, cached per scale factor
                        blurScale = sc;
                        var scaledSize = new PixelSize(
                            Math.Max(1, (int)Math.Round(pixelW * sc)),
                            Math.Max(1, (int)Math.Round(pixelH * sc)));
                        blurCache?.Dispose();
                        blurCache = _imageSource.CreateScaledBitmap(scaledSize, BitmapInterpolationMode.LowQuality);
                    }

                    using (ctx.PushGeometryClip(ShapeToGeometry(o)))
                        ctx.DrawImage(blurCache, new Rect(0, 0, pixelW, pixelH));
                }
            }

            blurCache?.Dispose();

            // this overlay is drawn over the image every frame it renders; a live RenderTargetBitmap
            // is a surface-backed image (slower to draw repeatedly, and it pins a full GPU surface),
            // so copy the pixels out into an immutable bitmap and release the surface.
            var copied = TryCopyPixels(obscured);
            if (copied != null)
            {
                obscured.Dispose();
                _imageObscured = copied;
            }
            else
            {
                _imageObscured = obscured;
            }

            return true;
        }

        private static class BoxBlur
        {
            internal static void Blur3(byte[] data, int w, int h, double sigma, int channels = 1)
            {
                var tmp = new byte[data.Length];
                foreach (var size in BoxesForGauss(sigma, 3))
                {
                    var r = (size - 1) / 2;
                    if (r <= 0) continue;
                    BoxBlurH(data, tmp, w, h, r, channels);
                    BoxBlurV(tmp, data, w, h, r, channels);
                }
            }

            private static int[] BoxesForGauss(double sigma, int n)
            {
                var wIdeal = Math.Sqrt(12 * sigma * sigma / n + 1);
                var wl = (int)Math.Floor(wIdeal);
                if (wl % 2 == 0) wl--;
                var wu = wl + 2;
                var mIdeal = (12 * sigma * sigma - n * (double)wl * wl - 4.0 * n * wl - 3.0 * n) / (-4.0 * wl - 4);
                var m = (int)Math.Round(mIdeal);
                var sizes = new int[n];
                for (int i = 0; i < n; i++)
                    sizes[i] = i < m ? wl : wu;
                return sizes;
            }

            // sliding-window box blurs; samples outside the image count as zero (fully transparent),
            // so a caller blurring a cut-out region must pad it by the blur reach
            private static void BoxBlurH(byte[] src, byte[] dst, int w, int h, int r, int channels)
            {
                var div = 2 * r + 1;
                for (int c = 0; c < channels; c++)
                {
                    for (int y = 0; y < h; y++)
                    {
                        var row = y * w;
                        var sum = 0;
                        for (int x = 0; x < Math.Min(r, w); x++)
                            sum += src[(row + x) * channels + c];
                        for (int x = 0; x < w; x++)
                        {
                            if (x + r < w) sum += src[(row + x + r) * channels + c];
                            dst[(row + x) * channels + c] = (byte)(sum / div);
                            if (x - r >= 0) sum -= src[(row + x - r) * channels + c];
                        }
                    }
                }
            }

            private static void BoxBlurV(byte[] src, byte[] dst, int w, int h, int r, int channels)
            {
                var div = 2 * r + 1;
                for (int c = 0; c < channels; c++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        var sum = 0;
                        for (int y = 0; y < Math.Min(r, h); y++)
                            sum += src[(y * w + x) * channels + c];
                        for (int y = 0; y < h; y++)
                        {
                            if (y + r < h) sum += src[((y + r) * w + x) * channels + c];
                            dst[(y * w + x) * channels + c] = (byte)(sum / div);
                            if (y - r >= 0) sum -= src[((y - r) * w + x) * channels + c];
                        }
                    }
                }
            }
        }
    }
}
