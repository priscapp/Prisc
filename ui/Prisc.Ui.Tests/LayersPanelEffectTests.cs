using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Prisc.Config;
using Prisc.Drawing;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;
using Prisc.UI.Controls;
using Xunit;

namespace Prisc.Ui.Tests
{
    /// <summary>The rows of an image's effects in the layers panel: their order, the selection they
    /// share with the canvas, their buttons, and where a drag can put them.</summary>
    [Collection(HeadlessApp.Collection)]
    public sealed class LayersPanelEffectTests : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
        private readonly DrawingCanvas _canvas;
        private readonly LayersPanel _panel = new LayersPanel();
        private readonly GraphicImage _image;

        public LayersPanelEffectTests()
        {
            SettingsRoot.Current ??= new SettingsRoot();
            _canvas = new DrawingCanvas();

            // no test here draws, so the files only have to exist
            string Touch(string name)
            {
                var path = Path.Combine(_dir.FullName, name);
                File.WriteAllBytes(path, []);
                return path;
            }

            static GraphicImage.ObscuredShape Shape(double x) =>
                new(new Point(x, 0), new Point(x + 10, 0), new Point(x + 10, 10), new Point(x, 10), 8);

            // on the canvas, bottom to top: rectangle, image (cursor, obscure 1, obscure 2), arrow
            _image = new GraphicImage(Touch("image.png"), new Rect(0, 0, 100, 100), default, cursorFilePath: Touch("cursor.png"), cursorVisible: true)
            {
                ObscuredShapes = [Shape(0), Shape(20)],
            };
            _canvas.GraphicsList.Add(new GraphicRectangle(Colors.Red, 2, new Rect(0, 0, 10, 10)));
            _canvas.GraphicsList.Add(_image);
            _canvas.GraphicsList.Add(new GraphicArrow(Colors.Red, 2, new Point(0, 0), new Point(10, 10)));
            _panel.Attach(_canvas);
        }

        public void Dispose()
        {
            _panel.Detach();
            _dir.Delete(true);
        }

        private Avalonia.Controls.Controls Rows
        {
            get
            {
                Dispatcher.UIThread.RunJobs();
                return _panel.FindControl<StackPanel>("rowsHost")!.Children;
            }
        }

        // rows by name, the selected ones marked, effects set in
        private string[] Names() => Rows.Select(r =>
        {
            var grid = (Grid)((Border)r).Child!;
            var name = grid.GetVisualDescendants().OfType<TextBlock>().First().Text;
            return (grid.Margin.Left > 0 ? "  " : "") + name + (r.Classes.Contains("selected") ? "*" : "");
        }).ToArray();

        private void ClickButton(int row, string tip)
        {
            var button = ((Grid)((Border)Rows[row]).Child!).Children.OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), tip));
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }

        private IRowReorderDragHost Host => _panel;

        [AvaloniaFact]
        public void Effects_AreListedUnderTheirImage_TopmostFirst()
        {
            Assert.Equal(new[] { "Arrow", "Image", "  Obscure", "  Obscure", "  Cursor", "Rectangle" }, Names());

            _canvas.MoveEffectToIndex(_image, _image.Effects[0].Id, 2);
            Assert.Equal(new[] { "Arrow", "Image", "  Cursor", "  Obscure", "  Obscure", "Rectangle" }, Names());
        }

        [AvaloniaFact]
        public void Selection_FollowsTheCanvas_AndMarksTheEffectRatherThanItsImage()
        {
            _canvas.SelectEffect(_image, _image.Effects[1].Id);
            Assert.Equal(new[] { "Arrow", "Image", "  Obscure", "  Obscure*", "  Cursor", "Rectangle" }, Names());
            _canvas.ClearEffectSelection();
            Assert.Equal(new[] { "Arrow", "Image*", "  Obscure", "  Obscure", "  Cursor", "Rectangle" }, Names());
            _canvas.UnselectAll();
            Assert.DoesNotContain(Names(), n => n.EndsWith('*'));
        }

        [AvaloniaFact]
        public void Buttons_HideAndDelete()
        {
            ClickButton(2, "Hide");
            Assert.True(_image.Effects[2].Hidden);
            ClickButton(2, "Show");
            Assert.False(_image.Effects[2].Hidden);

            _canvas.SelectEffect(_image, _image.Effects[2].Id);
            ClickButton(2, "Delete");
            Assert.Equal(2, _image.Effects.Count);
            Assert.Equal(3, _canvas.Count);

            // the cursor's eye is the cursor toggle, and deleting it is switching it off: its row
            // stays, so that the eye can bring it back
            _canvas.SelectEffect(_image, _image.Effects[0].Id);
            ClickButton(3, "Delete");
            Assert.False(_image.CursorVisible);
            Assert.Equal("  Cursor", Names()[3]);
            ClickButton(3, "Show");
            Assert.True(_image.CursorVisible);
        }

        [AvaloniaFact]
        public void Delete_OfAnUnselectedRow_KeepsTheSelection()
        {
            _canvas.SelectEffect(_image, _image.Effects[1].Id);
            ClickButton(0, "Delete");
            Assert.Equal(new[] { "Image", "  Obscure", "  Obscure*", "  Cursor", "Rectangle" }, Names());
            ClickButton(1, "Delete");
            Assert.Equal(new[] { "Image", "  Obscure*", "  Cursor", "Rectangle" }, Names());

            // the image goes, not its selected effect
            ClickButton(0, "Delete");
            Assert.Equal(new[] { "Rectangle" }, Names());
        }

        [AvaloniaFact]
        public void Drag_ReordersAnEffectWithinItsImage()
        {
            Assert.Equal(6, Rows.Count);
            Assert.Equal((2, 4), Host.SlotGroup(3));

            var cursor = _image.Effects[0];
            var top = _image.Effects[2];
            Host.Drop(4, 2); // the bottom effect to the top
            Assert.Equal(cursor, _image.Effects[2]);
            Assert.Equal(top, _image.Effects[1]);
            Assert.Equal(6, Rows.Count);
            Host.Drop(2, 5); // and back
            Assert.Equal(cursor, _image.Effects[0]);
            Assert.Equal(top, _image.Effects[2]);
        }

        [AvaloniaFact]
        public void Drag_KeepsAnImageAndItsEffectsTogether()
        {
            Assert.Equal(6, Rows.Count);
            Assert.Equal((0, 5), Host.SlotGroup(0));

            // slots inside the image's block go to the nearer end of it
            Assert.Equal(new[] { 0, 1, 1, 1, 5, 5, 6 }, Enumerable.Range(0, 7).Select(slot => Host.SnapSlot(0, slot)));
            Assert.Equal(3, Host.SnapSlot(2, 3));

            Host.Drop(0, 5); // the arrow to below the image
            Assert.Equal(new[] { "Image", "  Obscure", "  Obscure", "  Cursor", "Arrow", "Rectangle" }, Names());
            Host.Drop(0, 6); // the image to the bottom
            Assert.Equal(new[] { "Arrow", "Rectangle", "Image", "  Obscure", "  Obscure", "  Cursor" }, Names());
            Host.Drop(2, 4); // onto itself
            Assert.Same(_image, _canvas.GraphicsList.GetGraphicList(false)[0]);
        }

        [AvaloniaFact]
        public void EveryEffectKind_HasAnIcon()
        {
            var icons = new ResourceInclude((Uri)null) { Source = new Uri("avares://Prisc.Ui/Assets/VectorIcons.axaml") }.Loaded;
            Assert.All(ImageEffectKinds.All, kind => Assert.True(icons.TryGetResource(kind.IconKey, null, out _), kind.IconKey));
        }
    }
}
