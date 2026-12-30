using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Prisc.Config;
using Prisc.Drawing.Graphics;
using Prisc.Drawing.Tools;
using Xunit;

namespace Prisc.Drawing.Tests
{
    /// <summary>
    /// The tool lock (<see cref="DrawingCanvas.IsToolLocked"/>): where it starts, how it is toggled
    /// and dropped, and what every kind of tool does under it. Gestures go through the canvas's own
    /// pointer handlers, so the double-click and text-edit gates are under test too.
    /// </summary>
    public class ToolLockTests : IDisposable
    {
        private readonly SettingsRoot _previous = SettingsRoot.Current;
        private readonly IPointer _pointer = new Pointer(1, PointerType.Mouse, true);

        public ToolLockTests() => SettingsRoot.Current = new SettingsRoot();

        public void Dispose() => SettingsRoot.Current = _previous;

        private static void SaveLock(ToolType tool, bool locked = true)
            => SettingsRoot.Current.Editor.GetToolSettings(tool).Locked = locked;

        private static DrawingCanvas Hosted(ToolType tool, bool locked)
        {
            var canvas = new DrawingCanvas();
            new Window { Width = 800, Height = 600, Content = canvas }.Show();
            canvas.Tool = tool;
            if (locked)
                canvas.ToggleToolLock();
            Assert.Equal(locked, canvas.IsToolLocked);
            return canvas;
        }

        private static Point ToRoot(DrawingCanvas canvas, Point p) => canvas.TranslatePoint(p, TopLevel.GetTopLevel(canvas)) ?? p;

        private void Press(DrawingCanvas canvas, Point p, int clickCount = 1, MouseButton button = MouseButton.Left)
        {
            var props = button == MouseButton.Right
                ? new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed)
                : new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
            var source = canvas.Children[0];
            source.RaiseEvent(new PointerPressedEventArgs(source, _pointer, TopLevel.GetTopLevel(canvas), ToRoot(canvas, p), 0, props, KeyModifiers.None, clickCount));
        }

        private void Move(DrawingCanvas canvas, Point p, bool down = true)
        {
            var props = new PointerPointProperties(down ? RawInputModifiers.LeftMouseButton : RawInputModifiers.None, PointerUpdateKind.Other);
            var source = canvas.Children[0];
            source.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, source, _pointer, TopLevel.GetTopLevel(canvas), ToRoot(canvas, p), 0, props, KeyModifiers.None));
        }

        private void Release(DrawingCanvas canvas, Point p)
        {
            var props = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
            var source = canvas.Children[0];
            source.RaiseEvent(new PointerReleasedEventArgs(source, _pointer, TopLevel.GetTopLevel(canvas), ToRoot(canvas, p), 0, props, KeyModifiers.None, MouseButton.Left));
        }

        private void Drag(DrawingCanvas canvas, Point from, Point to, int clickCount = 1)
        {
            Press(canvas, from, clickCount);
            Move(canvas, to);
            Release(canvas, to);
        }

        private void Click(DrawingCanvas canvas, Point p, int clickCount = 1)
        {
            Press(canvas, p, clickCount);
            Release(canvas, p);
        }

        private static void Type(DrawingCanvas canvas, string text)
        {
            var box = canvas.Children.OfType<TextBox>().Single();
            box.Focus(); // the tool posts this, and posted calls have not run here
            box.Text = text;
        }

        // ====================================================================
        // The state machine
        // ====================================================================

        [AvaloniaFact]
        public void Every_tool_starts_unlocked_by_default()
        {
            var canvas = new DrawingCanvas();
            foreach (var tool in Enum.GetValues<ToolType>())
            {
                canvas.Tool = tool;
                Assert.False(canvas.IsToolLocked, $"{tool} starts locked");
            }
        }

        [AvaloniaFact]
        public void Toggling_goes_back_and_forth_and_is_not_saved()
        {
            var canvas = new DrawingCanvas { Tool = ToolType.Arrow };
            var changes = new List<string>();
            SettingsRoot.Current.Editor.GetToolSettings(ToolType.Arrow).PropertyChanged += (_, e) => changes.Add(e.PropertyName);

            for (int i = 0; i < 3; i++)
            {
                canvas.ToggleToolLock();
                Assert.True(canvas.IsToolLocked);
                canvas.ToggleToolLock();
                Assert.False(canvas.IsToolLocked);
            }

            Assert.Empty(changes);
            Assert.False(SettingsRoot.Current.Editor.GetToolSettings(ToolType.Arrow).Locked);
        }

        [AvaloniaTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_toggle_is_dropped_with_the_tool_and_the_saved_state_comes_back(bool saved)
        {
            SaveLock(ToolType.Arrow, saved);
            var canvas = new DrawingCanvas { Tool = ToolType.Arrow };
            Assert.Equal(saved, canvas.IsToolLocked);

            canvas.ToggleToolLock();
            canvas.Tool = ToolType.Line;
            Assert.False(canvas.IsToolLocked);

            canvas.Tool = ToolType.Arrow;
            Assert.Equal(saved, canvas.IsToolLocked);
        }

        [AvaloniaTheory]
        [InlineData(ToolType.None)]
        [InlineData(ToolType.Pointer)]
        [InlineData(ToolType.Eraser)]
        public void Selection_pan_and_eraser_never_lock(ToolType tool)
        {
            SaveLock(tool);
            var canvas = new DrawingCanvas { Tool = tool };
            Assert.False(DrawingCanvas.CanLockTool(tool));
            Assert.False(canvas.IsToolLocked);
            canvas.ToggleToolLock();
            Assert.False(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void The_overlay_ignores_the_lock()
        {
            SaveLock(ToolType.Arrow);
            var canvas = new DrawingCanvas { IsOverlayMode = true, Tool = ToolType.Arrow };
            Assert.False(canvas.IsToolLocked);
            canvas.ToggleToolLock();
            Assert.False(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void Changing_the_saved_state_updates_the_active_tool()
        {
            var canvas = new DrawingCanvas { Tool = ToolType.Arrow };
            SaveLock(ToolType.Arrow);
            canvas.SyncSavedToolLock();
            Assert.True(canvas.IsToolLocked);

            SaveLock(ToolType.Arrow, false);
            canvas.SyncSavedToolLock();
            Assert.False(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void An_unrelated_settings_change_keeps_a_toggled_lock()
        {
            var canvas = new DrawingCanvas { Tool = ToolType.Arrow };
            canvas.ToggleToolLock();
            SaveLock(ToolType.Line);
            canvas.SyncSavedToolLock();
            Assert.True(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void A_style_saved_for_the_window_does_not_hide_the_saved_lock()
        {
            var session = new SavedToolSettings();
            SaveLock(ToolType.Arrow);
            var canvas = new DrawingCanvas { ToolSettingsResolver = _ => session, Tool = ToolType.Arrow };
            Assert.True(canvas.IsToolLocked);
        }

        [AvaloniaTheory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void A_detour_comes_back_with_the_toggled_lock(bool saved, bool expected)
        {
            SaveLock(ToolType.Arrow, saved);
            var canvas = new DrawingCanvas { Tool = ToolType.Arrow };
            canvas.ToggleToolLock();

            var state = canvas.CaptureToolState();
            canvas.Tool = ToolType.None;
            Assert.False(canvas.IsToolLocked);
            canvas.RestoreToolState(state);

            Assert.Equal(ToolType.Arrow, canvas.Tool);
            Assert.Equal(expected, canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void A_setting_changed_during_a_detour_wins()
        {
            var canvas = new DrawingCanvas { Tool = ToolType.Arrow };
            var state = canvas.CaptureToolState();
            canvas.Tool = ToolType.None;
            SaveLock(ToolType.Arrow);
            canvas.RestoreToolState(state);
            Assert.True(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void A_detour_in_the_middle_of_a_locked_path_leaves_it_unselected()
        {
            var canvas = Hosted(ToolType.Pen, locked: true);
            Click(canvas, new Point(100, 100));
            Click(canvas, new Point(200, 100));

            var state = canvas.CaptureToolState();
            canvas.Tool = ToolType.None;
            canvas.RestoreToolState(state);

            Assert.True(canvas.IsToolLocked);
            Assert.Equal(0, canvas.SelectedCount);

            // the property bar is back on the pen: a new color is for the next path
            var first = Assert.IsType<GraphicPath>(Assert.Single(canvas.GraphicsList));
            var firstColor = first.ObjectColor;
            canvas.ObjectColor = Colors.Blue;
            Assert.NotEqual(Colors.Blue, firstColor);
            Assert.Equal(firstColor, first.ObjectColor);

            Click(canvas, new Point(100, 300));
            Click(canvas, new Point(200, 300));
            canvas.HandleToolKey(Key.Enter);
            Assert.Equal(2, canvas.Count);
            Assert.Equal(Colors.Blue, canvas.GraphicsList[1].ObjectColor);
        }

        [AvaloniaTheory]
        [InlineData(true, ToolType.Pointer)]
        [InlineData(false, ToolType.None)]
        public void A_path_cut_short_otherwise_stays_selected(bool locked, ToolType next)
        {
            var canvas = Hosted(ToolType.Pen, locked);
            Click(canvas, new Point(100, 100));
            Click(canvas, new Point(200, 100));
            canvas.Tool = next;
            Assert.True(Assert.Single(canvas.GraphicsList).IsSelected);
        }

        // ====================================================================
        // Gestures
        // ====================================================================

        [AvaloniaTheory]
        [InlineData(ToolType.Rectangle)]
        [InlineData(ToolType.FilledRectangle)]
        [InlineData(ToolType.Ellipse)]
        [InlineData(ToolType.Line)]
        [InlineData(ToolType.Arrow)]
        [InlineData(ToolType.Measure)]
        [InlineData(ToolType.Brush)]
        [InlineData(ToolType.Highlighter)]
        public void A_locked_tool_draws_again_and_selects_nothing(ToolType tool)
        {
            var canvas = Hosted(tool, locked: true);

            Drag(canvas, new Point(100, 100), new Point(160, 140));
            Assert.Equal(tool, canvas.Tool);
            Assert.True(canvas.IsToolLocked);
            Assert.Equal(0, canvas.SelectedCount);

            // on top of the first one, and quick enough to arrive as a double-click
            Drag(canvas, new Point(160, 140), new Point(220, 180), clickCount: 2);
            Assert.Equal(tool, canvas.Tool);
            Assert.Equal(2, canvas.Count);
            Assert.Equal(0, canvas.SelectedCount);
        }

        [AvaloniaTheory]
        [InlineData(ToolType.Rectangle)]
        [InlineData(ToolType.Arrow)]
        [InlineData(ToolType.Brush)]
        [InlineData(ToolType.Text)]
        public void An_unlocked_tool_still_goes_back_to_the_pointer(ToolType tool)
        {
            var canvas = Hosted(tool, locked: false);
            Drag(canvas, new Point(100, 100), new Point(160, 140));
            Assert.Equal(ToolType.Pointer, canvas.Tool);
            Assert.True(Assert.Single(canvas.GraphicsList).IsSelected);
        }

        [AvaloniaFact]
        public void Locked_obscure_stays_active()
        {
            var dir = Directory.CreateTempSubdirectory("prisc-lock-");
            try
            {
                var imagePath = Path.Combine(dir.FullName, "img.png");
                new WriteableBitmap(new PixelSize(300, 300), new Vector(96, 96)).Save(imagePath, PngBitmapEncoderOptions.Default);

                var canvas = Hosted(ToolType.Pixelate, locked: true);
                var image = new GraphicImage(imagePath, new Size(300, 300));
                canvas.GraphicsList.Add(image);

                Drag(canvas, new Point(10, 10), new Point(60, 60));
                Drag(canvas, new Point(60, 60), new Point(120, 120), clickCount: 2);

                Assert.Equal(ToolType.Pixelate, canvas.Tool);
                Assert.Equal(0, canvas.SelectedCount);
                Assert.Same(image, Assert.Single(canvas.GraphicsList)); // both marquees gone
                Assert.False(image.Editing); // the second press did not open the crop
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        }

        [AvaloniaTheory]
        [InlineData(ToolType.Text)]
        [InlineData(ToolType.StickyNote)]
        [InlineData(ToolType.Count)]
        public void A_press_that_ends_a_text_edit_only_commits_it(ToolType tool)
        {
            var canvas = Hosted(tool, locked: true);
            Click(canvas, new Point(100, 100));
            Assert.True(canvas.IsTextEditing);
            Type(canvas, "7");

            Click(canvas, new Point(300, 300), clickCount: 2);
            Assert.False(canvas.IsTextEditing);
            Assert.Equal(tool, canvas.Tool);
            Assert.Equal("7", Assert.IsAssignableFrom<GraphicText>(Assert.Single(canvas.GraphicsList)).Body);
            Assert.Equal(0, canvas.SelectedCount);

            Click(canvas, new Point(300, 300));
            Assert.True(canvas.IsTextEditing);
            Assert.Equal(2, canvas.Count);
        }

        [AvaloniaFact]
        public void Toggling_the_lock_commits_an_open_text_edit()
        {
            var canvas = Hosted(ToolType.Text, locked: true);
            Click(canvas, new Point(100, 100));
            Type(canvas, "note");
            canvas.ToggleToolLock();

            Assert.False(canvas.IsTextEditing);
            Assert.False(canvas.IsToolLocked);
            Assert.Equal(ToolType.Text, canvas.Tool);
            Assert.Equal(0, canvas.SelectedCount);
        }

        // ====================================================================
        // Leaving a locked tool
        // ====================================================================

        [AvaloniaFact]
        public void Escape_returns_to_the_pointer()
        {
            var canvas = Hosted(ToolType.Arrow, locked: true);
            canvas.CancelCurrentOperation();
            Assert.Equal(ToolType.Pointer, canvas.Tool);
            Assert.False(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void A_right_press_returns_to_the_pointer()
        {
            var canvas = Hosted(ToolType.Arrow, locked: true);
            Press(canvas, new Point(400, 400), button: MouseButton.Right);
            Assert.Equal(ToolType.Pointer, canvas.Tool);
            Assert.False(canvas.IsToolLocked);
        }

        [AvaloniaTheory]
        [InlineData(true)]
        [InlineData(false)]
        public void Losing_the_pointer_mid_gesture_keeps_only_a_locked_tool(bool locked)
        {
            var canvas = Hosted(ToolType.Arrow, locked);
            Press(canvas, new Point(100, 100));
            Move(canvas, new Point(150, 150));
            _pointer.Capture(null);

            Assert.Equal(locked ? ToolType.Arrow : ToolType.Pointer, canvas.Tool);
            Assert.Equal(locked, canvas.IsToolLocked);
            Assert.Empty(canvas.GraphicsList);
        }

        // ====================================================================
        // The pen
        // ====================================================================

        private GraphicPath DrawOpenPath(DrawingCanvas canvas, params Point[] points)
        {
            foreach (var p in points)
                Click(canvas, p);
            Assert.True(canvas.HandleToolKey(Key.Enter));
            return Assert.IsType<GraphicPath>(canvas.GraphicsList[canvas.Count - 1]);
        }

        [AvaloniaFact]
        public void Locked_pen_stays_after_enter_and_after_closing()
        {
            var canvas = Hosted(ToolType.Pen, locked: true);
            var open = DrawOpenPath(canvas, new Point(100, 100), new Point(200, 100));
            Assert.Equal(2, open.AnchorCount);
            Assert.Equal(ToolType.Pen, canvas.Tool);
            Assert.Equal(0, canvas.SelectedCount);

            foreach (var p in new[] { new Point(100, 300), new Point(200, 300), new Point(200, 400), new Point(100, 300) })
                Click(canvas, p);
            Assert.Equal(2, canvas.Count);
            Assert.True(((GraphicPath)canvas.GraphicsList[1]).Closed);
            Assert.Equal(ToolType.Pen, canvas.Tool);
            Assert.Equal(0, canvas.SelectedCount);

            // the rest of a double-click on the closing anchor starts nothing
            Click(canvas, new Point(100, 300), clickCount: 2);
            Assert.Equal(2, canvas.Count);
        }

        [AvaloniaFact]
        public void Double_click_finishes_a_locked_pens_path_and_the_third_press_starts_nothing()
        {
            var canvas = Hosted(ToolType.Pen, locked: true);
            Click(canvas, new Point(100, 100));
            Click(canvas, new Point(200, 100));
            Click(canvas, new Point(200, 100), clickCount: 2);

            var path = Assert.IsType<GraphicPath>(Assert.Single(canvas.GraphicsList));
            Assert.Equal(2, path.AnchorCount);
            Assert.Equal(ToolType.Pen, canvas.Tool);
            Assert.Equal(0, canvas.SelectedCount);

            Click(canvas, new Point(200, 100), clickCount: 3);
            Assert.Single(canvas.GraphicsList);

            Click(canvas, new Point(300, 300));
            Assert.Equal(2, canvas.Count);
        }

        [AvaloniaFact]
        public void Locked_pen_leaves_existing_anchors_and_strokes_alone()
        {
            var canvas = Hosted(ToolType.Pen, locked: true);
            var first = DrawOpenPath(canvas, new Point(100, 100), new Point(300, 100));
            first.IsSelected = true;
            var before = first.Anchors.ToArray();

            Move(canvas, new Point(200, 100), down: false);
            Assert.Null(first.GhostPoint);

            // on the end anchor of a selected path, then on its stroke
            Drag(canvas, new Point(300, 100), new Point(300, 200));
            canvas.HandleToolKey(Key.Enter);
            Click(canvas, new Point(200, 100));
            Click(canvas, new Point(200, 250));
            canvas.HandleToolKey(Key.Enter);

            Assert.Equal(before, first.Anchors.ToArray());
            Assert.Equal(2, canvas.Count); // the lone anchor of the first try was dropped
        }

        [AvaloniaFact]
        public void Unlocked_pen_still_edits_and_returns_to_the_pointer()
        {
            var canvas = Hosted(ToolType.Pen, locked: false);
            var path = DrawOpenPath(canvas, new Point(100, 100), new Point(300, 100));
            Assert.Equal(ToolType.Pointer, canvas.Tool);
            Assert.True(path.IsSelected);

            canvas.Tool = ToolType.Pen;
            Drag(canvas, new Point(300, 100), new Point(300, 200));
            Assert.Single(canvas.GraphicsList);
            Assert.Equal(new Point(300, 200), path.Anchors[1].P);
        }
    }
}
