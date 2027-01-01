using System.Linq;
using Prisc.Drawing.Tools;
using Xunit;

namespace Prisc.Drawing.Tests
{
    /// <summary>The brush cursor's ring: centred on the hotspot, white inside black, and
    /// clamped to a visible, Windows-safe size.</summary>
    public class BrushCursorTests
    {
        private static (byte b, byte a) Px(byte[] pixels, int size, int x, int y)
        {
            int i = (y * size + x) * 4;
            return (pixels[i], pixels[i + 3]);
        }

        [Fact]
        public void Rasterize_SharesTheDiametersParity_WithAnEmptyCentre_CrispWhiteInsideBlack()
        {
            var pixels = BrushCursor.Rasterize(20, out int size);
            Assert.Equal(0, size % 2);
            int mid = size / 2;

            Assert.Equal(0, Px(pixels, size, mid, mid).a); // see-through middle

            // walking right from the centre: one fully white pixel, then one fully black, then nothing
            // (the row just below the centre, which sits on a pixel corner, so within a hair of the axis)
            var white = Px(pixels, size, mid + 9, mid);
            var black = Px(pixels, size, mid + 10, mid);
            var outside = Px(pixels, size, mid + 11, mid);
            Assert.True(white.b >= 250 && white.a == 255, $"white {white}");
            Assert.True(black.b <= 5 && black.a >= 250, $"black {black}");
            Assert.True(outside.a <= 5, $"outside {outside}");
        }

        [Fact]
        public void Rasterize_IsSymmetric()
        {
            var pixels = BrushCursor.Rasterize(13, out int size);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    Assert.Equal(Px(pixels, size, x, y), Px(pixels, size, size - 1 - x, y));
                    Assert.Equal(Px(pixels, size, x, y), Px(pixels, size, y, x));
                }
        }

        [Theory]
        [InlineData(0.5, BrushCursor.MinDiameter)]
        [InlineData(12.4, 12)]
        [InlineData(5000, BrushCursor.MaxSize - 4)]
        public void Quantize_ClampsToAVisibleWindowsSafeRing(double diameter, int expected)
        {
            Assert.Equal(expected, BrushCursor.Quantize(diameter));
            BrushCursor.Rasterize(BrushCursor.Quantize(diameter), out int size);
            Assert.True(size <= BrushCursor.MaxSize);
        }

        [Theory]
        [InlineData(2.0, false, 1)] // Windows sizes cursors in device pixels
        [InlineData(1.0, true, 1)]
        [InlineData(2.0, true, 2)]  // macOS Retina
        public void PixelsPerPoint_IsTheScreensOnMacOS(double renderScaling, bool isMacOS, int expected)
        {
            Assert.Equal(expected, BrushCursor.PixelsPerPoint(renderScaling, isMacOS));
        }

        [Theory]
        [InlineData(3.0)]
        [InlineData(20.0)]
        [InlineData(23.0)]
        [InlineData(5000.0)]
        public void Retina_CentresOnAWholePoint_WithTwoPixelBands(double diameterPx)
        {
            int diameter = BrushCursor.Quantize(diameterPx, 2);
            Assert.Equal(0, diameter % 2);
            var ring = BrushCursor.Rasterize(diameter, out int size, 2);
            Assert.Equal(0, size % 4); // the centre, size / 2 pixels in, is a whole number of points
            int mid = size / 2, r = diameter / 2;
            Assert.True(Px(ring, size, mid + r - 1, mid).b >= 200);
            Assert.True(Px(ring, size, mid + r, mid) is { b: <= 55, a: >= 250 });

            var tip = BrushCursor.QuantizeRect(diameterPx / 2, diameterPx, 2);
            var rect = BrushCursor.RasterizeRect(tip.Width, tip.Height, out int w, out int h, 2);
            Assert.Equal((0, 0), (w % 4, h % 4));
            int right = (w + tip.Width) / 2; // the first column outside the tip
            (byte, byte) white = (255, 255), black = (0, 255), clear = (0, 0);
            Assert.Equal(new[] { white, white, black, black, clear },
                         new[] { -2, -1, 0, 1, 2 }.Select(dx => Px(rect, w, right + dx, h / 2)));
        }
    }
}
