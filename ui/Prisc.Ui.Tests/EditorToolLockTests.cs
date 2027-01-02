using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Prisc.Config;
using Prisc.Drawing;
using Prisc.Interop.Testing;
using Prisc.UI;
using Prisc.UI.Config;
using Prisc.UI.Controls;
using Xunit;

namespace Prisc.Ui.Tests
{
    /// <summary>
    /// The tool lock as the image editor drives it: the bare keys, key auto-repeat, holding Space, the
    /// toolbar buttons, and the saved setting's two editors. The windows here are never closed, which
    /// is when an editor writes the settings file.
    /// </summary>
    [Collection(HeadlessApp.Collection)]
    public sealed class EditorToolLockTests : IDisposable
    {
        private readonly SettingsRoot _previous = SettingsRoot.Current;
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("prisc-lock-");

        public EditorToolLockTests()
        {
            InteropTestGate.Require();
            SettingsRoot.Current = new SettingsRoot();
        }

        public void Dispose()
        {
            SettingsRoot.Current = _previous;
            try { _dir.Delete(recursive: true); }
            catch { }
        }

        private static SettingsEditor Settings => SettingsRoot.Current.Editor;

        /// <summary>The app resources the editor's markup needs, which HeadlessApp leaves out.</summary>
        private static void AddAppResources()
        {
            var app = Application.Current;
            foreach (var name in new[] { "VectorGeometries", "VectorIcons" })
            {
                var uri = new Uri($"avares://Prisc.Ui/Assets/{name}.axaml");
                app.Resources.MergedDictionaries.Add(new ResourceInclude(uri) { Source = uri });
            }

            app.Styles.Add(new global::Ursa.Themes.Semi.UrsaSemiTheme());
            var resources = new Uri("avares://Prisc.Ui/Assets/AppResources.axaml");
            app.Styles.Add(new StyleInclude(resources) { Source = resources });
        }

        private (EditorWindow Window, DrawingCanvas Canvas) Open()
        {
            AddAppResources();
            var window = new EditorWindow(new SessionInfo(Path.Combine(_dir.CreateSubdirectory(Guid.NewGuid().ToString()).FullName, "session.json")));
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var canvas = window.GetVisualDescendants().OfType<DrawingCanvas>().Single();
            canvas.Focus();
            return (window, canvas);
        }

        private static void Down(Window w, Key key) => w.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);

        private static void Up(Window w, Key key) => w.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);

        private static void Tap(Window w, Key key)
        {
            Down(w, key);
            Up(w, key);
        }

        private static ToolButton ButtonFor(Window w, ToolType tool)
            => w.GetVisualDescendants().OfType<ToolButton>().Single(b => (b.CommandParameter as string) == tool.ToString());

        [AvaloniaFact]
        public void The_active_tools_key_and_button_toggle_the_lock()
        {
            var (window, canvas) = Open();

            Tap(window, Key.A);
            Assert.Equal(ToolType.Arrow, canvas.Tool);
            Assert.False(canvas.IsToolLocked);

            foreach (var expected in new[] { true, false, true })
            {
                Tap(window, Key.A);
                Assert.Equal(expected, canvas.IsToolLocked);
            }

            var button = ButtonFor(window, ToolType.Arrow);
            Assert.True(button.IsLocked);
            button.PerformClick();
            Assert.False(canvas.IsToolLocked);
            Assert.False(button.IsLocked);

            button.PerformClick();
            ButtonFor(window, ToolType.Line).PerformClick();
            Assert.Equal(ToolType.Line, canvas.Tool);
            Assert.False(canvas.IsToolLocked);
            Assert.False(Settings.GetToolSettings(ToolType.Arrow).Locked);
        }

        [AvaloniaFact]
        public void The_tooltip_keeps_clear_of_the_lock_tab()
        {
            var (window, canvas) = Open();
            var button = ButtonFor(window, ToolType.Arrow);
            button.SetValue(DockAndWrapPanel.HasNeighborAtRightProperty, false); // whatever the window's height
            var gap = ToolTip.GetHorizontalOffset(button);

            Tap(window, Key.A);
            Assert.Equal(gap, ToolTip.GetHorizontalOffset(button));
            Tap(window, Key.A);
            Assert.Equal(gap + ToolButton.LockTabExtent, ToolTip.GetHorizontalOffset(button));
            Assert.Equal(gap, ToolTip.GetHorizontalOffset(ButtonFor(window, ToolType.Line)));

            canvas.Tool = ToolType.Line;
            Assert.Equal(gap, ToolTip.GetHorizontalOffset(button));
        }

        [AvaloniaFact]
        public void Holding_the_key_does_not_toggle()
        {
            var (window, canvas) = Open();
            for (int i = 0; i < 4; i++)
                Down(window, Key.A);
            Assert.Equal(ToolType.Arrow, canvas.Tool);
            Assert.False(canvas.IsToolLocked);
            Up(window, Key.A);

            for (int i = 0; i < 4; i++)
                Down(window, Key.A);
            Assert.True(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void Holding_space_to_pan_keeps_the_toggled_lock()
        {
            var (window, canvas) = Open();
            Tap(window, Key.A);
            Tap(window, Key.A);

            Down(window, Key.Space);
            Down(window, Key.Space);
            Assert.Equal(ToolType.None, canvas.Tool);
            Assert.False(canvas.IsToolLocked);

            Up(window, Key.Space);
            Assert.Equal(ToolType.Arrow, canvas.Tool);
            Assert.True(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void Escape_drops_the_lock()
        {
            var (window, canvas) = Open();
            Tap(window, Key.A);
            Tap(window, Key.A);
            Tap(window, Key.Escape);
            Assert.Equal(ToolType.Pointer, canvas.Tool);
            Tap(window, Key.Escape);
            Assert.False(canvas.IsToolLocked);

            Tap(window, Key.A);
            Assert.False(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void The_lock_belongs_to_one_window()
        {
            var (first, firstCanvas) = Open();
            Tap(first, Key.A);
            Tap(first, Key.A);

            var (second, secondCanvas) = Open(); // takes the keyboard focus
            Tap(second, Key.A);
            Assert.Equal(ToolType.Arrow, secondCanvas.Tool);
            Assert.True(firstCanvas.IsToolLocked);
            Assert.False(secondCanvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void The_settings_list_edits_the_lock_and_the_active_tool_follows()
        {
            var (window, canvas) = Open();
            Tap(window, Key.A);

            var list = new ToolDefaultsList(Settings);
            var host = new Window { Content = list };
            host.Show();
            Assert.False(list.HasChanges);

            Settings.GetToolSettings(ToolType.Arrow).Locked = true;
            Assert.True(list.HasChanges);
            Assert.True(canvas.IsToolLocked);

            list.ResetAll();
            Assert.False(Settings.GetToolSettings(ToolType.Arrow).Locked);
            Assert.False(list.HasChanges);
            Assert.False(canvas.IsToolLocked);
        }

        [AvaloniaFact]
        public void Only_tools_with_a_lock_get_a_padlock_in_the_flyout()
        {
            AddAppResources();
            var popup = new CustomizeToolbarPopup
            {
                ItemsProvider = () => new[]
                {
                    new CustomizeToolbarItem("Pointer", "Selection", isVisible: true, canHide: false),
                    new CustomizeToolbarItem("Arrow", "Arrow", isVisible: true, isLocked: false),
                },
            };
            CustomizeToolbarLockEventArgs change = null;
            popup.LockChanged += (_, e) => change = e;

            var window = new Window { Content = popup };
            window.Show();
            popup.Rebuild();

            var rows = popup.FindControl<StackPanel>("rowsHost").Children.OfType<Grid>().ToArray();
            Assert.Empty(rows[0].Children.OfType<Button>().Where(b => b is not CheckBox));
            var padlock = rows[1].Children.OfType<Button>().Single(b => b is not CheckBox);
            padlock.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

            Assert.Equal("Arrow", change.Key);
            Assert.True(change.IsLocked);
        }

        [AvaloniaTheory]
        [InlineData(300, true)]
        [InlineData(900, false)]
        public void A_wrapped_strip_marks_the_buttons_with_one_to_their_right(double height, bool wrapped)
        {
            var strip = new DockAndWrapPanel { Orientation = Avalonia.Layout.Orientation.Vertical, ItemWidth = 32, Height = height };
            for (int i = 0; i < 15; i++)
                strip.Children.Add(new Border { Width = 32, Height = 32 });
            new Window { Content = strip, Width = 400, Height = 1000 }.Show();

            Assert.Equal(wrapped, DockAndWrapPanel.GetHasNeighborAtRight(strip.Children[0]));
            Assert.False(DockAndWrapPanel.GetHasNeighborAtRight(strip.Children[14]));
        }
    }
}
