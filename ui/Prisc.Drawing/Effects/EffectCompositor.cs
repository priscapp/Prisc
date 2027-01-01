using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Prisc.Drawing.Graphics;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// Turns an image and its effects into the one bitmap that is drawn in the image's place, on
    /// screen and in an export alike. The original is never drawn under an effect, so there is
    /// nothing for a translucent or antialiased edge to let through.
    ///
    /// The result is kept until something it was made from changes. Composing runs in the render
    /// pass, so a drag costs one pass per frame however many pointer events arrive. While an effect
    /// is selected the pixels below it are kept as well, and dragging it starts over from those. The
    /// whole image is copied each time: a partial update that got its area wrong could leave pixels
    /// on screen that an obscure should have hidden.
    /// </summary>
    internal sealed class EffectCompositor
    {
        // everything the result depends on; the effects array is never changed in place
        private readonly record struct Inputs(ImageEffect[] Effects, Bitmap Source, bool CursorVisible, string CursorPath,
                                              PixelRect CursorPosition)
        {
            public bool SameImage(in Inputs other) => this with { Effects = null } == other with { Effects = null };
        }

        private Inputs _inputs;
        private Bitmap _result; // null with valid inputs: could not be composed
        private bool _ownsResult;

        // the surface right below the selected effect, and the inputs and number of effects behind it
        private byte[] _below;
        private Inputs _belowInputs;
        private int _belowCount;

        /// <summary>The bitmap to draw for the image, or null if there is none that is safe to draw
        /// (the caller must then paint the image black).</summary>
        public Bitmap Get(GraphicImage image, Bitmap source, ImageEffect[] effects, int selectedIndex)
        {
            var inputs = new Inputs(effects, source, image.CursorVisible, image.CursorFilePath, image.CursorPosition);
            if (inputs == _inputs)
                return _result;

            Bitmap result;
            var visible = Array.FindAll(effects, e => e.IsVisible(image));
            try
            {
                result = visible.Length == 0 ? source : Compose(image, inputs, selectedIndex);
            }
            catch (Exception e)
            {
                Debug.WriteLine("Image effects could not be composed: " + e);
                result = Array.Exists(visible, v => v.FailsClosed) ? null : source;
            }

            // draws already recorded hold their own reference to the old bitmap
            if (_ownsResult)
                _result?.Dispose();
            _result = result;
            _ownsResult = !ReferenceEquals(result, source);
            _inputs = inputs;
            return result;
        }

        /// <summary>Frees every bitmap and buffer.</summary>
        public void Clear()
        {
            if (_ownsResult)
                _result?.Dispose();
            _result = null;
            _ownsResult = false;
            _inputs = default;
            DropBelow();
        }

        /// <summary>Frees what is kept only while an effect is selected.</summary>
        public void DropBelow()
        {
            _below = null;
            _belowInputs = default;
        }

        private Bitmap Compose(GraphicImage image, in Inputs inputs, int selectedIndex)
        {
            var size = inputs.Source.PixelSize;
            var length = checked(size.Width * size.Height * 4);
            var pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var surface = new EffectSurface(pixels, size.Width, size.Height, image);
                var next = 0;
                if (selectedIndex >= 0 && CanUseBelow(inputs, selectedIndex))
                {
                    Buffer.BlockCopy(_below, 0, pixels, 0, length);
                    for (; next < selectedIndex; next++)
                        NoteObscure(surface, inputs.Effects[next]);
                }
                else
                {
                    ReadPixels(inputs.Source, new PixelRect(size), pixels);
                }

                for (; next < inputs.Effects.Length; next++)
                {
                    if (next == selectedIndex && !CanUseBelow(inputs, selectedIndex))
                    {
                        _below = pixels.AsSpan(0, length).ToArray();
                        _belowInputs = inputs;
                        _belowCount = selectedIndex;
                    }

                    var effect = inputs.Effects[next];
                    if (!effect.IsVisible(image))
                        continue;

                    try
                    {
                        effect.Apply(surface);
                    }
                    catch (Exception e)
                    {
                        Debug.WriteLine("Image effect could not be applied: " + e);
                        effect.ApplyFallback(surface);
                    }

                    NoteObscure(surface, effect);
                }

                if (selectedIndex < 0)
                    DropBelow();

                return CreateBitmap(pixels, size);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }

            void NoteObscure(EffectSurface surface, ImageEffect effect)
            {
                if (effect is ObscureEffect obscure && obscure.IsVisible(image))
                    surface.ObscuresBelow.Add(obscure);
            }
        }

        private bool CanUseBelow(in Inputs inputs, int count)
        {
            if (_below == null || _belowCount != count || !_belowInputs.SameImage(inputs))
                return false;
            for (int i = 0; i < count; i++)
                if (!ReferenceEquals(_belowInputs.Effects[i], inputs.Effects[i]))
                    return false;
            return true;
        }

        // ---- bitmaps to pixels and back ------------------------------------------------------

        private static Bitmap CreateBitmap(byte[] pixels, PixelSize size)
        {
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                // the raw-data constructor copies the buffer, so the pin ends with this scope
                return new Bitmap(PixelFormats.Bgra8888, AlphaFormat.Premul, handle.AddrOfPinnedObject(), size,
                                  new Vector(96, 96), size.Width * 4);
            }
            finally
            {
                handle.Free();
            }
        }

        /// <summary>The color of one premultiplied BGRA pixel.</summary>
        internal static Color GetColor(byte[] pixels, int offset)
        {
            int a = pixels[offset + 3];
            byte Unpremultiply(int v) => a == 0 ? (byte)0 : (byte)Math.Min(255, (v * 255 + a / 2) / a);
            return Color.FromArgb((byte)a, Unpremultiply(pixels[offset + 2]), Unpremultiply(pixels[offset + 1]), Unpremultiply(pixels[offset]));
        }

        /// <summary>Copies part of a bitmap as premultiplied BGRA, into <paramref name="target"/> or
        /// a new array.</summary>
        internal static byte[] ReadPixels(Bitmap bitmap, PixelRect region, byte[] target = null)
        {
            var length = checked(region.Width * region.Height * 4);
            target ??= new byte[length];

            var format = bitmap.Format;
            if ((format != PixelFormats.Bgra8888 && format != PixelFormats.Rgba8888) || bitmap.AlphaFormat == AlphaFormat.Unpremul)
            {
                // grayscale and other formats a PNG can decode to: let the renderer convert it
                using var converted = new RenderTargetBitmap(bitmap.PixelSize, new Vector(96, 96));
                using (var ctx = converted.CreateDrawingContext())
                    ctx.DrawImage(bitmap, new Rect(bitmap.Size), new Rect(bitmap.PixelSize.ToSize(1)));
                format = converted.Format;
                if (format != PixelFormats.Bgra8888 && format != PixelFormats.Rgba8888)
                    throw new NotSupportedException("Unsupported pixel format.");
                Copy(converted);
            }
            else
            {
                Copy(bitmap);
            }

            if (format == PixelFormats.Rgba8888)
                for (int i = 0; i < length; i += 4)
                    (target[i], target[i + 2]) = (target[i + 2], target[i]);
            return target;

            void Copy(Bitmap from)
            {
                var handle = GCHandle.Alloc(target, GCHandleType.Pinned);
                try
                {
                    from.CopyPixels(region, handle.AddrOfPinnedObject(), length, region.Width * 4);
                }
                finally
                {
                    handle.Free();
                }
            }
        }
    }
}
