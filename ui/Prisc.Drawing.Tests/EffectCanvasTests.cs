using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Prisc.Config;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;
using Xunit;
using static Prisc.Drawing.Tests.EffectFixture;

namespace Prisc.Drawing.Tests
{
    /// <summary>
    /// Working with image effects on the canvas: picking them with a double-click, dragging them and
    /// their handles, the keys, the property bar, and the tools that make them. Pointer input is
    /// raised as routed events on a shown window, so the canvas's own handlers are under test.
    /// </summary>
    public class EffectCanvasTests
    {
        private const int W = 200, H = 150;

        private sealed class Scene : IDisposable
        {
            public readonly EffectFixture Files = new EffectFixture();
            public readonly DrawingCanvas Canvas = new DrawingCanvas();
            public readonly GraphicImage Image;
            private readonly Pointer _pointer = new Pointer(1, PointerType.Mouse, true);
            private readonly SavedToolSettings _settings = new SavedToolSettings();
            private readonly Window _window;

            public Scene(Func<int, int, Color> color = null, Action<GraphicImage> setup = null, bool cursor = false)
            {
                Canvas.ToolSettingsResolver = _ => _settings;
                Image = new GraphicImage(Files.Write("image.png", W, H, color ?? ((_, _) => Colors.White)), new Rect(100, 100, W, H), default,
                                         0, 1, 1, cursor ? Files.Write("cursor.png", 16, 16, (_, _) => Colors.Blue) : null,
                                         cursor ? new PixelRect(150, 100, 16, 16) : default, cursor);
                setup?.Invoke(Image);
                Canvas.GraphicsList.Add(Image);
                Canvas.AddCommandToHistory(false);
                _window = new Window { Width = 800, Height = 600, Content = Canvas };
                _window.Show();
            }

            public SavedToolSettings Settings => _settings;

            public Interactive Surface => Canvas.Children[0];

            private Point ToRoot(Point p) => Canvas.TranslatePoint(p, _window) ?? p;

            public void Press(Point p, int clicks = 1, KeyModifiers modifiers = KeyModifiers.None, MouseButton button = MouseButton.Left)
            {
                var props = button == MouseButton.Right
                    ? new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed)
                    : new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
                Surface.RaiseEvent(new PointerPressedEventArgs(Surface, _pointer, _window, ToRoot(p), 0, props, modifiers, clicks));
            }

            public void Move(Point p, KeyModifiers modifiers = KeyModifiers.None, bool pressed = true)
            {
                var props = new PointerPointProperties(pressed ? RawInputModifiers.LeftMouseButton : RawInputModifiers.None, PointerUpdateKind.Other);
                Surface.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, Surface, _pointer, _window, ToRoot(p), 0, props, modifiers));
            }

            public void Release(Point p, KeyModifiers modifiers = KeyModifiers.None)
            {
                var props = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
                Surface.RaiseEvent(new PointerReleasedEventArgs(Surface, _pointer, _window, ToRoot(p), 0, props, modifiers, MouseButton.Left));
            }

            public void Click(Point p, KeyModifiers modifiers = KeyModifiers.None)
            {
                Press(p, 1, modifiers);
                Release(p, modifiers);
            }

            public void DoubleClick(Point p)
            {
                Click(p);
                Press(p, 2);
                Release(p);
            }

            public void Drag(Point from, Point to, KeyModifiers modifiers = KeyModifiers.None)
            {
                Press(from, 1, modifiers);
                Move(from + (to - from) / 2, modifiers);
                Move(to, modifiers);
                Release(to, modifiers);
            }

            /// <summary>A canvas point from one in image pixels.</summary>
            public Point At(double x, double y) => Image.ImageToCanvas(new Point(x, y));

            public ObscureEffect AddObscure(double x, double y, double width, double height)
            {
                var effect = Obscure(x, y, width, height);
                Image.AddEffect(effect);
                Canvas.AddCommandToHistory(false);
                return effect;
            }

            /// <summary>What the window shows, and where a canvas point is in it.</summary>
            public (Bitmap Frame, Point At) Render(Point p)
            {
                Dispatcher.UIThread.RunJobs();
                return (_window.CaptureRenderedFrame(), ToRoot(p));
            }

            public int Steps(Action action)
            {
                int steps = 0;
                void Hook(UndoManager _, SortedSet<string> changes) => steps += changes.Count > 0 ? 1 : 0;
                UndoManager.DiagnosticCommitBuilt += Hook;
                try
                {
                    action();
                }
                finally
                {
                    UndoManager.DiagnosticCommitBuilt -= Hook;
                }

                return steps;
            }

            public void Dispose()
            {
                _window.Close();
                Files.Dispose();
            }
        }

        private static void AssertClose(Point expected, Point actual, double tolerance = 0.01) =>
            Assert.True(Math.Abs(expected.X - actual.X) < tolerance && Math.Abs(expected.Y - actual.Y) < tolerance,
                        $"expected {expected}, got {actual}");

        // ====================================================================
        // Picking
        // ====================================================================

        [AvaloniaFact]
        public void DoubleClick_SelectsTheTopmostEffect_AndTheImageStaysSelected()
        {
            using var s = new Scene();
            var below = s.AddObscure(20, 20, 60, 60);
            var above = s.AddObscure(50, 50, 60, 60);
            var raised = 0;
            s.Canvas.EffectSelectionChanged += (_, _) => raised++;

            s.DoubleClick(s.At(60, 60));
            Assert.Equal(above.Id, s.Canvas.SelectedEffect?.Id);
            Assert.Same(s.Image, Assert.Single(s.Canvas.GraphicsList.SelectedItems));
            Assert.False(s.Image.ShowsHandles);
            Assert.Equal(1, raised);

            s.DoubleClick(s.At(25, 25));
            Assert.Equal(below.Id, s.Canvas.SelectedEffect?.Id);
        }

        [AvaloniaFact]
        public void DoubleClick_OnBareImage_DoesNothing()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);

            var steps = s.Steps(() => s.DoubleClick(s.At(150, 120)));
            Assert.Equal(0, steps);
            Assert.False(s.Image.Editing);
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.True(s.Image.IsSelected);
        }

        [AvaloniaFact]
        public void DoubleClick_StillFinishesACrop_AndTheCropCommandStillStartsOne()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            Assert.NotNull(s.Canvas.SelectedEffect);

            ((ICommand)s.Canvas.CommandCropImage).Execute(null);
            Assert.True(s.Image.Editing);
            Assert.Null(s.Canvas.SelectedEffect);

            s.DoubleClick(s.At(30, 30));
            Assert.False(s.Image.Editing);
            Assert.Null(s.Canvas.SelectedEffect);
        }

        [AvaloniaFact]
        public void DoubleClick_WithADrawingTool_LeavesTheImageAlone()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);
            s.Canvas.Tool = ToolType.Rectangle;
            s.Press(s.At(30, 30), clicks: 2);
            s.Release(s.At(30, 30));
            Assert.False(s.Image.Editing);
            Assert.Null(s.Canvas.SelectedEffect);
        }

        [AvaloniaFact]
        public void DoubleClick_PicksAFillByItsPixels_AndNotAHiddenEffect()
        {
            // a white image with a black square in the middle
            using var s = new Scene((x, y) => x is >= 80 and < 120 && y is >= 50 and < 90 ? Colors.Black : Colors.White);
            var fill = s.Image.AddFill(s.At(5, 5), Colors.Red, 10, true);

            s.DoubleClick(s.At(100, 70));
            Assert.Null(s.Canvas.SelectedEffect); // inside its bounds, but not filled
            s.DoubleClick(s.At(20, 20));
            Assert.Equal(fill.Id, s.Canvas.SelectedEffect?.Id);

            s.Canvas.SetEffectVisible(s.Image, fill.Id, false);
            Assert.Null(s.Canvas.SelectedEffect);
            s.DoubleClick(s.At(20, 20));
            Assert.Null(s.Canvas.SelectedEffect);
        }

        [AvaloniaFact]
        public void DoubleClick_OnALockedImage_SelectsNoEffect()
        {
            using var s = new Scene();
            var effect = s.AddObscure(20, 20, 40, 40);
            s.Canvas.ToggleLocked(s.Image);
            s.DoubleClick(s.At(30, 30));
            Assert.Null(s.Canvas.SelectedEffect);

            // the panel can still select it, but it does not move
            s.Canvas.SelectEffect(s.Image, effect.Id);
            s.Canvas.Nudge(5, 5);
            Assert.Same(effect, s.Image.Effects[0]);
            Assert.Equal(0, EffectChrome.HitTestHandle(s.Image, s.At(20, 20), s.Canvas.CanvasUiElementScale));
        }

        [AvaloniaFact]
        public void AnythingButASoleImageSelection_EndsTheEffectSelection()
        {
            using var s = new Scene();
            var effect = s.AddObscure(20, 20, 40, 40);
            var other = new GraphicRectangle(Colors.Red, 2, new Rect(400, 100, 50, 50));
            s.Canvas.GraphicsList.Add(other);

            void Select()
            {
                s.Canvas.SelectEffect(s.Image, effect.Id);
                Assert.NotNull(s.Canvas.SelectedEffect);
            }

            Select();
            s.Canvas.SelectAll();
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.Null(s.Image.SelectedEffect);

            Select();
            Assert.False(other.IsSelected);
            s.Canvas.UnselectAll();
            Assert.Null(s.Image.SelectedEffect);

            Select();
            s.Canvas.SetPanelSelection(s.Image, additive: false);
            Assert.True(s.Image.IsSelected);
            Assert.Null(s.Canvas.SelectedEffect);

            Select();
            s.Canvas.SetPanelSelection(s.Image, additive: true); // from the effect to its image, not to nothing
            Assert.True(s.Image.IsSelected);
            Assert.Null(s.Canvas.SelectedEffect);

            Select();
            s.Canvas.Undo();
            Assert.Null(s.Canvas.SelectedEffect);
        }

        [AvaloniaFact]
        public void RightClick_KeepsTheEffectOnlyWhenOnIt()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            s.Press(s.At(35, 35), button: MouseButton.Right);
            Assert.NotNull(s.Canvas.SelectedEffect);
            s.Press(s.At(150, 100), button: MouseButton.Right);
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.True(s.Image.IsSelected);
        }

        // ====================================================================
        // Moving and resizing
        // ====================================================================

        public static IEnumerable<object[]> Transforms() =>
            from angle in new[] { 0.0, 35, -120 }
            from flipX in new[] { 1, -1 }
            from flipY in new[] { 1, -1 }
            from cropped in new[] { false, true }
            select new object[] { angle, flipX, flipY, cropped };

        private static Action<GraphicImage> Transform(double angle, int flipX, int flipY, bool cropped) => img =>
        {
            if (cropped)
            {
                img.Crop = new PixelRect(20, 15, 150, 120);
                img.Right = img.Left + 220; // and stretched
                img.Bottom = img.Top + 100;
            }

            (img.Angle, img.FlipX, img.FlipY) = (angle, flipX, flipY);
        };

        [AvaloniaTheory]
        [MemberData(nameof(Transforms))]
        public void Obscure_FollowsThePointer_WhenMovedAndResized(double angle, int flipX, int flipY, bool cropped)
        {
            using var s = new Scene(setup: Transform(angle, flipX, flipY, cropped));
            s.AddObscure(60, 50, 50, 40);
            var bounds = s.Image.UnrotatedBounds;
            s.DoubleClick(s.At(85, 70));

            // moved: every corner by the same amount on the canvas, as one step
            var corner = s.At(60, 50);
            var steps = s.Steps(() => s.Drag(s.At(70, 60), s.At(70, 60) + new Vector(12, -9)));
            Assert.Equal(1, steps);
            var moved = Assert.IsType<ObscureEffect>(s.Canvas.SelectedEffect);
            AssertClose(corner + new Vector(12, -9), s.Image.ImageToCanvas(moved.P0));
            Assert.Equal(bounds, s.Image.UnrotatedBounds);

            // resized: the grabbed corner lands on the pointer and the opposite one stays
            var fixedCorner = s.Image.ImageToCanvas(moved.P0);
            var grabbed = s.Image.ImageToCanvas(moved.P2);
            var target = grabbed + (grabbed - fixedCorner) * 0.3;
            steps = s.Steps(() => s.Drag(grabbed, target));
            Assert.Equal(1, steps);
            var resized = Assert.IsType<ObscureEffect>(s.Canvas.SelectedEffect);
            AssertClose(target, s.Image.ImageToCanvas(resized.P2));
            AssertClose(fixedCorner, s.Image.ImageToCanvas(resized.P0));

            s.Canvas.Undo();
            Assert.Equal(moved, Assert.Single(s.Image.Effects));
            s.Canvas.Undo();
            Assert.Equal(new Point(60, 50), ((ObscureEffect)s.Image.Effects[0]).P0);
            s.Canvas.Redo();
            Assert.Equal(moved, s.Image.Effects[0]);
        }

        [AvaloniaFact]
        public void Shift_KeepsTheAspectRatioOfAnObscure()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 60, 30);
            s.DoubleClick(s.At(30, 30));
            s.Drag(s.At(80, 50), s.At(140, 55), KeyModifiers.Shift);
            var o = (ObscureEffect)s.Canvas.SelectedEffect;
            AssertClose(new Point(140, 80), o.P2);
        }

        [AvaloniaFact]
        public void Obscure_CannotBeDraggedOffTheImage()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            s.Drag(s.At(30, 30), s.At(-300, 900));
            var o = (ObscureEffect)s.Canvas.SelectedEffect;
            AssertClose(new Point(0, H), ((IQuadEffect)o).Quad.At(0.5, 0.5));
        }

        [AvaloniaFact]
        public void ADrag_IsOneStep_HoweverManyEventsItTakes_AndComposesOnlyWhenDrawn()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            var before = s.Image.GetComposite();
            s.Press(s.At(30, 30));
            for (int i = 0; i < 50; i++)
                s.Move(s.At(30 + i, 30));
            var steps = s.Steps(() => s.Release(s.At(79, 30)));
            Assert.Equal(1, steps);
            Assert.NotSame(before, s.Image.GetComposite());
            Assert.Equal(69, ((ObscureEffect)s.Canvas.SelectedEffect).P0.X, 6);
        }

        [AvaloniaFact]
        public void CursorAndFill_DoNotMove_AndNeitherDoesTheImage()
        {
            using var s = new Scene(cursor: true);
            var fill = s.Image.AddFill(s.At(5, 5), Colors.Red, 10, true);
            s.Canvas.AddCommandToHistory(false);
            var bounds = s.Image.UnrotatedBounds;

            foreach (var id in new[] { fill.Id, CursorEffect.CursorId })
            {
                s.Canvas.SelectEffect(s.Image, id);
                var from = id == fill.Id ? s.At(20, 20) : s.At(155, 105);
                Assert.Equal(0, s.Steps(() => s.Drag(from, from + new Vector(30, 30))));
                Assert.Equal(id, s.Canvas.SelectedEffect?.Id);
                Assert.Equal(0, s.Steps(() => s.Canvas.Nudge(3, 3)));
                Assert.Equal(bounds, s.Image.UnrotatedBounds);
            }
        }

        [AvaloniaFact]
        public void PressElsewhereOnTheImage_DeselectsTheEffect_AndDragsTheImage()
        {
            using var s = new Scene();
            var effect = s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            s.Drag(s.At(150, 100), s.At(150, 100) + new Vector(10, 20));
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.True(s.Image.IsSelected);
            Assert.Equal(new Point(110, 120), s.Image.UnrotatedBounds.TopLeft);
            Assert.Same(effect, s.Image.Effects[0]); // in image pixels, so it moved along
        }

        [AvaloniaFact]
        public void AnEffectCoveredByAnotherGraphic_IsNotGrabbedThroughIt()
        {
            using var s = new Scene();
            var effect = s.AddObscure(20, 20, 60, 60);
            var cover = new GraphicFilledRectangle(Colors.Red, new Rect(s.At(40, 40), new Size(20, 20)));
            s.Canvas.GraphicsList.Add(cover);
            s.Canvas.SelectEffect(s.Image, effect.Id);

            s.Click(s.At(50, 50));
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.Same(cover, Assert.Single(s.Canvas.GraphicsList.SelectedItems));
        }

        // ====================================================================
        // Keys and commands
        // ====================================================================

        [AvaloniaFact]
        public void Delete_RemovesTheEffect_NotTheImage()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            Assert.Equal(1, s.Steps(() => ((ICommand)s.Canvas.CommandDelete).Execute(null)));
            Assert.Empty(s.Image.Effects);
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.Same(s.Image, Assert.Single(s.Canvas.GraphicsList));

            s.Canvas.Undo();
            Assert.Single(s.Image.Effects);
        }

        [AvaloniaFact]
        public void DeletingTheCursor_SwitchesItOff_AndTheToggleBringsItBackInPlace()
        {
            using var s = new Scene(cursor: true);
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(155, 105));
            Assert.IsType<CursorEffect>(s.Canvas.SelectedEffect);

            s.Canvas.Delete();
            Assert.False(s.Image.CursorVisible);
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.True(s.Canvas.SubjectSkill.HasFlag(Skill.Cursor)); // the button is there to bring it back
            Assert.False(s.Canvas.ObjectCursorVisible);

            s.Canvas.ObjectCursorVisible = true;
            Assert.True(s.Image.CursorVisible);
            Assert.IsType<CursorEffect>(s.Image.Effects[0]);
        }

        [AvaloniaFact]
        public void Escape_GoesFromTheEffectToItsImage_ThenToNothing()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            Assert.True(s.Canvas.HandleToolKey(Key.Escape));
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.True(s.Image.IsSelected);
            Assert.False(s.Canvas.HandleToolKey(Key.Escape)); // the editor then cancels, which unselects
        }

        [AvaloniaFact]
        public void Arrows_NudgeAnObscure_AsOneStep()
        {
            using var s = new Scene(setup: img => img.Angle = 90);
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            var corner = s.At(20, 20);
            var bounds = s.Image.UnrotatedBounds;
            s.Canvas.Nudge(1, 0);
            s.Canvas.Nudge(1, 0);
            AssertClose(corner + new Vector(2, 0), s.Image.ImageToCanvas(((ObscureEffect)s.Canvas.SelectedEffect).P0));
            Assert.Equal(bounds, s.Image.UnrotatedBounds);
            s.Canvas.Undo();
            Assert.Equal(new Point(20, 20), ((ObscureEffect)s.Image.Effects[0]).P0);
        }

        [AvaloniaFact]
        public void OrderCommands_MoveTheEffectWithinItsImage()
        {
            using var s = new Scene();
            var a = s.AddObscure(0, 0, 10, 10);
            var b = s.AddObscure(20, 0, 10, 10);
            var c = s.AddObscure(40, 0, 10, 10);
            s.Canvas.SelectEffect(s.Image, a.Id);

            s.Canvas.MoveForward();
            Assert.Equal(new[] { b, a, c }, s.Image.Effects);
            s.Canvas.MoveToFront();
            Assert.Equal(new[] { b, c, a }, s.Image.Effects);
            Assert.Equal(0, s.Steps(s.Canvas.MoveToFront));
            s.Canvas.MoveBackward();
            Assert.Equal(new[] { b, a, c }, s.Image.Effects);
            s.Canvas.MoveToBack();
            Assert.Equal(new[] { a, b, c }, s.Image.Effects);
            Assert.Equal(a.Id, s.Canvas.SelectedEffect?.Id);
        }

        [AvaloniaFact]
        public void SelectAll_EndsTheEffectSelection_SoDeleteIsAboutTheImage()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            ((ICommand)s.Canvas.CommandSelectAll).Execute(null);
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.True(s.Image.IsSelected);
            s.Canvas.Delete();
            Assert.Empty(s.Canvas.GraphicsList);
        }

        [AvaloniaFact]
        public void ObscureDrawnFromOutsideTheImage_DoesNotJumpWhenMoved()
        {
            using var s = new Scene();
            s.Canvas.Tool = ToolType.Pixelate;
            s.Drag(s.At(-80, -80), s.At(40, 40));
            Point Corner() => ((ObscureEffect)s.Canvas.SelectedEffect).P2;

            s.Canvas.Nudge(1, 0);
            AssertClose(new Point(41, 40), Corner());
            s.Canvas.Nudge(-1, 0); // farther away it does not go
            AssertClose(new Point(41, 40), Corner());
            s.Drag(s.At(20, 20), s.At(23, 25));
            AssertClose(new Point(44, 45), Corner());
        }

        [AvaloniaFact]
        public void ObscureWithItsCenterCroppedAway_DoesNotJumpWhenMoved()
        {
            using var s = new Scene(setup: img => img.Crop = new PixelRect(90, 0, 110, 150));
            var obscure = s.AddObscure(20, 20, 100, 60);
            s.Canvas.SelectEffect(s.Image, obscure.Id);
            Point Corner() => ((ObscureEffect)s.Canvas.SelectedEffect).P0;

            s.Canvas.Nudge(0, -1);
            Assert.Equal(20, Corner().X, 6);
            Assert.InRange(Corner().Y, 18, 19.5); // the crop is stretched to the image's old size
            s.Drag(s.At(105, 40), s.At(105, 50));
            Assert.Equal(20, Corner().X, 6);
        }

        // ====================================================================
        // Locked tools
        // ====================================================================

        [AvaloniaTheory]
        [InlineData(ToolType.Pixelate)]
        [InlineData(ToolType.BucketFill)]
        public void LockedTool_StaysActive_AndSelectsNothing(ToolType tool)
        {
            // two white areas, split by a black bar
            using var s = new Scene((x, _) => x is >= 90 and < 110 ? Colors.Black : Colors.White);
            s.Canvas.Tool = tool;
            s.Canvas.ToggleToolLock();

            void Use(double x, int clicks)
            {
                s.Press(s.At(x, 20), clicks);
                s.Move(s.At(x + 40, 60));
                s.Release(s.At(x + 40, 60));
            }

            Use(20, 1);
            Assert.Single(s.Image.Effects);
            Assert.Equal((tool, true), (s.Canvas.Tool, s.Canvas.IsToolLocked));
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.Equal(0, s.Canvas.SelectedCount);
            Assert.True(s.Canvas.SubjectSkill.HasFlag(tool == ToolType.Pixelate ? Skill.BlurRadius : Skill.Tolerance)); // the bar is the tool's

            Use(130, 2); // a quick second press is not a double-click
            Assert.Equal(2, s.Image.Effects.Count);
            Assert.Null(s.Canvas.SelectedEffect);
            Assert.Equal(tool, s.Canvas.Tool);

            s.Canvas.ToggleToolLock();
            Use(20, 1);
            Assert.Equal(ToolType.Pointer, s.Canvas.Tool);
            Assert.Same(s.Image.Effects[^1], s.Canvas.SelectedEffect);
        }

        // ====================================================================
        // Property bar
        // ====================================================================

        [AvaloniaFact]
        public void PropertyBar_EditsTheSelectedObscure_AsOneMergedStep_AndNotTheTool()
        {
            using var s = new Scene();
            s.Settings.BlurRadius = 20;
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));
            Assert.Equal("Obscure", s.Canvas.SubjectName);
            Assert.Equal(Skill.BlurRadius | Skill.ObscureMode | Skill.Crop, s.Canvas.SubjectSkill);
            Assert.Equal(8, s.Canvas.BlurRadius);
            Assert.Equal(ObscureMode.Solid, s.Canvas.ObscureMode);
            Assert.False(s.Canvas.HasStyleSubject);

            for (int r = 9; r <= 15; r++)
                s.Canvas.BlurRadius = r;
            Assert.Equal(15, ((ObscureEffect)s.Canvas.SelectedEffect).BlurRadius);
            s.Canvas.ObscureMode = ObscureMode.Blur;
            Assert.Equal(ObscureMode.Blur, ((ObscureEffect)s.Canvas.SelectedEffect).Mode);
            Assert.Equal(20, s.Settings.BlurRadius);

            s.Canvas.Undo(); // the mode
            Assert.Equal((15, ObscureMode.Solid), (((ObscureEffect)s.Image.Effects[0]).BlurRadius, ((ObscureEffect)s.Image.Effects[0]).Mode));
            s.Canvas.Undo(); // the whole scrub
            Assert.Equal(8, ((ObscureEffect)s.Image.Effects[0]).BlurRadius);
        }

        [AvaloniaFact]
        public void PropertyBar_StillEditsTheEffect_AfterAGarbageCollection()
        {
            using var s = new Scene();
            s.AddObscure(20, 20, 40, 40);
            s.DoubleClick(s.At(30, 30));

            // a binding holds its source weakly
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            s.Canvas.BlurRadius = 15;
            s.Canvas.ObscureMode = ObscureMode.Blur;
            var effect = (ObscureEffect)s.Canvas.SelectedEffect;
            Assert.Equal((15, ObscureMode.Blur), (effect.BlurRadius, effect.Mode));
        }

        [AvaloniaFact]
        public void PropertyBar_FollowsTheSelection_BetweenEffectsAndTheImage()
        {
            using var s = new Scene(cursor: true);
            var fill = s.Image.AddFill(s.At(5, 5), Colors.Red, 10, true);
            var obscure = s.AddObscure(20, 20, 40, 40);
            s.Canvas.SelectEffect(s.Image, fill.Id);
            Assert.Equal((Skill.Color | Skill.Crop, Colors.Red), (s.Canvas.SubjectSkill, s.Canvas.ObjectColor));

            s.Canvas.ObjectColor = Colors.Green;
            Assert.Equal(Colors.Green, ((FillEffect)s.Canvas.SelectedEffect).Color);
            Assert.Equal(fill.MaskFile, ((FillEffect)s.Canvas.SelectedEffect).MaskFile);

            s.Canvas.SelectEffect(s.Image, obscure.Id);
            Assert.Equal(Skill.BlurRadius | Skill.ObscureMode | Skill.Crop, s.Canvas.SubjectSkill);
            s.Canvas.SelectEffect(s.Image, CursorEffect.CursorId);
            Assert.Equal(Skill.Crop, s.Canvas.SubjectSkill);
            s.Canvas.ClearEffectSelection();
            Assert.Equal("Image", s.Canvas.SubjectName);
            Assert.True(s.Canvas.SubjectSkill.HasFlag(Skill.Crop | Skill.Cursor));
        }

        [AvaloniaFact]
        public void CropButton_IsThereWithAnEffectSelected_AndCropsTheImage()
        {
            using var s = new Scene();
            s.Canvas.SelectEffect(s.Image, s.AddObscure(20, 20, 40, 40).Id);
            Assert.True(s.Canvas.SubjectSkill.HasFlag(Skill.Crop));
            ((ICommand)s.Canvas.CommandCropImage).Execute(null);
            Assert.True(s.Image.Editing);
            Assert.Null(s.Canvas.SelectedEffect);
        }

        // ====================================================================
        // The tools
        // ====================================================================

        [AvaloniaFact]
        public void ObscureTool_LeavesTheNewEffectSelected_WithHandles()
        {
            using var s = new Scene();
            s.Canvas.Tool = ToolType.Pixelate;
            Assert.Equal(1, s.Steps(() => s.Drag(s.At(80, 90), s.At(20, 30)))); // up and to the left

            var effect = Assert.Single(s.Image.Effects);
            Assert.Same(effect, s.Canvas.SelectedEffect);
            Assert.Equal(ToolType.Pointer, s.Canvas.Tool);
            Assert.NotEqual(0, EffectChrome.HitTestHandle(s.Image, s.At(20, 30), s.Canvas.CanvasUiElementScale));

            // a tool that is told to stay active selects nothing, by the canvas's usual means
            s.Canvas.UnselectAll();
            Assert.Null(s.Image.SelectedEffect);
        }

        [AvaloniaFact]
        public void ObscureTool_CoversTheWholeImage_AndEveryImageUnderTheBox()
        {
            using var s = new Scene();
            var other = new GraphicImage(s.Files.Write("other.png", 50, 50, Noise), new Rect(280, 200, 50, 50), default);
            var hidden = new GraphicImage(other.BitmapFilePath, new Rect(120, 120, 50, 50), default) { Hidden = true };
            s.Canvas.GraphicsList.Add(other);
            s.Canvas.GraphicsList.Add(hidden);
            s.Canvas.Tool = ToolType.Pixelate;
            s.Drag(new Point(50, 50), new Point(500, 400));

            Assert.Single(s.Image.Effects);
            Assert.Single(hidden.Effects);
            Assert.Same(Assert.Single(other.Effects), s.Canvas.SelectedEffect); // the topmost one that shows
        }

        [AvaloniaFact]
        public void ObscureTool_IgnoresAClick()
        {
            using var s = new Scene();
            s.Canvas.Tool = ToolType.Pixelate;
            Assert.Equal(0, s.Steps(() => s.Click(s.At(30, 30))));
            Assert.Empty(s.Image.Effects);
        }

        [AvaloniaFact]
        public void BucketFill_UsesTheBarSettings_AndLeavesTheFillSelected()
        {
            // two white areas, split by a black bar
            using var s = new Scene((x, _) => x is >= 90 and < 110 ? Colors.Black : Colors.White);
            s.Canvas.Tool = ToolType.BucketFill;
            Assert.Same(CursorResources.BucketFill, s.Canvas.Cursor);
            Assert.Equal(Skill.Color | Skill.Tolerance | Skill.Contiguous, s.Canvas.SubjectSkill);
            Assert.Equal(10, s.Canvas.FillTolerance);
            Assert.True(s.Canvas.FillContiguous);

            s.Canvas.ObjectColor = Colors.Teal;
            Assert.Equal(1, s.Steps(() => s.Click(s.At(10, 10))));
            var fill = Assert.IsType<FillEffect>(s.Canvas.SelectedEffect);
            Assert.Equal(Colors.Teal, fill.Color);
            Assert.Equal(new PixelRect(0, 0, 90, H), fill.Region);
            Assert.Equal(ToolType.Pointer, s.Canvas.Tool);

            s.Canvas.Tool = ToolType.BucketFill;
            s.Canvas.FillContiguous = false;
            Assert.False(s.Settings.Contiguous);
            s.Click(s.At(150, 10));
            Assert.Equal(new PixelRect(110, 0, 90, H), Assert.IsType<FillEffect>(s.Canvas.SelectedEffect).Region); // the left is teal by now
            s.Canvas.Undo();
            s.Canvas.Undo();
            Assert.Empty(s.Image.Effects);
        }

        [AvaloniaFact]
        public void BucketFill_LooksThroughShapes_AndKeepsTheToolOffTheImage()
        {
            using var s = new Scene();
            s.Canvas.GraphicsList.Add(new GraphicRectangle(Colors.Red, 2, new Rect(90, 90, 300, 300)));
            s.Canvas.Tool = ToolType.BucketFill;

            Assert.Equal(0, s.Steps(() => s.Click(new Point(350, 350))));
            Assert.Equal(ToolType.BucketFill, s.Canvas.Tool);
            Assert.False(s.Canvas.IsMouseCaptured);

            s.Click(s.At(10, 10));
            Assert.IsType<FillEffect>(Assert.Single(s.Image.Effects));
        }

        [AvaloniaFact]
        public void BucketFill_ThatCannotBeSaved_SaysSo_AndAddsNothing()
        {
            using var s = new Scene();
            s.Image.GetComposite(); // decoded, so only the write can fail
            Directory.Delete(s.Files.Folder, true);
            var failed = 0;
            s.Canvas.FillFailed += (_, _) => failed++;
            s.Canvas.Tool = ToolType.BucketFill;
            Assert.Equal(0, s.Steps(() => s.Click(s.At(10, 10))));
            Assert.Equal(1, failed);
            Assert.Empty(s.Image.Effects);
            Directory.CreateDirectory(s.Files.Folder);
        }

        // ====================================================================
        // Outlines
        // ====================================================================

        [AvaloniaTheory]
        [InlineData(255)]
        [InlineData(0)]
        [InlineData(128)]
        public void Outlines_StandOut_OnlyWhileTheImageIsTheSelection(byte level)
        {
            using var s = new Scene((_, _) => Color.FromRgb(level, level, level));
            s.Image.AddEffect(Obscure(40, 40, 60, 60, ObscureMode.Mosaic)); // of a flat color: invisible itself

            // the strongest contrast across the left edge of the area
            int Contrast()
            {
                var (bitmap, p) = s.Render(s.At(40, 70));
                using var _ = bitmap;
                return Enumerable.Range(-3, 7).Max(dx => Math.Abs(Pixel(bitmap, (int)p.X + dx, (int)p.Y).G - level));
            }

            Assert.Equal(0, Contrast());
            s.Image.IsSelected = true;
            Assert.True(Contrast() > 60, $"contrast {Contrast()}");

            s.Canvas.Tool = ToolType.Rectangle;
            Assert.Equal(0, Contrast());
            s.Canvas.Tool = ToolType.Pointer;
            s.Canvas.GraphicsList.Add(new GraphicRectangle(Colors.Red, 2, new Rect(500, 400, 20, 20)) { IsSelected = true });
            Assert.Equal(0, Contrast());
        }

        [AvaloniaFact]
        public void Outlines_AreNotExported()
        {
            using var s = new Scene((_, _) => Colors.White);
            s.Image.AddEffect(Obscure(40, 40, 60, 60, ObscureMode.Mosaic));
            s.Canvas.SelectEffect(s.Image, s.Image.Effects[0].Id);
            using var export = s.Canvas.DrawGraphicsToBitmap();
            Assert.All(EffectFixture.Pixels(export), v => Assert.Equal(255, v));
        }
    }
}
