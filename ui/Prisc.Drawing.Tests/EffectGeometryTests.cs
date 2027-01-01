using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;
using Xunit;
using static Prisc.Drawing.Tests.EffectFixture;

namespace Prisc.Drawing.Tests
{
    /// <summary>Canvas and image coordinates, and picking, moving and resizing effects, on images
    /// that are rotated, flipped, cropped and stretched in every combination.</summary>
    public class EffectGeometryTests
    {
        private const int W = 120, H = 90;

        public static IEnumerable<object[]> Transforms() =>
            from angle in new[] { 0.0, 30, -115 }
            from flipX in new[] { 1, -1 }
            from flipY in new[] { 1, -1 }
            from cropped in new[] { false, true }
            from stretch in new[] { false, true }
            select new object[] { angle, flipX, flipY, cropped, stretch };

        private static GraphicImage Transformed(EffectFixture files, double angle, int flipX, int flipY, bool cropped, bool stretch)
        {
            var crop = cropped ? new PixelRect(20, 10, 80, 70) : default;
            var size = cropped ? new Size(80, 70) : new Size(W, H);
            if (stretch)
                size = new Size(size.Width * 1.75, size.Height * 0.6);
            return new GraphicImage(files.Write("image.png", W, H, Noise), new Rect(new Point(300, 200), size), crop, angle, flipX, flipY);
        }

        private static void AssertClose(Point expected, Point actual, double tolerance = 1e-6) =>
            Assert.True(Math.Abs(expected.X - actual.X) < tolerance && Math.Abs(expected.Y - actual.Y) < tolerance,
                        $"expected {expected}, got {actual}");

        [AvaloniaTheory]
        [MemberData(nameof(Transforms))]
        public void CanvasAndImagePoints_AreInverses(double angle, int flipX, int flipY, bool cropped, bool stretch)
        {
            using var files = new EffectFixture();
            var img = Transformed(files, angle, flipX, flipY, cropped, stretch);
            foreach (var p in new[] { new Point(0, 0), new Point(33.5, 61), new Point(W, H), new Point(-10, 200) })
                AssertClose(p, img.CanvasToImage(img.ImageToCanvas(p)));

            // and they are what is drawn: a pixel marked black in the image shows up where the
            // conversion says it is
            img.AddEffect(Obscure(58, 38, 8, 8));
            using var export = Export(img);
            var bounds = img.Bounds;
            var center = img.ImageToCanvas(new Point(62, 42));
            Assert.Equal((0, 0, 0, 255), Pixel(export, (int)(center.X - bounds.X), (int)(center.Y - bounds.Y)));
        }

        [AvaloniaTheory]
        [MemberData(nameof(Transforms))]
        public void DrawnObscure_CoversTheCanvasRectangle_AndIsHitThere(double angle, int flipX, int flipY, bool cropped, bool stretch)
        {
            using var files = new EffectFixture();
            var img = Transformed(files, angle, flipX, flipY, cropped, stretch);
            var center = img.UnrotatedBounds.Center;
            var drawn = new Rect(center.X - 12, center.Y - 8, 24, 16);
            var effect = img.AddObscuredArea(drawn, 8, ObscureMode.Solid);

            Assert.Same(effect, img.HitTestEffect(center));
            Assert.Same(effect, img.HitTestEffect(drawn.TopLeft + new Vector(0.1, 0.1)));
            Assert.Same(effect, img.HitTestEffect(drawn.BottomRight - new Vector(0.1, 0.1)));
            Assert.Null(img.HitTestEffect(drawn.TopLeft - new Vector(1, 1)));

            var quad = ((IQuadEffect)effect).Quad;
            AssertClose(drawn.TopLeft, img.ImageToCanvas(quad.P0));
            AssertClose(drawn.BottomRight, img.ImageToCanvas(quad.P2));

            var outline = img.GetEffectOutline(effect).Bounds;
            AssertClose(drawn.TopLeft, outline.TopLeft, 1e-3);
            AssertClose(drawn.BottomRight, outline.BottomRight, 1e-3);
        }

        [AvaloniaTheory]
        [MemberData(nameof(Transforms))]
        public void Handles_ResizeInCanvasTerms(double angle, int flipX, int flipY, bool cropped, bool stretch)
        {
            using var files = new EffectFixture();
            var img = Transformed(files, angle, flipX, flipY, cropped, stretch);
            var c = img.UnrotatedBounds.Center;
            var drawn = new Rect(c.X - 12, c.Y - 8, 24, 16);
            var quad = ((IQuadEffect)img.AddObscuredArea(drawn, 8)).Quad;

            for (int handle = 1; handle <= EffectQuad.HandleCount; handle++)
            {
                var from = img.ImageToCanvas(quad.GetHandle(handle));
                var to = from + new Vector(handle is 1 or 7 or 8 ? -5 : 5, handle is 1 or 2 or 3 ? -4 : 4);
                var resized = quad.Resize(handle, img.CanvasToImage(to), false);

                var expected = new Rect(
                    new Point(handle is 1 or 7 or 8 ? drawn.Left - 5 : drawn.Left, handle is 1 or 2 or 3 ? drawn.Top - 4 : drawn.Top),
                    new Point(handle is 3 or 4 or 5 ? drawn.Right + 5 : drawn.Right, handle is 5 or 6 or 7 ? drawn.Bottom + 4 : drawn.Bottom));
                AssertClose(expected.TopLeft, img.ImageToCanvas(resized.P0));
                AssertClose(expected.TopRight, img.ImageToCanvas(resized.P1));
                AssertClose(expected.BottomRight, img.ImageToCanvas(resized.P2));
                AssertClose(expected.BottomLeft, img.ImageToCanvas(resized.P3));
            }
        }

        [Fact]
        public void Resize_PastTheOtherSide_TurnsOverAndComesBack()
        {
            var quad = new EffectQuad(new Point(10, 10), new Point(30, 10), new Point(10, 20));
            var over = quad.Resize(4, new Point(5, 0), false);
            Assert.Equal((new Point(5, 10), new Point(10, 20)), (over.P0, over.P2));
            Assert.Equal(quad, quad.Resize(4, new Point(30, 99), false));

            var thin = quad.Resize(4, new Point(10, 0), false); // onto the opposite edge
            Assert.Equal(1, thin.P1.X - thin.P0.X, 9);
            var thinLeft = quad.Resize(8, new Point(30, 0), false);
            Assert.Equal((29.0, 30.0), (Math.Round(thinLeft.P0.X, 9), Math.Round(thinLeft.P1.X, 9)));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(5)]
        [InlineData(7)]
        public void Resize_KeepingTheAspect_HoldsTheOppositeCorner(int handle)
        {
            var quad = new EffectQuad(new Point(10, 10), new Point(30, 10), new Point(10, 20));
            var corner = quad.GetHandle(handle);
            var opposite = quad.GetHandle((handle + 3) % 8 + 1);
            var target = corner + (corner - opposite) * 0.5 + new Vector(0, Math.Sign(corner.Y - 15) * -2);
            var r = quad.Resize(handle, target, true);
            Assert.Equal(2, (r.P1.X - r.P0.X) / (r.P3.Y - r.P0.Y), 9);
            Assert.Equal(30, r.P1.X - r.P0.X, 9);
            Assert.Contains(opposite, r.ToPoints());
        }

        [Fact]
        public void Resize_OfAQuadWithNoArea_DoesNothing()
        {
            var quad = new EffectQuad(new Point(1, 2), new Point(3, 4), new Point(7, 8));
            Assert.Equal(quad, quad.Resize(5, new Point(50, 50), false));
        }

        [AvaloniaFact]
        public void HitTest_TakesTheTopmostVisibleEffect_AndOnlyWithinTheCrop()
        {
            using var files = new EffectFixture();
            var img = new GraphicImage(files.Write("image.png", W, H, Noise), new Rect(0, 0, 60, 60), new PixelRect(0, 0, 60, 60));
            var a = Obscure(10, 10, 30, 30);
            var b = Obscure(20, 20, 90, 30);
            img.AddEffect(a);
            img.AddEffect(b);
            Assert.Same(b, img.HitTestEffect(new Point(25, 25)));
            Assert.Same(a, img.HitTestEffect(new Point(12, 12)));
            Assert.Null(img.HitTestEffect(new Point(5, 5)));
            Assert.Null(img.HitTestEffect(new Point(80, 30))); // on the obscure, but cropped away

            b.SetVisible(img, false);
            Assert.Same(a, img.HitTestEffect(new Point(25, 25)));
        }

        [AvaloniaFact]
        public void ObscureBox_CountsWhenItTouchesTheImageAtAll()
        {
            using var files = new EffectFixture();
            var img = files.Image(W, H, Noise);
            Assert.NotNull(img.AddObscuredArea(new Rect(-10, -10, W + 20, H + 20), 8)); // all four corners outside
            Assert.NotNull(img.AddObscuredArea(new Rect(-10, 20, W + 20, 5), 8)); // a strip right across
            Assert.Null(img.AddObscuredArea(new Rect(W, 0, 10, 10), 8)); // next to it
            Assert.Null(img.AddObscuredArea(new Rect(5, 5, 0, 10), 8));

            img.Angle = 45; // inside the bounds, outside the rotated image
            Assert.Null(img.AddObscuredArea(new Rect(img.Bounds.TopLeft, new Size(5, 5)), 8));
            Assert.Equal(2, img.Effects.Count);
        }
    }
}
