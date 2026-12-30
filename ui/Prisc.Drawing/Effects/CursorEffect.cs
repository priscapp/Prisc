using System;
using System.Collections.Generic;
using Avalonia;
using Prisc.Drawing.Graphics;
using SkiaSharp;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// The captured mouse cursor. The file, its position and whether it shows stay on the image
    /// (<see cref="GraphicImage.CursorVisible"/>, the property bar's cursor toggle); this holds its
    /// place in the order. An image with a cursor file has exactly one, whether or not it shows.
    /// </summary>
    public sealed record CursorEffect : ImageEffect, IRegionEffect
    {
        internal const string CursorId = "cursor";

        public CursorEffect()
        {
            Id = CursorId;
        }

        public override bool IsListed(GraphicImage owner) => owner.HasCursor;

        public override bool IsVisible(GraphicImage owner) => owner.CursorVisible && owner.HasCursor;

        internal override void SetVisible(GraphicImage owner, bool visible) => owner.CursorVisible = visible;

        internal override void Delete(GraphicImage owner) => owner.CursorVisible = false;

        IReadOnlyList<Point[]> IRegionEffect.GetOutline(GraphicImage owner)
        {
            var r = EffectSurface.Intersect(owner.CursorPosition, new PixelRect(0, 0, owner.BitmapPixelWidth, owner.BitmapPixelHeight));
            if (r.Width == 0)
                return null;
            return new[] { new[] { new Point(r.X, r.Y), new Point(r.Right, r.Y), new Point(r.Right, r.Bottom), new Point(r.X, r.Bottom) } };
        }

        bool IRegionEffect.HitTest(GraphicImage owner, Point imagePoint) => owner.CursorPosition.ToRect().Contains(imagePoint);

        // The capturer's cursor.png is not a cursor on transparency: it is an opaque piece of the
        // desktop with the cursor drawn on it. Copied as is over an effect it would put the
        // original screen back, so for such a file only the pixels that differ from the image are
        // the cursor, and even those are left out of an obscured area, because their antialiased
        // edges are mixed with what is being hidden.
        internal override void Apply(EffectSurface surface)
        {
            var owner = surface.Owner;
            var rect = owner.CursorPosition;
            var target = surface.Clip(rect);
            if (target.Width == 0)
                return;

            using var cursor = Load(owner.CursorFilePath, rect.Size, out var opaque);
            var pixels = cursor.GetPixelSpan();
            var original = opaque ? EffectCompositor.ReadPixels(owner.ImageSource, target) : null;

            var hidden = new List<byte[]>();
            if (opaque)
                foreach (var obscure in surface.ObscuresBelow)
                    hidden.Add(obscure.GetCoverage(target));

            for (int y = 0; y < target.Height; y++)
            {
                for (int x = 0; x < target.Width; x++)
                {
                    var i = y * target.Width + x;
                    var from = pixels.Slice((target.Y - rect.Y + y) * cursor.RowBytes + (target.X - rect.X + x) * 4, 4);
                    var to = surface.Pixels.AsSpan((target.Y + y) * surface.Stride + (target.X + x) * 4, 4);

                    if (opaque)
                    {
                        if (from.SequenceEqual(original.AsSpan(i * 4, 4)) || hidden.Exists(h => h[i] != 0))
                            continue;
                        from.CopyTo(to);
                        continue;
                    }

                    var keep = 255 - from[3];
                    for (int c = 0; c < 4; c++)
                        to[c] = (byte)(from[c] + (to[c] * keep + 127) / 255);
                }
            }
        }

        private static SKBitmap Load(string path, PixelSize size, out bool opaque)
        {
            var bitmap = SKBitmap.Decode(path) ?? throw new InvalidOperationException("Could not read the cursor image.");
            try
            {
                var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                if (bitmap.Info.Width != info.Width || bitmap.Info.Height != info.Height ||
                    bitmap.ColorType != info.ColorType || bitmap.AlphaType == SKAlphaType.Unpremul)
                {
                    var converted = new SKBitmap(info);
                    using (var from = bitmap.PeekPixels())
                    using (var to = converted.PeekPixels())
                        from.ScalePixels(to, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    bitmap.Dispose();
                    bitmap = converted;
                }

                var pixels = bitmap.GetPixelSpan();
                opaque = true;
                for (int i = 3; i < pixels.Length && opaque; i += 4)
                    opaque = pixels[i] == 255;
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
    }
}
