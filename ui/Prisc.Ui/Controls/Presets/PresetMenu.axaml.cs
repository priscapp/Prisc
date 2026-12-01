using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Prisc.Config.Presets;

namespace Prisc.UI.Controls.Presets
{
    /// <summary>
    /// The preset menu of both editors (Save's in the image editor, Render's in the video editor):
    /// one row per preset from an <see cref="IPresetMenuSource"/>, built-ins first, the user's own
    /// after a rule with an X each, then "More options…". The last-used preset carries the check
    /// and has the keyboard when the menu opens; Up/Down move (wrapping), Enter or Space picks and
    /// Escape closes. Put one in the window's root grid (it takes no room) and call
    /// <see cref="Open"/> or <see cref="Toggle"/> from the button.
    /// </summary>
    /// <remarks>
    /// <b>Contract for the host window:</b> a window with a window-level tunnel KeyDown handler
    /// MUST make <c>if (menu.HandleKey(e)) return;</c> its first statement, ahead of every Escape,
    /// Space or arrow shortcut of its own. Keys pressed in the popup tunnel through the window
    /// first (the PopupRoot's interactive parent is the popup), and while the menu is open it owns
    /// the keyboard: none of the window's shortcuts may run.
    /// </remarks>
    public partial class PresetMenu : UserControl
    {
        private readonly List<Button> _rows = new();
        // each row's preset key, CustomPresets.MoreKey for "More options…" (at _moreIndex)
        private readonly List<string> _rowIds = new();
        private int _moreIndex = -1;
        private IPresetMenuSource _source;
        private Control _anchor;
        private int _focusIndex = -1;
        private int _builtInCount;
        private int _customCount;

        public PresetMenu()
        {
            InitializeComponent();

            // covers every close path, light dismiss included
            popup.Closed += (_, _) =>
            {
                _anchor = null;
                var back = FocusOnClose?.Invoke();
                if (back is { IsEffectivelyVisible: true })
                    back.Focus(NavigationMethod.Tab);
                StateChanged?.Invoke(this, EventArgs.Empty);
            };
            popup.Opened += (_, _) => StateChanged?.Invoke(this, EventArgs.Empty);

            // The popup lives in its own PopupRoot with its own focus scope. Hook the root itself
            // (it only exists while the popup is open, hence on attach) so the keys work whichever
            // row has focus, also in a host with no window-level handler. A host that has one
            // routes them through HandleKey first; a key handled there never reaches this hook.
            TopLevel keyRoot = null;
            popupRoot.AttachedToVisualTree += (_, _) =>
            {
                keyRoot = TopLevel.GetTopLevel(popupRoot);
                keyRoot?.AddHandler(KeyDownEvent, Root_KeyDown, RoutingStrategies.Tunnel);
            };
            popupRoot.DetachedFromVisualTree += (_, _) =>
            {
                keyRoot?.RemoveHandler(KeyDownEvent, Root_KeyDown);
                keyRoot = null;
            };
        }

        /// <summary>The menu's width, the same for both editors.</summary>
        public double MenuWidth
        {
            get => popupRoot.Width;
            set => popupRoot.Width = value;
        }

        /// <summary>The control the keyboard goes back to when the menu closes (the button that
        /// opened it); null, or one no longer visible, leaves focus where it is.</summary>
        public Func<Control> FocusOnClose { get; set; }

        public bool IsOpen => popup.IsOpen;

        // ---- read by the E2E state dumps ------------------------------------------------------

        /// <summary>The menu opened, closed, or rebuilt its rows (after a delete): what the E2E
        /// state dumps re-read <see cref="RowTitles"/>, <see cref="CheckedId"/> and
        /// <see cref="CheckMore"/> on.</summary>
        public event EventHandler StateChanged;

        /// <summary>The rows' titles in order, "More options…" included.</summary>
        public IReadOnlyList<string> RowTitles =>
            _rows.Select(r => AutomationProperties.GetName(r)).ToList();

        /// <summary>The key of the checked row, or null.</summary>
        public string CheckedId => _source?.CheckedId;

        /// <summary>Whether "More options…" carries the check.</summary>
        public bool CheckMore => _source?.CheckMore == true;

        // ---------------------------------------------------------------------------------------

        /// <summary>Opens the menu under <paramref name="anchor"/>, listing what
        /// <paramref name="source"/> has now.</summary>
        public void Open(Control anchor, IPresetMenuSource source)
        {
            ArgumentNullException.ThrowIfNull(source);

            _source = source;
            _anchor = anchor;
            Rebuild();
            _focusIndex = PresetMenuNavigation.InitialFocus(_rowIds, _source.CheckedId, _source.CheckMore);

            popup.PlacementTarget = anchor;
            popup.IsOpen = true;
            FocusRowPosted(_focusIndex);
        }

        /// <summary>Closes the menu when it is open, else opens it.</summary>
        public void Toggle(Control anchor, IPresetMenuSource source)
        {
            if (popup.IsOpen)
                Close();
            else
                Open(anchor, source);
        }

        public void Close() => popup.IsOpen = false;

        /// <summary>
        /// The menu's keys, for the host window's tunnel handler (see the class remarks): while the
        /// menu is open it returns true for every key, so the window's own shortcuts never run.
        /// Escape closes; Up/Down move; Enter or Space picks the row the keyboard is on when focus
        /// has not landed in the menu yet (it is posted in), and is left to the focused row's own
        /// button otherwise. Every other key is swallowed. False while the menu is closed.
        /// </summary>
        public bool HandleKey(KeyEventArgs e)
        {
            if (!popup.IsOpen)
                return false;

            switch (e.Key)
            {
                case Key.Escape:
                    e.Handled = true;
                    Close();
                    break;

                case Key.Down:
                case Key.Up:
                    e.Handled = true;
                    _focusIndex = PresetMenuNavigation.Move(_focusIndex, e.Key == Key.Down ? 1 : -1, _rows.Count);
                    FocusRow(_focusIndex);
                    break;

                case Key.Enter:
                case Key.Space:
                    if (!popupRoot.IsKeyboardFocusWithin)
                    {
                        e.Handled = true;
                        Activate(_focusIndex);
                    }

                    // otherwise the focused row's button clicks itself
                    break;

                default:
                    e.Handled = true;
                    break;
            }

            return true;
        }

        private void Root_KeyDown(object sender, KeyEventArgs e)
        {
            if (!e.Handled)
                HandleKey(e);
        }

        private void Activate(int index)
        {
            if (index < 0 || index >= _rows.Count || _source == null)
                return;

            var id = _rowIds[index];
            var more = index == _moreIndex;
            var source = _source;
            Close();
            if (more)
                source.More();
            else
                source.Pick(id);
        }

        private void Delete(string id)
        {
            if (_source == null)
                return;

            var deletedIndex = _rowIds.Skip(_builtInCount).Take(_customCount).ToList()
                .FindIndex(r => String.Equals(r, id, StringComparison.OrdinalIgnoreCase));

            _source.Delete(id);
            if (!popup.IsOpen)
                return;

            Rebuild();
            _focusIndex = PresetMenuNavigation.FocusAfterDelete(_builtInCount, Math.Max(0, deletedIndex), _customCount);
            FocusRowPosted(_focusIndex);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void FocusRow(int index)
        {
            if (index >= 0 && index < _rows.Count && _rows[index].IsLoaded)
                _rows[index].Focus(NavigationMethod.Tab);
        }

        /// <summary>Posted: on open the popup root is still laying out, so an immediate Focus() is
        /// dropped on the way in. Steps from <see cref="_focusIndex"/> when it runs, so a key
        /// pressed meanwhile is not undone.</summary>
        private void FocusRowPosted(int index)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (popup.IsOpen && index == _focusIndex)
                    FocusRow(_focusIndex);
            }, DispatcherPriority.Background);
        }

        // ---- the rows ---------------------------------------------------------------------------

        private void Rebuild()
        {
            rowsPanel.Children.Clear();
            _rows.Clear();
            _rowIds.Clear();
            _moreIndex = -1;

            var items = _source.GetItems() ?? Array.Empty<PresetMenuItem>();
            var checkedId = _source.CheckedId;
            var builtIns = items.Where(i => i.IsBuiltIn).ToList();
            var custom = items.Where(i => !i.IsBuiltIn).ToList();
            _builtInCount = builtIns.Count;
            _customCount = custom.Count;

            foreach (var item in builtIns)
                AddRow(item.Id, item.Title, item.Caption, IsChecked(item), deletable: false);

            if (custom.Count > 0)
                AddSeparator();

            foreach (var item in custom)
                AddRow(item.Id, item.Title, item.Caption, IsChecked(item), deletable: true);

            if (_source.ShowMore)
            {
                AddSeparator();
                _moreIndex = _rows.Count;
                AddRow(null, "More options…", null, _source.CheckMore, deletable: false);
            }

            bool IsChecked(PresetMenuItem item) =>
                checkedId != null && String.Equals(item.Id, checkedId, StringComparison.OrdinalIgnoreCase);
        }

        private void AddSeparator() =>
            rowsPanel.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(6, 5),
                [!Border.BackgroundProperty] = new DynamicResourceExtension("SemiColorBorder"),
            });

        /// <summary>One row: a SemiBold title, the caption under it, the check mark and (for a custom
        /// preset) the X. <paramref name="id"/> is null for "More options…".</summary>
        private void AddRow(string id, string title, string caption, bool check, bool deletable)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };

            var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                FontWeight = id == null ? FontWeight.Normal : FontWeight.SemiBold,
                Text = title,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (!String.IsNullOrEmpty(caption))
            {
                text.Children.Add(new TextBlock
                {
                    FontSize = 11,
                    Text = caption,
                    TextWrapping = TextWrapping.Wrap,
                    [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("SemiColorText2"),
                });
            }
            grid.Children.Add(text);

            var mark = new Path
            {
                Width = 11,
                Height = 11,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Data = FindResourceOf<Geometry>("IconCheckmark"),
                Stretch = Stretch.Uniform,
                IsVisible = check,
                [!Shape.FillProperty] = new DynamicResourceExtension("SemiColorPrimary"),
            };
            Grid.SetColumn(mark, 1);
            grid.Children.Add(mark);

            if (deletable)
            {
                var delete = new Button
                {
                    Theme = FindResourceOf<ControlTheme>("ActionFlyoutRowDeleteTheme"),
                    Margin = new Thickness(6, 0, -4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Focusable = false,
                };
                ToolTip.SetTip(delete, "Delete preset");
                AutomationProperties.SetName(delete, "Delete " + title);
                delete.Click += (_, e) =>
                {
                    // the X sits inside the row button: the row must not run as well
                    e.Handled = true;
                    Delete(id);
                };
                Grid.SetColumn(delete, 2);
                grid.Children.Add(delete);
            }

            var row = new Button { Theme = FindResourceOf<ControlTheme>("ActionFlyoutRowTheme"), Content = grid };
            AutomationProperties.SetName(row, title);
            var index = _rows.Count;
            row.Click += (_, _) => Activate(index);
            // a row focused by the pointer or Tab is where the arrows step from next
            row.GotFocus += (_, _) => _focusIndex = index;

            rowsPanel.Children.Add(row);
            _rows.Add(row);
            _rowIds.Add(id ?? CustomPresets.MoreKey);
        }

        private TR FindResourceOf<TR>(string key) where TR : class =>
            (this.TryFindResource(key, ActualThemeVariant, out var value) ? value : null) as TR
            ?? (Application.Current != null && Application.Current.TryFindResource(key, out var appValue) ? appValue as TR : null);
    }
}
