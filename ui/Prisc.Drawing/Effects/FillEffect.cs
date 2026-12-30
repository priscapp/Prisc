using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Prisc.Drawing.Graphics;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// A bucket fill: a color painted through a mask that was computed once, when the fill was
    /// made, and never changes. The mask is a file next to the image's own bitmap, so the session
    /// and its undo history carry only a path.
    /// </summary>
    public sealed record FillEffect : ImageEffect, IRegionEffect
    {
        public Color Color { get; init; }

        /// <summary>The color that was clicked. A partly covered pixel is a mix of it and something
        /// else, and knowing it is what allows the fill to replace only its share.</summary>
        public Color Matched { get; init; }

        public string MaskFile { get; init; }

        /// <summary>Where the mask sits in the image, in image pixels.</summary>
        public PixelRect Region { get; init; }

        /// <summary>The obscures that were on screen when the mask was computed, by
        /// <see cref="ObscureEffect.Signature"/>. The mask was made from their output, so it holds
        /// nothing they hide. Any other obscure below the fill may cover something the mask shows
        /// the outline of (text, typically), so the mask is put through that obscure first.</summary>
        public string[] Over { get; init; } = Array.Empty<string>();

        internal FillMask Mask => FillMaskCache.Get(MaskFile, Region);

        IReadOnlyList<Point[]> IRegionEffect.GetOutline(GraphicImage owner) => Mask?.Outline;

        bool IRegionEffect.HitTest(GraphicImage owner, Point imagePoint) => Mask?.Contains(imagePoint) == true;

        internal override void Apply(EffectSurface surface)
        {
            var mask = Mask;
            if (mask == null)
                return; // the file is gone: nothing to paint, and nothing else depends on it

            var area = surface.Clip(Region);
            if (area.Width == 0)
                return;

            // the obscures the mask must go through can spread it past its own region
            List<ObscureEffect> filters = null;
            foreach (var obscure in surface.ObscuresBelow)
            {
                if (Array.IndexOf(Over ?? Array.Empty<string>(), obscure.Signature) >= 0)
                    continue;
                var bounds = surface.Clip(obscure.GetBounds(1));
                if (EffectSurface.Intersect(bounds, area).Width == 0)
                    continue;
                (filters ??= new List<ObscureEffect>()).Add(obscure);
            }

            if (filters != null)
                foreach (var obscure in filters)
                    area = Union(area, surface.Clip(obscure.GetBounds(1)));

            var coverage = mask.CopyCoverage(area);
            byte[] filtered = null;
            if (filters != null)
            {
                filtered = new byte[coverage.Length];
                foreach (var obscure in filters)
                    PutThrough(obscure, coverage, filtered, area, surface);
            }

            Paint(surface, area, coverage, filtered);
        }

        private static PixelRect Union(PixelRect a, PixelRect b)
        {
            if (b.Width == 0) return a;
            int x0 = Math.Min(a.X, b.X), y0 = Math.Min(a.Y, b.Y);
            return new PixelRect(x0, y0, Math.Max(a.Right, b.Right) - x0, Math.Max(a.Bottom, b.Bottom) - y0);
        }

        // treats the coverage as a gray image and obscures that; filtered collects where it happened
        private static void PutThrough(ObscureEffect obscure, byte[] coverage, byte[] filtered, PixelRect area, EffectSurface surface)
        {
            var inside = obscure.GetCoverage(area);
            for (int i = 0; i < filtered.Length; i++)
                filtered[i] = Math.Max(filtered[i], inside[i]);

            if (obscure.Mode == ObscureMode.Solid)
            {
                // a solid area keeps nothing of what is under it but its average
                long sum = 0, weight = 0;
                for (int i = 0; i < inside.Length; i++)
                {
                    sum += (long)coverage[i] * inside[i];
                    weight += inside[i];
                }

                var mean = weight == 0 ? 0 : (int)(sum / weight);
                for (int i = 0; i < inside.Length; i++)
                    if (inside[i] != 0)
                        coverage[i] = (byte)((coverage[i] * (255 - inside[i]) + mean * inside[i] + 127) / 255);
                return;
            }

            var length = surface.Width * surface.Height * 4;
            var pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                Array.Clear(pixels, 0, length);
                var gray = new EffectSurface(pixels, surface.Width, surface.Height);
                for (int i = 3; i < length; i += 4)
                    pixels[i] = 255;
                for (int y = 0; y < area.Height; y++)
                {
                    var to = (area.Y + y) * gray.Stride + area.X * 4;
                    for (int x = 0; x < area.Width; x++, to += 4)
                        pixels[to] = pixels[to + 1] = pixels[to + 2] = coverage[y * area.Width + x];
                }

                obscure.Apply(gray);

                for (int y = 0; y < area.Height; y++)
                {
                    var from = (area.Y + y) * gray.Stride + area.X * 4;
                    for (int x = 0; x < area.Width; x++, from += 4)
                        coverage[y * area.Width + x] = pixels[from];
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }
        }

        private void Paint(EffectSurface surface, PixelRect area, byte[] coverage, byte[] filtered)
        {
            var fill = Premultiply(Color);
            var matched = Premultiply(Matched);
            var keep = 255 - Color.A;
            var opaque = keep == 0 ? BitConverter.ToUInt32(new[] { Color.B, Color.G, Color.R, Color.A }) : 0;

            void PaintRow(int y)
            {
                var row = surface.Pixels.AsSpan((area.Y + y) * surface.Stride + area.X * 4, area.Width * 4);
                for (int x = 0; x < area.Width; x++)
                {
                    int i = y * area.Width + x, c = coverage[i];
                    if (c == 0)
                        continue;

                    // nearly every pixel of a typical fill
                    if (c == 255 && keep == 0)
                    {
                        MemoryMarshal.Cast<byte, uint>(row)[x] = opaque;
                        continue;
                    }

                    var p = row.Slice(x * 4, 4);
                    if (c == 255)
                    {
                        for (int k = 0; k < 4; k++)
                            p[k] = (byte)((p[k] * keep + 127) / 255 + fill[k]);
                    }
                    else if (filtered != null && filtered[i] != 0)
                    {
                        // the pixels here are no longer the ones the mask was measured on
                        for (int k = 0; k < 4; k++)
                            p[k] = (byte)((p[k] * (255 * 255 - c * Color.A) + fill[k] * c * 255 + 255 * 255 / 2) / (255 * 255));
                    }
                    else
                    {
                        // P = c * matched + (1 - c) * other. Swapping the matched share for the
                        // filled one leaves none of the old background in the edge of a glyph.
                        for (int k = 3; k >= 0; k--)
                        {
                            var change = c * (fill[k] * 255 - matched[k] * Color.A);
                            var v = p[k] + (int)Math.Round(change / (255.0 * 255.0));
                            p[k] = (byte)Math.Clamp(v, 0, k == 3 ? 255 : p[3]); // color never exceeds alpha
                        }
                    }
                }
            }

            if (area.Width * area.Height > 256 * 1024)
                Parallel.For(0, area.Height, PaintRow);
            else
                for (int y = 0; y < area.Height; y++)
                    PaintRow(y);
        }

        private static int[] Premultiply(Color c) =>
            new[] { (c.B * c.A + 127) / 255, (c.G * c.A + 127) / 255, (c.R * c.A + 127) / 255, c.A };
    }
}
