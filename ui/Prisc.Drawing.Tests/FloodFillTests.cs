using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;
using SkiaSharp;
using Xunit;
using static Prisc.Drawing.Tests.EffectFixture;

namespace Prisc.Drawing.Tests
{
    public class FloodFillTests
    {
        private readonly ITestOutputHelper _output;

        public FloodFillTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static byte[] Raster(int w, int h, Func<int, int, Color> color)
        {
            var pixels = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                var c = color(i % w, i / w);
                (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = (c.B, c.G, c.R, c.A);
            }

            return pixels;
        }

        private static FillMask Fill(int w, int h, Func<int, int, Color> color, int x, int y, double tolerance = 0, bool contiguous = true,
                                     PixelRect? bounds = null) =>
            FloodFill.Compute(Raster(w, h, color), w, h, bounds ?? new PixelRect(0, 0, w, h), x, y, tolerance, contiguous);

        private static Color Gray(int v) => Color.FromRgb((byte)v, (byte)v, (byte)v);

        // ---- what is covered -----------------------------------------------------------------

        [Fact]
        public void Contiguous_StopsAtALine_AndGlobalDoesNot()
        {
            static Color Split(int x, int y) => x == 10 ? Colors.Black : Colors.White;
            var one = Fill(20, 10, Split, 2, 2);
            Assert.Equal(new PixelRect(0, 0, 10, 10), one.Region);
            Assert.Equal(255, one[9, 5]);
            Assert.Equal(0, one[10, 5]); // the line itself
            Assert.Equal(0, one[11, 5]); // and the same color beyond it

            var all = Fill(20, 10, Split, 2, 2, contiguous: false);
            Assert.Equal((255, 0, 255), (all[9, 5], all[10, 5], all[11, 5]));
        }

        [Fact]
        public void Contiguous_DoesNotLeakThroughADiagonalLine()
        {
            var mask = Fill(20, 20, (x, y) => x == y ? Colors.Black : Colors.White, 15, 2);
            for (int y = 0; y < 20; y++)
                for (int x = 0; x <= y; x++)
                    Assert.Equal(0, mask[x, y]);
        }

        [Fact]
        public void Contiguous_FollowsAMaze()
        {
            // a serpentine corridor: walls on every other row with a gap at alternating ends
            static Color Maze(int x, int y) => y % 2 == 1 && x != (y % 4 == 1 ? 30 : 0) ? Colors.Black : Colors.White;
            var mask = Fill(31, 31, Maze, 0, 0);
            Assert.Equal(255, mask[0, 30]);
            Assert.Equal(255, mask[30, 30]);
            Assert.Equal(0, mask[15, 15]);
        }

        [Fact]
        public void Tolerance_IsTheLargestChannelDifference_InPercent()
        {
            // flat steps far wider than a soft edge can reach
            static Color Steps(int x, int y) => (x / 10) switch { 0 => Gray(100), 1 => Gray(151), 2 => Gray(100), _ => Color.FromRgb(100, 152, 100) };
            var mask = Fill(40, 5, Steps, 0, 0, tolerance: 20); // 20% of 255 is 51
            Assert.Equal(255, mask[15, 2]);
            Assert.Equal(255, mask[25, 2]);
            Assert.Equal(0, mask[35, 2]);
            Assert.Equal(0, Fill(40, 5, Steps, 0, 0, tolerance: 19)[15, 2]);
        }

        [Fact]
        public void Bounds_LimitTheFill()
        {
            var mask = Fill(20, 20, (_, _) => Colors.White, 6, 6, bounds: new PixelRect(5, 4, 10, 8));
            Assert.Equal(new PixelRect(5, 4, 10, 8), mask.Region);
            Assert.Null(Fill(20, 20, (_, _) => Colors.White, 2, 6, bounds: new PixelRect(5, 4, 10, 8)));
        }

        [Fact]
        public void SoftEdge_CountsForItsShareOfTheColor()
        {
            // white to black through two mixed columns
            var mask = Fill(20, 5, (x, y) => Gray(x < 8 ? 255 : x == 8 ? 191 : x == 9 ? 64 : 0), 0, 0);
            Assert.Equal(new[] { 255, 191, 64, 0 }, new[] { mask[7, 2], mask[8, 2], mask[9, 2], mask[10, 2] }.Select(v => (int)v));
        }

        [Fact]
        public void ThinColoredBorder_IsNotTakenForASoftEdge()
        {
            foreach (var border in new[] { Colors.Red, Colors.Blue, Colors.Lime, Colors.Orange })
            {
                var mask = Fill(20, 5, (x, y) => x < 8 ? Colors.White : x == 8 ? border : Colors.Black, 0, 0);
                Assert.Equal(0, mask[8, 2]);
            }
        }

        // ---- on an image ---------------------------------------------------------------------

        // antialiased (or subpixel) black text on white, drawn by Skia
        internal static string WriteText(EffectFixture files, SKFontEdging edging, int w = 260, int h = 60)
        {
            using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using (var surface = SKSurface.Create(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes,
                                                  new SKSurfaceProperties(SKPixelGeometry.RgbHorizontal)))
            using (var font = new SKFont(SKTypeface.Default, 24) { Edging = edging, Subpixel = true })
            using (var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true })
            {
                surface.Canvas.Clear(SKColors.White);
                surface.Canvas.DrawText("Fill around ages", 10, 40, SKTextAlign.Left, font, paint);
            }

            var path = files.PathOf("text.png");
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, data.ToArray());
            return path;
        }

        // This machine's own font and text rendering, so what it covers differs by platform: ClearType
        // on Windows, no subpixel text at all on macOS. SubpixelText_LeavesNoHalo is the same
        // everywhere.
        [AvaloniaTheory]
        [InlineData(SKFontEdging.Antialias)]
        [InlineData(SKFontEdging.SubpixelAntialias)]
        public void FillAroundText_LeavesNoHalo(SKFontEdging edging)
        {
            using var files = new EffectFixture();
            var img = new GraphicImage(WriteText(files, edging), new Rect(0, 0, 260, 60), default);
            var text = Pixels(img.ImageSource);
            img.AddFill(new Point(3, 3), Color.FromRgb(0, 0, 160), 10, false); // global, to reach inside the letters
            var filled = Pixels(img.GetComposite());

            var (light, black) = CountLightAndBlack(filled);
            // the text renderer is this machine's, so say what it drew
            Assert.True(light == 0, $"{light} light pixels left:\n" + string.Join("\n", Enumerable.Range(0, filled.Length / 4)
                .Where(i => filled[i * 4 + 1] > 90 && filled[i * 4 + 2] > 90)
                .Take(12)
                .Select(i => $"{i % 260},{i / 260}: " + string.Join(" ", Enumerable.Range(i - 2, 5).Select(n => Rgb(text, n))) + $" became {Rgb(filled, i)}")));
            Assert.InRange(black, 200, 5000); // and the text is still there
        }

        private static string Rgb(byte[] pixels, int i) => $"{pixels[i * 4 + 2]}/{pixels[i * 4 + 1]}/{pixels[i * 4]}";

        // with a dark blue fill and black text everything is the fill, the text, or something in
        // between, so nothing light may be left
        private static (int Light, int Black) CountLightAndBlack(byte[] filled)
        {
            int light = 0, black = 0;
            for (int i = 0; i < filled.Length; i += 4)
            {
                if (filled[i + 1] > 90 && filled[i + 2] > 90) light++;
                if (filled[i] < 40 && filled[i + 1] < 40 && filled[i + 2] < 40) black++;
            }

            return (light, black);
        }

        /// <summary>Black text on white as a subpixel renderer draws it: three times as wide, blurred
        /// along the row with <paramref name="filter"/>, and each third taken for a channel. Drawn
        /// from the outlines of the app's own font, so it is the same on every platform.</summary>
        private static byte[] SubpixelText(int w, int h, float size, int[] filter, double contrast, bool bgr)
        {
            using var wide = new SKBitmap(new SKImageInfo(w * 3, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(wide))
            using (var typeface = SKTypeface.FromFile(Path.Combine(AppContext.BaseDirectory, "Inter-Regular.ttf")))
            using (var font = new SKFont(typeface, size))
            using (var outlines = font.GetTextPath("Fill around ages", new SKPoint(10, 40)))
            using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
            {
                canvas.Clear(SKColors.Black);
                canvas.Scale(3, 1);
                canvas.DrawPath(outlines, paint);
            }

            var ink = wide.Bytes;
            var pixels = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                int x = i % w, row = i / w * w * 3;
                for (int sub = 0; sub < 3; sub++)
                {
                    double sum = 0;
                    for (int k = -2; k <= 2; k++)
                        sum += filter[k + 2] * ink[(row + Math.Clamp(x * 3 + sub + k, 0, w * 3 - 1)) * 4];
                    var share = Math.Pow(sum / filter.Sum() / 255, contrast);
                    pixels[i * 4 + (bgr ? sub : 2 - sub)] = (byte)Math.Round(255 * (1 - share));
                }

                pixels[i * 4 + 3] = 255;
            }

            return pixels;
        }

        [Theory]
        [InlineData(24, true, 0.6, false, 0)]
        [InlineData(24, true, 0.6, true, 0)]
        [InlineData(24, false, 0.35, false, 0)] // a strong contrast boost
        [InlineData(15, false, 1, false, 0)]
        [InlineData(15, false, 0.6, true, 0)]
        // small strokes run into each other, and a few pixels cannot be told from the text
        [InlineData(12, false, 1, false, 2)]
        [InlineData(12, false, 0.6, false, 10)]
        public void SubpixelText_LeavesNoHalo(float size, bool soft, double contrast, bool bgr, int mostLight)
        {
            const int w = 260, h = 60;
            var pixels = SubpixelText(w, h, size, soft ? new[] { 1, 2, 3, 2, 1 } : new[] { 0, 1, 1, 1, 0 }, contrast, bgr);
            var blackBefore = CountLightAndBlack(pixels).Black;

            var mask = FloodFill.Compute(pixels, w, h, new PixelRect(0, 0, w, h), 3, 3, 10, false);
            for (int i = 0; i < w * h; i++)
            {
                var kept = 1 - mask[i % w, i / w] / 255.0;
                pixels[i * 4] = (byte)(pixels[i * 4] * kept + 160 * (1 - kept));
                pixels[i * 4 + 1] = (byte)(pixels[i * 4 + 1] * kept);
                pixels[i * 4 + 2] = (byte)(pixels[i * 4 + 2] * kept);
            }

            var (light, black) = CountLightAndBlack(pixels);
            Assert.InRange(light, 0, mostLight);
            // the text is about as heavy as it was; the few extra pixels are for small text, which has
            // only some twenty that are fully black
            Assert.InRange(black, blackBefore * 0.85 - 6, blackBefore * 1.15 + 6);
        }

        [Fact]
        public void ClearTypeStroke_ThatIsNowhereBlack_LeavesNoFringe()
        {
            // as Windows drew a thin stroke of black text on white
            var row = new[] { Color.FromRgb(255, 255, 199), Color.FromRgb(135, 0, 0), Color.FromRgb(0, 0, 135), Color.FromRgb(199, 255, 255) };
            var mask = Fill(24, 9, (x, _) => x is >= 10 and < 14 ? row[x - 10] : Colors.White, 2, 2, tolerance: 10, contiguous: false);
            Assert.Equal((255, 255), (mask[10, 4], mask[13, 4]));
            Assert.Equal((0, 0), (mask[11, 4], mask[12, 4])); // the stroke itself
        }

        [Fact]
        public void ThinGrayBorder_NearBlackText_IsLeftAlone()
        {
            // a field's border four pixels from the text in it
            var mask = Fill(30, 9, (x, y) => x == 10 ? Gray(150) : x >= 15 ? Colors.Black : Colors.White, 2, 2, tolerance: 10, contiguous: false);
            Assert.Equal(0, mask[10, 4]);
            Assert.Equal((255, 255), (mask[9, 4], mask[11, 4]));
        }

        [AvaloniaFact]
        public void Fill_MatchesWhatTheUserSees_NotTheOriginal()
        {
            using var files = new EffectFixture();
            var img = files.Image(60, 40, (_, _) => Colors.White);
            img.AddEffect(Obscure(10, 10, 20, 15));
            var fill = img.AddFill(new Point(15, 15), Colors.Red, 0, true);
            Assert.Equal(new PixelRect(10, 10, 20, 15), fill.Region);
            Assert.Equal(Colors.Black, fill.Matched);
            Assert.Equal((0, 0, 255, 255), Pixel(img.GetComposite(), 20, 20));
            Assert.Same(fill, img.Effects[^1]);
        }

        [AvaloniaFact]
        public void Fill_StaysInsideTheCrop_AndMissesOutsideTheImage()
        {
            using var files = new EffectFixture();
            var img = new GraphicImage(files.Write("image.png", 60, 40, (_, _) => Colors.White), new Rect(100, 100, 40, 20), new PixelRect(10, 5, 20, 10));
            Assert.Null(img.AddFill(new Point(99, 105), Colors.Red, 10, true));
            Assert.Empty(Directory.GetFiles(files.Folder, "fill-*"));
            Assert.Equal(new PixelRect(10, 5, 20, 10), img.AddFill(new Point(140, 120), Colors.Red, 10, true).Region); // the very corner
        }

        [AvaloniaFact]
        public void Mask_IsFrozen_WhateverHappensBelow()
        {
            using var files = new EffectFixture();
            var img = files.Image(60, 40, (x, _) => x < 30 ? Colors.White : Colors.Black);
            var fill = img.AddFill(new Point(5, 5), Color.FromArgb(128, 255, 0, 0), 10, true);
            var file = File.ReadAllBytes(fill.MaskFile);

            var below = Obscure(0, 0, 60, 40);
            img.AddEffect(below);
            img.MoveEffect(below.Id, 0);
            Assert.Equal(new PixelRect(0, 0, 30, 40), ((FillEffect)img.Effects[1]).Region);
            Assert.Equal(file, File.ReadAllBytes(fill.MaskFile));
            img.RemoveEffect(below.Id);

            Assert.Equal((127, 127, 255, 255), Pixel(img.GetComposite(), 5, 5)); // half red over white
            img.ReplaceEffect(fill with { Color = Colors.Lime });
            Assert.Equal((0, 255, 0, 255), Pixel(img.GetComposite(), 5, 5));
            Assert.Equal((0, 0, 0, 255), Pixel(img.GetComposite(), 35, 5));
        }

        [AvaloniaFact]
        public void Fill_IsHitOnItsFilledPixelsOnly_AndOutlinedOnItsOuterEdge()
        {
            using var files = new EffectFixture();
            // white with a black block in it, and a separate white area behind a wall
            var img = files.Image(80, 60, (x, y) => x == 60 || x is >= 20 and < 40 && y is >= 20 and < 40 ? Colors.Black : Colors.White);
            var fill = img.AddFill(new Point(5, 5), Colors.Red, 10, true);
            Assert.Same(fill, img.HitTestEffect(new Point(5, 50)));
            Assert.Null(img.HitTestEffect(new Point(30, 30)));
            Assert.Null(img.HitTestEffect(new Point(70, 30)));

            var loop = Assert.Single(((IRegionEffect)fill).GetOutline(img));
            Assert.Equal(new[] { new Point(0, 0), new Point(60, 0), new Point(60, 60), new Point(0, 60) }, loop);
        }

        [Fact]
        public void Outline_FollowsConcaveShapes_AndFallsBackToABoxWhenTooIntricate()
        {
            // an L of 10 px bars, touching a separate block only at a corner
            var l = Fill(40, 40, (x, y) => (x < 10 && y < 30) || (y is >= 20 and < 30 && x < 30) || (x >= 30 && y >= 30) ? Colors.White : Colors.Black,
                         0, 0, contiguous: false);
            Assert.Equal(new[]
            {
                new[] { new Point(0, 0), new Point(10, 0), new Point(10, 20), new Point(30, 20), new Point(30, 30), new Point(0, 30) },
                new[] { new Point(30, 30), new Point(40, 30), new Point(40, 40), new Point(30, 40) },
            }, l.Outline);

            var comb = new FillMask(new PixelRect(3, 4, 9000, 20),
                                    Enumerable.Range(0, 9000 * 20).Select(i => (byte)(i < 9000 || i % 9000 % 2 == 0 ? 255 : 0)).ToArray());
            Assert.Equal(new[] { new Point(3, 4), new Point(9003, 4), new Point(9003, 24), new Point(3, 24) }, Assert.Single(comb.Outline));
        }

        // ---- the mask file -------------------------------------------------------------------

        [AvaloniaFact]
        public void MaskFile_RoundTripsExactly_AndIsSmall()
        {
            using var files = new EffectFixture();
            var coverage = Enumerable.Range(0, 256 * 40).Select(i => (byte)i).ToArray();
            var region = new PixelRect(7, 9, 256, 40);
            var path = files.PathOf("mask.png");
            new FillMask(region, coverage).Save(path);
            Assert.Equal(coverage, FillMask.Load(path, region).CopyCoverage(region));
            Assert.Null(FillMask.Load(path, new PixelRect(7, 9, 40, 256))); // not the mask it claims to be
            Assert.False(File.Exists(path + ".tmp"));
        }

        [AvaloniaFact]
        public void UnwritableFolder_AddsNoEffect()
        {
            using var files = new EffectFixture();
            var img = files.Image(20, 20, (_, _) => Colors.White);
            Assert.NotNull(img.ImageSource); // decoded before its folder disappears
            Directory.Delete(files.Folder, true);
            Assert.ThrowsAny<IOException>(() => img.AddFill(new Point(5, 5), Colors.Red, 10, true));
            Assert.Empty(img.Effects);
            Directory.CreateDirectory(files.Folder); // for Dispose
        }

        [AvaloniaFact]
        public void Fill_SurvivesUndo_Restore_AndPasteIntoAnotherSession()
        {
            using var files = new EffectFixture();
            var source = Directory.CreateDirectory(files.PathOf("a")).FullName;
            var target = Directory.CreateDirectory(files.PathOf("b")).FullName;

            var canvas = new DrawingCanvas { Tool = ToolType.None };
            var img = files.Image(200, 150, (x, _) => x < 100 ? Colors.White : Colors.Black, @"a/image.png");
            canvas.GraphicsList.Add(img);
            canvas.AddCommandToHistory(false);
            img.AddFill(new Point(5, 5), Colors.Red, 10, true);
            canvas.AddCommandToHistory(false);
            var filled = Pixels(img.GetComposite());

            canvas.Undo();
            Assert.Same(img.ImageSource, img.GetComposite());
            canvas.Redo();
            Assert.Equal(filled, Pixels(img.GetComposite()));

            // the history carries a path, not the mask
            Assert.InRange(canvas.SerializeHistory().ToJsonString().Length, 0, 8000);

            // from disk
            var reopened = new DrawingCanvas { Tool = ToolType.None };
            reopened.RestoreState(UndoManager.SerializeDocument(canvas));
            Assert.Equal(filled, Pixels(((GraphicImage)reopened.GraphicsList[0]).GetComposite()));

            // pasted, then the session it came from is deleted
            var clipboard = GraphicsSerializer.SerializeToUtf8Bytes(new GraphicBase[] { img });
            var pasted = (GraphicImage)GraphicsSerializer.DeserializeFromUtf8Bytes(clipboard)[0];
            pasted.CopyFilesInto(target, path =>
            {
                var copy = Path.Combine(target, Guid.NewGuid() + ".png");
                File.Copy(path, copy);
                return copy;
            });
            Directory.Delete(source, true);
            Assert.Equal(filled, Pixels(pasted.GetComposite()));
            Assert.StartsWith(target, ((FillEffect)pasted.Effects[0]).MaskFile);
        }

        [AvaloniaFact]
        public void Paste_WithAMissingMask_StillWorks()
        {
            using var files = new EffectFixture();
            var img = files.Image(20, 20, (_, _) => Colors.White);
            img.AddEffect(new FillEffect { Color = Colors.Red, MaskFile = files.PathOf("gone.png"), Region = new PixelRect(0, 0, 5, 5) });
            img.CopyFilesInto(@"Z:\elsewhere", p => p);
            Assert.Equal(files.PathOf("gone.png"), ((FillEffect)img.Effects[0]).MaskFile);
        }

        // ---- speed ---------------------------------------------------------------------------

        [AvaloniaFact]
        public void FourKImage_IsFilledAndComposedPromptly()
        {
            using var files = new EffectFixture();
            // a page of text-like detail on a flat background
            var img = files.Image(3840, 2160, (x, y) => y % 40 is > 8 and < 28 && x % 14 < 9 ? Gray(x * 7 % 160) : Gray(250));
            _ = img.GetComposite();
            img.AddFill(new Point(1, 1), Colors.Red, 10, true); // warm-up

            void Time(string what, Action action)
            {
                var watch = Stopwatch.StartNew();
                action();
                _output.WriteLine($"{what}: {watch.ElapsedMilliseconds} ms");
                Assert.True(watch.ElapsedMilliseconds < 2000, what); // loose: the machine may be busy
            }

            Time("fill", () => img.AddFill(new Point(1, 1), Colors.Blue, 10, true));
            Time("compose with 2 fills", () => img.GetComposite());
            Time("outline", () => ((IRegionEffect)img.Effects[1]).GetOutline(img));

            foreach (var mode in Enum.GetValues<ObscureMode>())
            {
                var obscure = Obscure(500, 400, 1200, 800, mode, 12);
                img.AddEffect(obscure);
                img.IsSelected = true;
                img.SelectedEffectId = obscure.Id;
                _ = img.GetComposite();
                img.ReplaceEffect(obscure with { BlurRadius = 13 });
                _ = img.GetComposite();
                Time("drag " + mode, () =>
                {
                    img.ReplaceEffect(((IQuadEffect)obscure).WithQuad(((IQuadEffect)obscure).Quad.Offset(5, 5)));
                    _ = img.GetComposite();
                });
                img.RemoveEffect(obscure.Id);
            }

            Time("blur the whole image", () =>
            {
                img.AddEffect(Obscure(0, 0, 3840, 2160, ObscureMode.Blur, 12));
                _ = img.GetComposite();
            });
        }
    }
}
