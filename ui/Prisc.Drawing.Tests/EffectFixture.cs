using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;

namespace Prisc.Drawing.Tests
{
    /// <summary>Shared by the image effect tests: a temporary folder of generated PNGs, and pixel
    /// access. Colors are unpremultiplied in and premultiplied out.</summary>
    internal sealed class EffectFixture : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();

        public string Folder => _dir.FullName;

        public string PathOf(string name) => Path.Combine(_dir.FullName, name);

        public string Write(string name, int width, int height, Func<int, int, Color> color)
        {
            var path = PathOf(name);
            using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Premul);
            using (var fb = bitmap.Lock())
            {
                var row = new byte[width * 4];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        var c = color(x, y);
                        row[x * 4] = (byte)((c.B * c.A + 127) / 255);
                        row[x * 4 + 1] = (byte)((c.G * c.A + 127) / 255);
                        row[x * 4 + 2] = (byte)((c.R * c.A + 127) / 255);
                        row[x * 4 + 3] = c.A;
                    }

                    Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, row.Length);
                }
            }

            bitmap.Save(path, PngBitmapEncoderOptions.Default);
            return path;
        }

        public GraphicImage Image(int width, int height, Func<int, int, Color> color, string name = "image.png") =>
            new GraphicImage(Write(name, width, height, color), new Rect(0, 0, width, height), default);

        /// <summary>Colorful, detailed, and different everywhere, so that any pixel showing through
        /// is noticed.</summary>
        public static Color Noise(int x, int y)
        {
            var v = unchecked((uint)(x * 73856093 ^ y * 19349663) * 2654435761);
            return Color.FromRgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8));
        }

        public static byte[] Pixels(Bitmap bitmap) => EffectCompositor.ReadPixels(bitmap, new PixelRect(bitmap.PixelSize));

        public static (byte B, byte G, byte R, byte A) Pixel(Bitmap bitmap, int x, int y)
        {
            var p = EffectCompositor.ReadPixels(bitmap, new PixelRect(x, y, 1, 1));
            return (p[0], p[1], p[2], p[3]);
        }

        /// <summary>What the canvas exports for this one graphic.</summary>
        public static Bitmap Export(GraphicImage image)
        {
            var canvas = new DrawingCanvas { Tool = ToolType.None };
            canvas.GraphicsList.Add(image);
            return canvas.GraphicsList.DrawGraphicsToBitmap(Brushes.Transparent);
        }

        public static ObscureEffect Obscure(double x, double y, double width, double height, ObscureMode mode = ObscureMode.Solid,
                                            double radius = 8) => new ObscureEffect
        {
            P0 = new Point(x, y),
            P1 = new Point(x + width, y),
            P2 = new Point(x + width, y + height),
            P3 = new Point(x, y + height),
            BlurRadius = radius,
            Mode = mode,
        };

        public void Dispose() => _dir.Delete(true);
    }
}
