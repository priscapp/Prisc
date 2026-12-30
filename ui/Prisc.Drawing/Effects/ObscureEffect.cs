using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Prisc.Drawing.Graphics;
using Prisc.Drawing.Rendering;
using SkiaSharp;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// Makes an area of the image unreadable. This one is about privacy, so it fails closed: it
    /// replaces the pixels rather than covering them, and if anything goes wrong while it renders
    /// the area is painted black.
    /// </summary>
    public sealed record ObscureEffect : ImageEffect, IQuadEffect
    {
        // points are in image pixels
        public required Point P0 { get; init; }
        public required Point P1 { get; init; }
        public required Point P2 { get; init; }
        public required Point P3 { get; init; }

        public double BlurRadius { get; init; }

        public ObscureMode Mode { get; init; }

        internal static ObscureEffect FromShape(GraphicImage.ObscuredShape shape) => new ObscureEffect
        {
            P0 = shape.P0,
            P1 = shape.P1,
            P2 = shape.P2,
            P3 = shape.P3,
            BlurRadius = shape.BlurRadius,
            Mode = shape.Mode,
        };

        internal ObscureEffect WithShape(GraphicImage.ObscuredShape shape) => FromShape(shape) with { Id = Id, Hidden = Hidden };

        internal GraphicImage.ObscuredShape ToShape() => new GraphicImage.ObscuredShape(P0, P1, P2, P3, BlurRadius, Mode);

        internal Point[] Points => new[] { P0, P1, P2, P3 };

        // false for a position that says nothing (NaN, or so far out that Skia would drop the path)
        private bool IsPlaced => Array.TrueForAll(Points, p => Math.Abs(p.X) < 1e8 && Math.Abs(p.Y) < 1e8);

        private void ThrowIfNotPlaced()
        {
            if (!IsPlaced)
                throw new InvalidOperationException("The obscured area has no valid position.");
        }

        EffectQuad IQuadEffect.Quad => new EffectQuad(P0, P1, P3);

        ImageEffect IQuadEffect.WithQuad(EffectQuad quad) => this with { P0 = quad.P0, P1 = quad.P1, P2 = quad.P2, P3 = quad.P3 };

        IReadOnlyList<Point[]> IRegionEffect.GetOutline(GraphicImage owner) => IsPlaced ? new[] { Points } : null;

        bool IRegionEffect.HitTest(GraphicImage owner, Point imagePoint) => EffectQuad.PolygonContains(Points, imagePoint);

        /// <summary>Identifies the area and look of this obscure by value. A fill records it for the
        /// obscures its mask was computed over, see <see cref="FillEffect.Over"/>.</summary>
        internal string Signature
        {
            get
            {
                var text = string.Create(CultureInfo.InvariantCulture,
                                         $"{P0.X:R},{P0.Y:R};{P1.X:R},{P1.Y:R};{P2.X:R},{P2.Y:R};{P3.X:R},{P3.Y:R};{BlurRadius:R};{Mode}");
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 8).ToLowerInvariant();
            }
        }

        // the size both samplers use: 0 has always meant 8, and below 1 the mosaic would upscale
        private double Radius => BlurRadius > 0 ? Math.Max(1, BlurRadius) : 8;

        internal override bool FailsClosed => true;

        internal override void Apply(EffectSurface surface)
        {
            ThrowIfNotPlaced();
            switch (Mode)
            {
                case ObscureMode.Mosaic:
                    ApplyMosaic(surface);
                    break;
                case ObscureMode.Blur:
                    ApplyBlur(surface);
                    break;
                case ObscureMode.Solid:
                    surface.Draw((canvas, _) =>
                    {
                        using var path = ToPath();
                        using var paint = new SKPaint { Color = SKColors.Black, BlendMode = SKBlendMode.Src };
                        canvas.ClipPath(path, SKClipOperation.Intersect, true);
                        canvas.DrawRect(0, 0, surface.Width, surface.Height, paint);
                    });
                    break;
                default:
                    throw new InvalidOperationException("Unknown obscure mode.");
            }
        }

        // one bilinear sample per cell of a grid laid over the whole image, scaled back up in hard
        // squares; the grid does not depend on where the area is, so moving it does not make it crawl
        private void ApplyMosaic(EffectSurface surface)
        {
            surface.Draw((canvas, pixels) =>
            {
                var scale = 1 / Radius;
                var info = new SKImageInfo(Math.Max(1, (int)Math.Round(surface.Width * scale)),
                                           Math.Max(1, (int)Math.Round(surface.Height * scale)),
                                           SKColorType.Bgra8888, SKAlphaType.Premul);
                using var cells = new SKBitmap(info);
                using (var target = cells.PeekPixels())
                {
                    if (!pixels.ScalePixels(target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)))
                        throw new InvalidOperationException("Could not sample the image.");
                }

                // over opaque cells the two blend modes come to the same, except that Skia rounds a
                // pixel lying exactly between two cells the other way; SrcOver is what sessions
                // saved before effects were drawn with
                var opaque = true;
                var values = cells.GetPixelSpan();
                for (int i = 3; i < values.Length && opaque; i += 4)
                    opaque = values[i] == 255;

                cells.SetImmutable();
                using var image = SKImage.FromBitmap(cells);
                DrawInside(canvas, image, new SKRect(0, 0, surface.Width, surface.Height), opaque ? SKBlendMode.SrcOver : SKBlendMode.Src);
            });
        }

        // only the neighborhood of the area is blurred: a whole-image gaussian would cost several
        // passes over a 4K screenshot. The cut-out is padded by the blur reach.
        private void ApplyBlur(EffectSurface surface)
        {
            var sigma = Math.Min(Radius, 2000);
            var region = surface.Clip(GetBounds((int)Math.Ceiling(sigma * 3) + 1));
            if (region.Width == 0)
                return;

            var pixels = surface.CopyRegion(region);
            BoxBlur.Blur3(pixels, region.Width, region.Height, sigma);

            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                var info = new SKImageInfo(region.Width, region.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var pixmap = new SKPixmap(info, handle.AddrOfPinnedObject(), info.RowBytes);
                using var image = SKImage.FromPixels(pixmap);
                surface.Draw((canvas, _) => DrawInside(canvas, image, new SKRect(region.X, region.Y, region.Right, region.Bottom),
                                                      SKBlendMode.Src));
            }
            finally
            {
                handle.Free();
            }
        }

        // Where the image is translucent the blend mode has to be Src: the hidden pixels must be
        // replaced, not blended with. The clip's antialiased edge still mixes the two, as a shape's edge does.
        private void DrawInside(SKCanvas canvas, SKImage image, SKRect target, SKBlendMode mode)
        {
            if (image == null)
                throw new InvalidOperationException("Could not create the obscured pixels.");

            using var path = ToPath();
            using var paint = new SKPaint { BlendMode = mode };
            canvas.ClipPath(path, SKClipOperation.Intersect, true);
            canvas.DrawImage(image, target, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None), paint);
        }

        private SKPath ToPath()
        {
            var path = new SKPath();
            path.MoveTo((float)P0.X, (float)P0.Y);
            path.LineTo((float)P1.X, (float)P1.Y);
            path.LineTo((float)P2.X, (float)P2.Y);
            path.LineTo((float)P3.X, (float)P3.Y);
            path.Close();
            return path;
        }

        /// <summary>Bounds in image pixels, grown by <paramref name="pad"/>. Not clipped to the
        /// image.</summary>
        internal PixelRect GetBounds(int pad = 0)
        {
            ThrowIfNotPlaced();
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (var p in Points)
            {
                x0 = Math.Min(x0, p.X);
                y0 = Math.Min(y0, p.Y);
                x1 = Math.Max(x1, p.X);
                y1 = Math.Max(y1, p.Y);
            }

            var left = (int)Math.Floor(x0) - pad;
            var top = (int)Math.Floor(y0) - pad;
            var right = (int)Math.Ceiling(x1) + pad;
            var bottom = (int)Math.Ceiling(y1) + pad;
            return new PixelRect(left, top, right - left, bottom - top);
        }

        /// <summary>How much of each pixel of <paramref name="region"/> the area covers, 0 to 255.</summary>
        internal byte[] GetCoverage(PixelRect region)
        {
            ThrowIfNotPlaced();
            var coverage = new byte[region.Width * region.Height];
            var handle = GCHandle.Alloc(coverage, GCHandleType.Pinned);
            try
            {
                var info = new SKImageInfo(region.Width, region.Height, SKColorType.Alpha8, SKAlphaType.Premul);
                using var target = SKSurface.Create(info, handle.AddrOfPinnedObject(), info.RowBytes)
                                   ?? throw new InvalidOperationException("Could not create a coverage surface.");
                using var path = ToPath();
                using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                target.Canvas.Translate(-region.X, -region.Y);
                target.Canvas.DrawPath(path, paint);
                target.Canvas.Flush();
            }
            finally
            {
                handle.Free();
            }

            return coverage;
        }

        /// <summary>Solid black over every pixel the area touches, in plain code so that it still
        /// works when Skia is what failed. An area with no valid position takes the whole image,
        /// since there is no telling what it was meant to hide.</summary>
        internal override void ApplyFallback(EffectSurface surface)
        {
            var points = Points;
            var everything = !IsPlaced;
            for (int y = 0; y < surface.Height; y++)
            {
                double min = 0, max = surface.Width;
                if (!everything)
                {
                    min = double.MaxValue;
                    max = double.MinValue;
                    for (int i = 0; i < 4; i++)
                        SpanInRow(points[i], points[(i + 1) % 4], y, ref min, ref max);
                    if (min > max)
                        continue;
                }

                var from = (int)Math.Clamp(Math.Floor(min), 0, surface.Width);
                var to = (int)Math.Clamp(Math.Ceiling(max), 0, surface.Width);
                if (to > from)
                    MemoryMarshal.Cast<byte, uint>(surface.Pixels.AsSpan(y * surface.Stride + from * 4, (to - from) * 4)).Fill(BlackPixel);
            }
        }

        private static readonly uint BlackPixel = BitConverter.ToUInt32(new byte[] { 0, 0, 0, 255 });

        // widens min..max by the part of the edge a-b that lies in the pixel row at y
        private static void SpanInRow(Point a, Point b, int y, ref double min, ref double max)
        {
            if (a.Y > b.Y)
                (a, b) = (b, a);
            if (b.Y < y || a.Y > y + 1)
                return;

            var slope = b.Y > a.Y ? (b.X - a.X) / (b.Y - a.Y) : 0;
            var x0 = a.Y >= y ? a.X : a.X + (y - a.Y) * slope;
            var x1 = b.Y <= y + 1 ? b.X : a.X + (y + 1 - a.Y) * slope;
            min = Math.Min(min, Math.Min(x0, x1));
            max = Math.Max(max, Math.Max(x0, x1));
        }
    }
}
