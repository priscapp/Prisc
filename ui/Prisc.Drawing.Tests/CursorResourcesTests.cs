using System;
using System.Buffers.Binary;
using System.IO;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Prisc.Drawing;
using Xunit;

namespace Prisc.Drawing.Tests
{
    public class CursorResourcesTests
    {
        [Theory]
        [InlineData(1.0, 32)]
        [InlineData(1.25, 40)]
        [InlineData(2.0, 64)]
        public void Frame_HasAPixelForEachOnTheScreen_At32LogicalPixels(double scaling, int frame)
        {
            foreach (var file in new[] { "Default.cur", "BucketFill.cur", "Rotate.cur", "Grab.cur" })
            {
                var measured = CursorResources.MeasureFrame(file, scaling);
                Assert.Equal(frame, measured.FramePixelSize);
                Assert.Equal(32, measured.LogicalSize);
            }
        }

        [AvaloniaFact]
        public void MacCursorBitmap_SavesItsPng_WithTheDpiForItsScale()
        {
            using var source = new MemoryStream();
            using (var bitmap = new WriteableBitmap(new PixelSize(64, 64), new Vector(96, 96)))
                bitmap.Save(source, PngBitmapEncoderOptions.Default);

            // twice over, to see that the DPI a PNG already has is replaced
            var tagged = MacCursorBitmap.WithDpi(source.ToArray(), 300);
            using var cursor = new MacCursorBitmap(tagged, 2);
            using var saved = new MemoryStream();
            cursor.Save(saved, PngBitmapEncoderOptions.Default);
            var png = saved.ToArray();

            Assert.Equal(source.Length + 21, png.Length);
            int at = png.AsSpan().IndexOf("pHYs"u8);
            Assert.Equal(at, png.AsSpan().LastIndexOf("pHYs"u8));
            Assert.Equal(5669, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at + 4))); // 144 DPI, in pixels per metre

            saved.Position = 0;
            using var decoded = new Bitmap(saved); // still a valid PNG
            Assert.Equal(new PixelSize(64, 64), decoded.PixelSize);
        }
    }
}
