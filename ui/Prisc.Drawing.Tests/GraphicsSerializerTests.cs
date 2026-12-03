using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Prisc.Drawing.Graphics;
using Xunit;

namespace Prisc.Drawing.Tests
{
    /// <summary>
    /// Round-trips every concrete <see cref="GraphicBase"/> subclass through
    /// <see cref="GraphicsSerializer"/> (the same code path used by undo snapshots, the session
    /// file and the clipboard) and asserts that the persisted state survives and the transient
    /// state resets.
    /// </summary>
    public class GraphicsSerializerTests
    {
        private static T RoundTrip<T>(T graphic) where T : GraphicBase
        {
            var bytes = GraphicsSerializer.SerializeToUtf8Bytes(new GraphicBase[] { graphic });
            var restored = GraphicsSerializer.DeserializeFromUtf8Bytes(bytes);
            var single = Assert.Single(restored);
            return Assert.IsType<T>(single);
        }

        private static void AssertBaseState(GraphicBase expected, GraphicBase actual)
        {
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.ObjectColor, actual.ObjectColor);
            Assert.Equal(expected.LineWidth, actual.LineWidth);
            Assert.Equal(expected.DropShadowEffect, actual.DropShadowEffect);
            Assert.False(actual.IsSelected); // transient — always resets
        }

        private static void AssertRectangleState(GraphicRectangle expected, GraphicRectangle actual)
        {
            AssertBaseState(expected, actual);
            Assert.Equal(expected.Left, actual.Left);
            Assert.Equal(expected.Top, actual.Top);
            Assert.Equal(expected.Right, actual.Right);
            Assert.Equal(expected.Bottom, actual.Bottom);
            Assert.Equal(expected.Angle, actual.Angle);
            Assert.Equal(expected.CenterOfRotation, actual.CenterOfRotation);
        }

        [AvaloniaFact]
        public void Rectangle_RoundTrips()
        {
            var g = new GraphicRectangle(Color.FromArgb(255, 10, 20, 30), 3.5, new Rect(10.25, 20.5, 100, 50), 30);
            g.IsSelected = true;

            var r = RoundTrip(g);
            AssertRectangleState(g, r);
        }

        [AvaloniaFact]
        public void FilledRectangle_RoundTrips()
        {
            var g = new GraphicFilledRectangle(Colors.Coral, new Rect(5, 6, 70, 80), 12.5);
            var r = RoundTrip(g);
            AssertRectangleState(g, r);
        }

        [AvaloniaFact]
        public void Ellipse_RoundTrips()
        {
            var g = new GraphicEllipse(Colors.Teal, 4, new Rect(1, 2, 30, 40), -22.5);
            var r = RoundTrip(g);
            AssertRectangleState(g, r);
        }

        [AvaloniaFact]
        public void Line_RoundTrips()
        {
            var g = new GraphicLine(Colors.Crimson, 2, new Point(1.5, 2.5), new Point(99.75, -10));
            var r = RoundTrip(g);
            AssertBaseState(g, r);
            Assert.Equal(g.LineStart, r.LineStart);
            Assert.Equal(g.LineEnd, r.LineEnd);
        }

        [AvaloniaFact]
        public void Arrow_RoundTrips()
        {
            var g = new GraphicArrow(Colors.Lime, 6, new Point(0, 0), new Point(50, 25));
            var r = RoundTrip(g);
            AssertBaseState(g, r);
            Assert.Equal(g.LineStart, r.LineStart);
            Assert.Equal(g.LineEnd, r.LineEnd);
            Assert.Equal(0, r.CurveOffset); // a new arrow is straight
        }

        [AvaloniaFact]
        public void CurvedArrow_RoundTrips()
        {
            var g = new GraphicArrow(Colors.Lime, 6, new Point(0, 0), new Point(50, 25)) { CurveOffset = -13.25 };
            var r = RoundTrip(g);
            AssertBaseState(g, r);
            Assert.Equal(g.LineStart, r.LineStart);
            Assert.Equal(g.LineEnd, r.LineEnd);
            Assert.Equal(-13.25, r.CurveOffset);
        }

        [AvaloniaFact]
        public void Measure_RoundTrips()
        {
            // the endpoints are the whole persisted state — the ticks and the length/angle label are
            // derived at render time, so nothing extra may appear in the payload
            var g = new GraphicMeasure(Colors.Orange, 3, new Point(-4.25, 8), new Point(120, 60.5));
            var r = RoundTrip(g);
            AssertBaseState(g, r);
            Assert.Equal(g.LineStart, r.LineStart);
            Assert.Equal(g.LineEnd, r.LineEnd);
        }

        [AvaloniaFact]
        public void Text_RoundTrips_AndEditingIsTransient()
        {
            var g = new GraphicText(Colors.Khaki, 2, new Point(40, 50), 4, "Hello\r\nWorld")
            {
                FontName = "Arial",
                FontSize = 18,
                FontStyle = FontStyle.Italic,
                FontWeight = FontWeight.Bold,
                FontStretch = FontStretch.Condensed,
                Editing = true,
            };

            var r = RoundTrip(g);
            AssertRectangleState(g, r);
            Assert.Equal(g.Body, r.Body);
            Assert.Equal(g.FontName, r.FontName);
            Assert.Equal(g.FontSize, r.FontSize);
            Assert.Equal(g.FontStyle, r.FontStyle);
            Assert.Equal(g.FontWeight, r.FontWeight);
            Assert.Equal(g.FontStretch, r.FontStretch);
            Assert.False(r.Editing); // transient — always resets
        }

        [AvaloniaFact]
        public void StickyNote_RoundTrips()
        {
            var g = new GraphicStickyNote(Colors.Pink, new Point(50, 60), 1.5, 3, "Arial", "Ship it") { Editing = true };
            var r = RoundTrip(g);
            AssertRectangleState(g, r);
            Assert.Equal(g.Body, r.Body);
            Assert.Equal(1.5, r.Scale);
            Assert.Equal(3, r.LiftStyle);
            Assert.Equal("Arial", r.FontName);
            Assert.False(r.Editing);
        }

        [AvaloniaFact]
        public void Count_RoundTrips()
        {
            var g = new GraphicCount(Colors.Red, 2, new Point(10, 10), "7") { ArrowOffset = new Point(60, -25) };
            var r = RoundTrip(g);
            AssertRectangleState(g, r);
            Assert.Equal("7", r.Body);
            Assert.Equal(new Point(60, -25), r.ArrowOffset);
        }

        [AvaloniaFact]
        public void Path_RoundTrips_AnchorsAndClosed()
        {
            var g = new GraphicPath(Colors.Navy, 3, new Point(0, 0));
            g.AppendAnchor(new PathAnchor(new Point(50, 10), new Point(-12.5, -3), new Point(12.5, 3), true));
            g.AppendAnchor(PathAnchor.Corner(new Point(80, 60)));
            g.Closed = true;
            g.DashStyle = LineDashStyle.Dashed;
            g.IsSelected = true;
            g.SetActiveAnchor(2);
            g.PreviewPoint = new Point(1, 1);

            var r = RoundTrip(g);
            AssertBaseState(g, r);
            Assert.Equal(g.Anchors, r.Anchors);
            Assert.True(r.Closed);
            Assert.Equal(LineDashStyle.Dashed, r.DashStyle);

            // the editing chrome is transient
            Assert.Equal(-1, r.ActiveAnchor);
            Assert.Null(r.PreviewPoint);
        }

        [AvaloniaFact]
        public void Brush_RoundTrips_OriginAndSamples()
        {
            var g = new GraphicBrush(Colors.Navy, 3, new Point(40, 30));
            g.AddSample(new Point(50, 30), 16, 0.5);
            g.AddSample(new Point(60, 35.5), 33, 0.5);
            g.AddSample(new Point(70, 41), 50, 0.5);
            g.EndStroke();
            g.IsSelected = true;

            var r = RoundTrip(g);
            AssertBaseState(g, r);
            Assert.Equal(new Point(40, 30), r.Origin);
            Assert.Equal(g.Samples, r.Samples);
            Assert.Equal(new GraphicBrush.Sample(new Point(20, 5.5), 33), r.Samples[2]);

            // the collecting list is transient
            var buildingField = typeof(GraphicBrush).GetField("_building", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.Null(buildingField.GetValue(r));
        }

        [AvaloniaFact]
        public void Highlighter_RoundTrips_AsHighlighter()
        {
            var g = new GraphicHighlighter(Color.FromArgb(235, 248, 255, 20), 20, new Point(40, 30), 1234567);
            g.AddSample(new Point(50, 30), 16, 0.5);
            g.AddSample(new Point(60, 35.5), 33, 0.5);
            g.EndStroke();

            var r = RoundTrip(g);
            AssertBaseState(g, r);
            Assert.IsType<GraphicHighlighter>(r);
            Assert.Equal(new Point(40, 30), r.Origin);
            Assert.Equal(g.Samples, r.Samples);
            Assert.False(r.DropShadowEffect);
            Assert.Equal(1234567, r.TipSeed);
        }

        [AvaloniaFact]
        public void Image_RoundTrips()
        {
            var g = new GraphicImage(
                @"C:\sessions\abc\desktop.png",
                new Rect(10, 20, 300, 200),
                new PixelRect(5, 6, 290, 190),
                angle: 15,
                flipX: -1,
                flipY: 1,
                cursorFilePath: @"C:\sessions\abc\cursor.png",
                cursorPosition: new PixelRect(40, 50, 32, 32),
                cursorVisible: true);

            g.ObscuredShapes = new[]
            {
                new GraphicImage.ObscuredShape(new Point(1, 2), new Point(3, 4), new Point(5, 6), new Point(7, 8), 12),
                new GraphicImage.ObscuredShape(new Point(9, 9), new Point(10, 10), new Point(11, 11), new Point(12, 12), 0,
                                               ObscureMode.Blur),
                new GraphicImage.ObscuredShape(new Point(13, 13), new Point(14, 14), new Point(15, 15), new Point(16, 16), 4,
                                               ObscureMode.Solid),
            };

            var r = RoundTrip(g);
            AssertRectangleState(g, r);
            Assert.Equal(g.BitmapFilePath, r.BitmapFilePath);
            Assert.Equal(g.CursorFilePath, r.CursorFilePath);
            Assert.Equal(g.CursorPosition, r.CursorPosition);
            Assert.Equal(g.CursorVisible, r.CursorVisible);
            Assert.Equal(g.Crop, r.Crop);
            Assert.Equal(g.FlipX, r.FlipX);
            Assert.Equal(g.FlipY, r.FlipY);
            Assert.Equal(g.OriginalSize, r.OriginalSize);
            Assert.Equal(g.ObscuredShapes, r.ObscuredShapes);
            Assert.False(r.Editing); // crop-editing state is transient
        }

        [AvaloniaFact]
        public void PolymorphicArray_RoundTrips_AsClipboardDoes()
        {
            var graphics = new GraphicBase[]
            {
                new GraphicRectangle(Colors.Red, 2, new Rect(0, 0, 10, 10)),
                new GraphicEllipse(Colors.Green, 3, new Rect(5, 5, 20, 20)),
                new GraphicLine(Colors.Blue, 1, new Point(0, 0), new Point(9, 9)),
                new GraphicArrow(Colors.Black, 4, new Point(1, 1), new Point(8, 2)),
                new GraphicMeasure(Colors.Orange, 3, new Point(2, 3), new Point(40, 12)),
                new GraphicImage(@"C:\img.png", new Size(64, 64)),
            };

            var bytes = GraphicsSerializer.SerializeToUtf8Bytes(graphics);
            var restored = GraphicsSerializer.DeserializeFromUtf8Bytes(bytes);

            Assert.Equal(graphics.Length, restored.Length);
            for (int i = 0; i < graphics.Length; i++)
            {
                Assert.IsType(graphics[i].GetType(), restored[i]);
                Assert.Equal(graphics[i].Id, restored[i].Id);
            }

            // the payload is plain UTF-8 JSON with a $type discriminator per graphic
            var json = Encoding.UTF8.GetString(bytes);
            Assert.Contains("\"$type\":\"GraphicRectangle\"", json);
            Assert.Contains("\"$type\":\"GraphicImage\"", json);
        }

        [AvaloniaFact]
        public void EveryConcreteGraphicType_IsCoveredByARoundTripTest()
        {
            // guards against a new graphic type being added without a serialization test;
            // these are exactly the types the serializer registers as $type-discriminated.
            var concrete = typeof(GraphicBase).Assembly
                                              .GetTypes()
                                              .Where(t => t.IsPublic && !t.IsAbstract && typeof(GraphicBase).IsAssignableFrom(t))
                                              .Select(t => t.Name)
                                              .OrderBy(n => n, StringComparer.Ordinal)
                                              .ToArray();

            Assert.Equal(new[]
            {
                "GraphicArrow", "GraphicBrush", "GraphicCount", "GraphicEllipse", "GraphicFilledRectangle",
                "GraphicHighlighter", "GraphicImage", "GraphicLine", "GraphicMeasure", "GraphicPath", "GraphicRectangle",
                "GraphicStickyNote", "GraphicText",
            }, concrete);
        }
    }
}
