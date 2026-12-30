using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;
using Xunit;
using static Prisc.Drawing.Tests.EffectFixture;

namespace Prisc.Drawing.Tests
{
    /// <summary>What effects do to an image's pixels. Most of these are about privacy: an obscured
    /// area must be unreadable in everything that is drawn or exported, whatever is above it, below
    /// it, or broken.</summary>
    public class ImageEffectRenderTests
    {
        // the noise fixture never repeats, so a pixel equal to the original is one that leaked
        // (allowing for the odd coincidence)
        private static void AssertHidden(Bitmap actual, Func<int, int, Color> original, PixelRect area, int allowed = 0)
        {
            var leaked = 0;
            for (int y = area.Y; y < area.Bottom; y++)
            {
                for (int x = area.X; x < area.Right; x++)
                {
                    var p = Pixel(actual, x, y);
                    var c = original(x, y);
                    if (Math.Abs(p.R - c.R) + Math.Abs(p.G - c.G) + Math.Abs(p.B - c.B) < 12)
                        leaked++;
                }
            }

            Assert.True(leaked <= allowed, $"{leaked} original pixels show in {area}");
        }

        private static void AssertBlack(Bitmap actual, PixelRect area)
        {
            for (int y = area.Y; y < area.Bottom; y++)
                for (int x = area.X; x < area.Right; x++)
                    Assert.Equal(((byte)0, (byte)0, (byte)0, (byte)255), Pixel(actual, x, y));
        }

        // ---- same look as before -------------------------------------------------------------

        [AvaloniaFact]
        public void Obscures_LookExactlyLikeTheOldOverlay()
        {
            using var files = new EffectFixture();
            var img = files.Image(203, 151, Noise);
            var shapes = new[]
            {
                new GraphicImage.ObscuredShape(new Point(10, 10), new Point(60, 10), new Point(60, 50), new Point(10, 50), 8),
                new GraphicImage.ObscuredShape(new Point(70.3, 12.6), new Point(120.7, 12.6), new Point(120.7, 44.2), new Point(70.3, 44.2), 5.5),
                new GraphicImage.ObscuredShape(new Point(30, 70), new Point(80, 60), new Point(90, 110), new Point(40, 120), 13), // rotated
                new GraphicImage.ObscuredShape(new Point(130, 60), new Point(180, 60), new Point(180, 90), new Point(130, 90), 4, ObscureMode.Blur),
                new GraphicImage.ObscuredShape(new Point(110, 110), new Point(150, 100), new Point(155, 125), new Point(115, 135), 0, ObscureMode.Blur),
                new GraphicImage.ObscuredShape(new Point(160.5, 100.5), new Point(190, 100.5), new Point(190, 130), new Point(160.5, 130), 8, ObscureMode.Solid),
            };
            img.ObscuredShapes = shapes;

            var expected = Pixels(LegacyObscureOverlay.Render(img.ImageSource, shapes));
            var actual = Pixels(img.GetComposite());
            var original = Pixels(img.ImageSource);
            Assert.False(actual.SequenceEqual(original));

            // blending an antialiased edge once instead of twice can round differently
            var worst = 0;
            for (int i = 0; i < expected.Length; i++)
                worst = Math.Max(worst, Math.Abs(expected[i] - actual[i]));
            Assert.InRange(worst, 0, 2);
        }

        // ---- order ---------------------------------------------------------------------------

        [AvaloniaFact]
        public void EachEffect_WorksOnTheResultOfTheOnesBelow()
        {
            using var files = new EffectFixture();
            var img = files.Image(80, 40, (_, _) => Colors.White);
            var black = Obscure(0, 0, 40, 40);
            var blur = Obscure(20, 0, 40, 40, ObscureMode.Blur, 4);
            img.AddEffect(black);
            img.AddEffect(blur);

            // the blur sees the black edge at 40
            Assert.InRange(Pixel(img.GetComposite(), 40, 20).G, 60, 195);

            img.MoveEffect(blur.Id, 0);
            Assert.Equal(0, Pixel(img.GetComposite(), 39, 20).G);
            Assert.Equal(255, Pixel(img.GetComposite(), 40, 20).G);
        }

        [AvaloniaFact]
        public void DraggingTheSelectedEffect_GivesTheSameResultAsComposingFromScratch()
        {
            using var files = new EffectFixture();
            var img = files.Image(90, 70, Noise);
            var moving = Obscure(10, 10, 20, 20, ObscureMode.Mosaic, 5);
            img.AddEffect(Obscure(0, 0, 45, 45, ObscureMode.Blur, 3));
            img.AddEffect(moving);
            img.AddEffect(Obscure(30, 30, 40, 30, ObscureMode.Blur, 4));
            img.AddFill(new Point(80, 5), Colors.Red, 10, true);
            img.IsSelected = true;
            img.SelectedEffectId = moving.Id;

            for (int i = 0; i < 4; i++)
            {
                img.ReplaceEffect(((IQuadEffect)moving).WithQuad(((IQuadEffect)moving).Quad.Offset(i * 7, i * 3)));
                var fresh = new GraphicImage(img.BitmapFilePath, new Rect(0, 0, 90, 70), default);
                foreach (var e in img.Effects)
                    fresh.AddEffect(e);
                Assert.Equal(Pixels(fresh.GetComposite()), Pixels(img.GetComposite()));
            }

            // an edit further down makes the kept pixels stale
            img.ReplaceEffect((ObscureEffect)img.Effects[0] with { Mode = ObscureMode.Solid });
            AssertBlack(img.GetComposite(), new PixelRect(0, 0, 8, 8));
        }

        [AvaloniaFact]
        public void Composite_IsReused_UntilSomethingChanges()
        {
            using var files = new EffectFixture();
            var img = files.Image(40, 30, Noise);
            img.AddEffect(Obscure(5, 5, 10, 10));
            var first = img.GetComposite();
            img.Left = 5;
            img.Angle = 20;
            img.IsSelected = true;
            Assert.Same(first, img.GetComposite());
            img.Effects[0].SetVisible(img, false);
            Assert.Same(img.ImageSource, img.GetComposite());
        }

        // ---- privacy -------------------------------------------------------------------------

        [AvaloniaTheory]
        [InlineData(ObscureMode.Mosaic)]
        [InlineData(ObscureMode.Blur)]
        [InlineData(ObscureMode.Solid)]
        public void TranslucentImage_ShowsNothingThroughAnObscure(ObscureMode mode)
        {
            // a translucent picture with one opaque stripe: drawn over instead of replaced, the
            // stripe stayed visible through the obscure
            Color Stripe(int x, int y) => y is 20 or 21 ? Colors.Red : Color.FromArgb(40, 0, 0, 0);
            using var files = new EffectFixture();
            var img = files.Image(60, 40, Stripe);
            img.AddEffect(Obscure(10, 5, 40, 30, mode, 10));
            using var export = Export(img);
            for (int x = 12; x < 48; x++)
                Assert.NotEqual((0, 0, 255, 255), Pixel(export, x, 20));
            if (mode == ObscureMode.Blur)
                Assert.InRange(Pixel(export, 30, 20).R, 0, 90);
        }

        [AvaloniaFact]
        public void Blur_AtTheImageEdge_StaysOpaque()
        {
            using var files = new EffectFixture();
            var img = files.Image(60, 40, Noise);
            img.AddEffect(Obscure(-5, -5, 70, 50, ObscureMode.Blur, 8));
            foreach (var (x, y) in new[] { (0, 0), (59, 0), (0, 39), (59, 39), (30, 0), (0, 20) })
                Assert.Equal(255, Pixel(img.GetComposite(), x, y).A);
            AssertHidden(img.GetComposite(), Noise, new PixelRect(0, 0, 60, 40), allowed: 5);
        }

        [AvaloniaTheory]
        [InlineData(ObscureMode.Mosaic)]
        [InlineData(ObscureMode.Blur)]
        [InlineData(ObscureMode.Solid)]
        public void EnormousObscure_StillCoversTheImage(ObscureMode mode)
        {
            using var files = new EffectFixture();
            var img = files.Image(60, 40, Noise);
            img.AddEffect(Obscure(-2e7, -2e7, 4e7, 4e7, mode, 9));
            AssertHidden(img.GetComposite(), Noise, new PixelRect(0, 0, 60, 40), allowed: 5);
        }

        [AvaloniaTheory]
        [InlineData(1000.0)]
        [InlineData(1e300)]
        public void HugeStrength_StillObscures(double radius)
        {
            using var files = new EffectFixture();
            var img = files.Image(60, 40, Noise);
            img.AddEffect(Obscure(0, 0, 30, 40, ObscureMode.Mosaic, radius));
            img.AddEffect(Obscure(30, 0, 30, 40, ObscureMode.Blur, radius));
            AssertHidden(img.GetComposite(), Noise, new PixelRect(0, 0, 60, 40), allowed: 5);
        }

        [AvaloniaFact]
        public void ObscureThatThrows_IsPaintedBlack()
        {
            using var files = new EffectFixture();
            var img = files.Image(60, 40, Noise);
            img.AddEffect(Obscure(10, 10, 20, 15, (ObscureMode)99) with { P1 = new Point(30, 12), P2 = new Point(30, 27) }); // skewed
            AssertBlack(img.GetComposite(), new PixelRect(11, 12, 18, 12));
            Assert.Equal(Pixel(img.ImageSource, 5, 5), Pixel(img.GetComposite(), 5, 5));

            // with no usable position there is no telling what it was hiding
            img.ReplaceEffect(((ObscureEffect)img.Effects[0]) with { P0 = new Point(double.NaN, 0) });
            AssertBlack(img.GetComposite(), new PixelRect(0, 0, 60, 40));
        }

        [AvaloniaFact]
        public void ImageThatCannotBeComposed_IsBlackedOut_WhenItHasAnObscure()
        {
            using var files = new EffectFixture();
            var img = new GraphicImage(files.Write("image.png", 60, 40, Noise), new Rect(0, 0, 60, 40), new PixelRect(0, 0, 60, 40));
            img.AddEffect(Obscure(10, 10, 20, 15));
            img.ImageSource.Dispose(); // every read of the pixels now throws

            Assert.Null(img.GetComposite());
            using var export = Export(img);
            AssertBlack(export, new PixelRect(0, 0, 60, 40));
        }

        [AvaloniaFact]
        public void MissingFiles_LeaveTheObscuresIntact()
        {
            using var files = new EffectFixture();
            var img = new GraphicImage(files.Write("image.png", 60, 40, Noise), new Rect(0, 0, 60, 40), default,
                                       cursorFilePath: files.PathOf("broken.png"), cursorPosition: new PixelRect(0, 0, 5, 5), cursorVisible: true);
            File.WriteAllText(files.PathOf("broken.png"), "not an image");
            img.AddEffect(new FillEffect { Color = Colors.Red, MaskFile = files.PathOf("gone.png"), Region = new PixelRect(0, 0, 60, 40) });
            img.AddEffect(Obscure(10, 10, 20, 15));
            img.AddEffect(new FillEffect { Color = Colors.Red, MaskFile = files.PathOf("broken.png"), Region = new PixelRect(0, 0, 60, 40) });

            AssertBlack(img.GetComposite(), new PixelRect(10, 10, 20, 15));
            Assert.Equal(Pixel(img.ImageSource, 2, 2), Pixel(img.GetComposite(), 2, 2));
        }

        [AvaloniaFact]
        public void CropMode_DrawsTheEffectsToo()
        {
            using var files = new EffectFixture();
            var img = files.Image(60, 40, Noise);
            img.Crop = new PixelRect(5, 5, 20, 20);
            (img.Right, img.Bottom) = (20, 20);
            img.Normalize();
            img.AddEffect(Obscure(0, 0, 60, 40));
            var canvas = new DrawingCanvas { Tool = ToolType.None };
            canvas.GraphicsList.Add(img);
            img.Activate(canvas);
            Assert.True(img.Editing);

            using var bitmap = new RenderTargetBitmap(new PixelSize(60, 40), new Vector(96, 96));
            using (var ctx = bitmap.CreateDrawingContext())
            using (ctx.PushTransform(Matrix.CreateTranslation(5, 5)))
                img.Draw(ctx, new DpiScale(0.01, 0.01));
            for (int y = 0; y < 40; y += 3)
                for (int x = 0; x < 60; x += 3)
                {
                    // solid black at half strength outside the crop: no color from the image
                    var p = Pixel(bitmap, x, y);
                    Assert.True(p.R == 0 && p.G == 0, $"({x},{y}) is {p}");
                }
        }

        [AvaloniaFact]
        public void Export_IsWhatTheScreenShows()
        {
            using var files = new EffectFixture();
            var img = files.Image(60, 40, Noise);
            img.AddEffect(Obscure(10, 10, 20, 15, ObscureMode.Mosaic));
            using var export = Export(img);
            Assert.Equal(Pixels(img.GetComposite()), Pixels(export));
        }

        // ---- cursor --------------------------------------------------------------------------

        // like the capturer's: a piece of the desktop with a green arrow (a triangle) drawn on it
        private static Color CursorOnNoise(int x, int y) => x <= y ? Colors.Lime : Noise(x + 20, y + 10);

        private static GraphicImage ImageWithCursor(EffectFixture files, Func<int, int, Color> cursor) =>
            new GraphicImage(files.Write("image.png", 60, 40, Noise), new Rect(0, 0, 60, 40), default,
                             cursorFilePath: files.Write("cursor.png", 10, 10, cursor), cursorPosition: new PixelRect(20, 10, 10, 10), cursorVisible: true);

        [AvaloniaFact]
        public void OpaqueCursor_AboveAnObscure_BringsNothingBack()
        {
            using var files = new EffectFixture();
            var img = ImageWithCursor(files, CursorOnNoise);
            Assert.Equal((0, 255, 0, 255), Pixel(img.GetComposite(), 20, 15));

            img.AddEffect(Obscure(15, 5, 10, 20));
            img.MoveEffect("cursor", 1);
            AssertBlack(img.GetComposite(), new PixelRect(15, 5, 10, 20));
            Assert.Equal((0, 255, 0, 255), Pixel(img.GetComposite(), 26, 19)); // outside it the cursor shows
            Assert.Equal(Pixel(img.ImageSource, 29, 10), Pixel(img.GetComposite(), 29, 10));
        }

        [AvaloniaFact]
        public void OpaqueCursor_AboveAFill_KeepsTheFillAroundIt()
        {
            using var files = new EffectFixture();
            var img = ImageWithCursor(files, CursorOnNoise);
            img.CursorVisible = false;
            img.AddFill(new Point(5, 5), Colors.Red, 100, true);
            img.CursorVisible = true;
            img.MoveEffect("cursor", 1);
            Assert.Equal((0, 255, 0, 255), Pixel(img.GetComposite(), 20, 15));
            Assert.Equal((0, 0, 255, 255), Pixel(img.GetComposite(), 29, 10));
        }

        [AvaloniaFact]
        public void CursorWithTransparency_IsDrawnWhereItIs()
        {
            using var files = new EffectFixture();
            var img = ImageWithCursor(files, (x, y) => x <= y ? Colors.Lime : Colors.Transparent);
            img.AddEffect(Obscure(15, 5, 20, 20));
            AssertBlack(img.GetComposite(), new PixelRect(15, 5, 20, 20)); // below by default

            img.MoveEffect("cursor", 1);
            Assert.Equal((0, 255, 0, 255), Pixel(img.GetComposite(), 20, 15));
            AssertBlack(img.GetComposite(), new PixelRect(25, 10, 4, 4));
        }

        // ---- fills and obscures --------------------------------------------------------------

        // "text": dark 3 px strokes on white
        private static Color Strokes(int x, int y) => x is >= 20 and < 60 && y is >= 15 and < 35 && x % 8 < 3 ? Colors.Black : Colors.White;

        private static int Contrast(Bitmap bitmap, int y, int x0, int x1)
        {
            int min = 255, max = 0;
            for (int x = x0; x < x1; x++)
            {
                var v = Pixel(bitmap, x, y).R;
                min = Math.Min(min, v);
                max = Math.Max(max, v);
            }

            return max - min;
        }

        [AvaloniaTheory]
        [InlineData(ObscureMode.Mosaic, 90)]
        [InlineData(ObscureMode.Blur, 60)]
        [InlineData(ObscureMode.Solid, 2)]
        public void ObscureMovedUnderAFill_AlsoHidesTheTextTheFillWasMadeAround(ObscureMode mode, int limit)
        {
            using var files = new EffectFixture();
            var img = files.Image(80, 50, Strokes);
            Assert.NotNull(img.AddFill(new Point(2, 2), Colors.Red, 10, true));
            Assert.Equal(255, Contrast(img.GetComposite(), 25, 24, 56)); // the letters, sharp, in the fill

            var obscure = Obscure(15, 10, 50, 30, mode, 12);
            img.AddEffect(obscure);
            img.MoveEffect(obscure.Id, 0);
            Assert.InRange(Contrast(img.GetComposite(), 25, 24, 56), 0, limit);
        }

        [AvaloniaTheory]
        [InlineData(ObscureMode.Mosaic, 1)]
        [InlineData(ObscureMode.Mosaic, 13.7)]
        [InlineData(ObscureMode.Blur, 1)]
        [InlineData(ObscureMode.Blur, 13.7)]
        public void ObscuringAMask_IsLikeObscuringAGrayImage(ObscureMode mode, double radius)
        {
            // no pixel lies exactly between two cells of the mosaic, which could go either way
            const int w = 130, h = 97;
            var area = new PixelRect(0, 10, 120, 75); // the mask; the image is black around it
            foreach (var obscure in new[] { Obscure(20.3, 30.6, 60.2, 40.7, mode, radius), Obscure(-20, -15, 90, 70, mode, radius), Obscure(70, 50, 100, 100, mode, radius) })
            {
                var gray = new EffectSurface(new byte[w * h * 4], w, h);
                var mask = new byte[area.Width * area.Height];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        var inMask = x < area.Right && y >= area.Y && y < area.Bottom;
                        var v = inMask ? Noise(x, y).R : (byte)0;
                        gray.Pixels.AsSpan((y * w + x) * 4, 3).Fill(v);
                        gray.Pixels[(y * w + x) * 4 + 3] = 255;
                        if (inMask)
                            mask[(y - area.Y) * area.Width + x - area.X] = v;
                    }
                }

                obscure.Apply(gray);
                obscure.ApplyToMask(mask, new byte[mask.Length], area, gray);
                for (int i = 0; i < mask.Length; i++)
                {
                    var expected = gray.Pixels[((i / area.Width + area.Y) * w + i % area.Width + area.X) * 4];
                    Assert.InRange(mask[i], expected - 2, expected + 2);
                }
            }
        }

        [AvaloniaFact]
        public void FillMadeOverAHiddenObscure_IsProtected_OnceTheObscureShows()
        {
            using var files = new EffectFixture();
            var img = files.Image(80, 50, Strokes);
            img.AddEffect(Obscure(15, 10, 50, 30, ObscureMode.Blur, 12) with { Hidden = true });
            img.AddFill(new Point(2, 2), Colors.Red, 10, true);
            img.Effects[0].SetVisible(img, true);
            Assert.InRange(Contrast(img.GetComposite(), 25, 24, 56), 0, 60);
        }

        [AvaloniaFact]
        public void FillMadeOverAnObscure_IsLeftAsMade_UntilTheObscureMoves()
        {
            using var files = new EffectFixture();
            var img = files.Image(80, 50, Strokes);
            var obscure = Obscure(15, 10, 50, 30);
            img.AddEffect(obscure);
            img.AddFill(new Point(2, 2), Colors.Red, 10, true);

            // around the black box, which stays black right up to its edge
            AssertBlack(img.GetComposite(), new PixelRect(15, 10, 50, 30));
            Assert.Equal((0, 0, 255, 255), Pixel(img.GetComposite(), 14, 20));

            img.ReplaceEffect(((IQuadEffect)obscure).WithQuad(((IQuadEffect)obscure).Quad.Offset(1, 0)));
            Assert.NotEqual((0, 0, 0, 255), Pixel(img.GetComposite(), 40, 20)); // now averaged
            Assert.InRange(Contrast(img.GetComposite(), 25, 24, 56), 0, 2);
        }

        [AvaloniaFact]
        public void GrayscaleFile_CanBeComposed()
        {
            using var files = new EffectFixture();
            var path = files.PathOf("gray.png");
            new FillMask(new PixelRect(0, 0, 30, 20), Enumerable.Repeat((byte)200, 600).ToArray()).Save(path); // an 8-bit gray PNG
            var img = new GraphicImage(path, new Rect(0, 0, 30, 20), default);
            Assert.NotEqual(Avalonia.Platform.PixelFormats.Bgra8888, img.ImageSource.Format);
            img.AddEffect(Obscure(0, 0, 10, 20));
            AssertBlack(img.GetComposite(), new PixelRect(0, 0, 10, 20));
            Assert.Equal((200, 200, 200, 255), Pixel(img.GetComposite(), 20, 10));
        }
    }
}
