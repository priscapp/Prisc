using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Prisc.Drawing.Graphics;
using SkiaSharp;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// The pixels effects work on: the whole image as premultiplied BGRA, holding the result of
    /// every effect applied so far.
    /// </summary>
    internal sealed class EffectSurface
    {
        /// <summary>May be longer than the image (it can come from a pool).</summary>
        public readonly byte[] Pixels;

        public readonly int Width;
        public readonly int Height;

        public int Stride => Width * 4;

        /// <summary>The image being composed; null for a scratch surface.</summary>
        public readonly GraphicImage Owner;

        /// <summary>The visible obscures already applied, for effects above them that carry detail
        /// of their own which those obscures were meant to hide.</summary>
        public readonly List<ObscureEffect> ObscuresBelow = new List<ObscureEffect>();

        public EffectSurface(byte[] pixels, int width, int height, GraphicImage owner = null)
        {
            Pixels = pixels;
            Width = width;
            Height = height;
            Owner = owner;
        }

        private static SKImageInfo Info(int width, int height) =>
            new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);

        /// <summary>Draws on the pixels with Skia. The pixmap is a view of the same memory.</summary>
        public void Draw(Action<SKCanvas, SKPixmap> draw)
        {
            var handle = GCHandle.Alloc(Pixels, GCHandleType.Pinned);
            try
            {
                var info = Info(Width, Height);
                using var pixmap = new SKPixmap(info, handle.AddrOfPinnedObject(), Stride);
                using var surface = SKSurface.Create(info, handle.AddrOfPinnedObject(), Stride)
                                    ?? throw new InvalidOperationException("Could not create a surface over the image pixels.");
                draw(surface.Canvas, pixmap);
                surface.Canvas.Flush();
            }
            finally
            {
                handle.Free();
            }
        }

        public PixelRect Clip(PixelRect rect) => Intersect(rect, new PixelRect(0, 0, Width, Height));

        /// <summary>Like PixelRect.Intersect, but safe for rects anywhere in int range, and always
        /// (0, 0, 0, 0) when empty.</summary>
        internal static PixelRect Intersect(PixelRect a, PixelRect b)
        {
            long x0 = Math.Max(a.X, b.X), y0 = Math.Max(a.Y, b.Y);
            long x1 = Math.Min((long)a.X + a.Width, (long)b.X + b.Width), y1 = Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height);
            return x1 <= x0 || y1 <= y0 ? default : new PixelRect((int)x0, (int)y0, (int)(x1 - x0), (int)(y1 - y0));
        }

        public byte[] CopyRegion(PixelRect region)
        {
            var copy = new byte[region.Width * region.Height * 4];
            for (int y = 0; y < region.Height; y++)
                Buffer.BlockCopy(Pixels, (region.Y + y) * Stride + region.X * 4, copy, y * region.Width * 4, region.Width * 4);
            return copy;
        }
    }
}
