using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Prisc.UI.Controls.Presets
{
    /// <summary>
    /// The form an <see cref="IPresetFieldEditor{T}"/> lays its fields out in, the same for both
    /// editors' presets: a label column of <see cref="PresetFieldOptions.LabelWidth"/> and the
    /// editors beside it, one row per field. A row may be shown only for some presets (PNG has no
    /// quality), re-checked after every edit made through <see cref="Edit"/>.
    /// </summary>
    public sealed class PresetFieldsForm<T> where T : class
    {
        private readonly Func<T> _current;
        private readonly Action<Func<T, T>> _edit;
        private readonly PresetFieldOptions _options;
        private readonly List<Action> _rules = new();

        public PresetFieldsForm(Func<T> current, Action<Func<T, T>> edit, PresetFieldOptions options)
        {
            _current = current ?? throw new ArgumentNullException(nameof(current));
            _edit = edit ?? throw new ArgumentNullException(nameof(edit));
            _options = options ?? new PresetFieldOptions();

            // the rows are spaced by a top margin, not RowSpacing: the grid spaces a row whose
            // controls are hidden too, so a hidden row would leave a hole
            Grid = new Grid
            {
                ColumnDefinitions = { new(_options.LabelWidth, GridUnitType.Pixel), new(1, GridUnitType.Star) },
            };
        }

        public Grid Grid { get; }

        /// <summary>The preset as it is now (null when it is gone).</summary>
        public T Current => _current();

        /// <summary>Hands <paramref name="change"/> to the owner, then re-checks the rows.</summary>
        public void Edit(Func<T, T> change)
        {
            _edit(change);
            Refresh();
        }

        /// <summary>Something to re-run after every edit (a row's visibility, a caption).</summary>
        public void AddRule(Action rule) => _rules.Add(rule);

        public void Refresh()
        {
            foreach (var rule in _rules)
                rule();
        }

        /// <summary>A label and its editor; with <paramref name="visible"/>, both are shown only
        /// while it holds for the current preset. An unlabeled editor's automation name is left to
        /// the caller. With <paramref name="labelTop"/>, the label sits that far below the row's top
        /// instead of centered: for an editor several lines tall, level with its first line.</summary>
        public void AddRow(string label, Control editor, Func<T, bool> visible = null, double? labelTop = null)
        {
            var row = Grid.RowDefinitions.Count;
            Grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var gap = row > 0 ? _options.RowGap : 0;

            var text = new TextBlock
            {
                Text = label,
                VerticalAlignment = labelTop == null ? VerticalAlignment.Center : VerticalAlignment.Top,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, gap + (labelTop ?? 0), 12, 0),
            };
            editor.HorizontalAlignment = HorizontalAlignment.Left;
            editor.VerticalAlignment = labelTop == null ? VerticalAlignment.Center : VerticalAlignment.Top;
            editor.Margin += new Thickness(0, gap, 0, 0);
            if (!String.IsNullOrEmpty(label))
                AutomationProperties.SetName(editor, label);

            Grid.SetRow(text, row);
            Grid.SetRow(editor, row);
            Grid.SetColumn(editor, 1);
            Grid.Children.Add(text);
            Grid.Children.Add(editor);

            if (visible != null)
            {
                AddRule(() =>
                {
                    var shown = _current() is { } p && visible(p);
                    text.IsVisible = shown;
                    editor.IsVisible = shown;
                });
            }
        }

        /// <summary>Runs every rule once and returns the form.</summary>
        public Control Finish()
        {
            Refresh();
            return Grid;
        }

        // ---- the controls both editors' fields are made of --------------------------------

        /// <summary>An editor with a dimmed note beside it ("0 for no limit").</summary>
        public static Control WithHint(Control editor, string hint) => new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { editor, Hint(hint, maxWidth: 220) },
        };

        /// <summary>The dialogs' <c>TextBlock.hint</c> look, stated in code so the settings page
        /// (which does not include the dialogs' styles) draws it the same.</summary>
        public static TextBlock Hint(string text, double maxWidth = double.PositiveInfinity) => new TextBlock
        {
            Text = text,
            Opacity = 0.65,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = maxWidth,
        };

        /// <summary>A whole-number box with its unit inside; <paramref name="changed"/> gets every
        /// value the user enters, clamped (an empty box is not a value).</summary>
        public static ScrollableUrsaSpinner Spinner(int value, int min, int max, string unit, Action<int> changed, double step = 1)
        {
            var spinner = new ScrollableUrsaSpinner
            {
                Minimum = min,
                Maximum = max,
                Step = step,
                Value = Math.Clamp(value, min, max),
                FormatString = "0",
                InnerRightContent = unit,
                SnapToWholeNumber = true,
                Width = 130,
            };
            spinner.PropertyChanged += (_, e) =>
            {
                if (e.Property == ScrollableUrsaSpinner.ValueProperty && spinner.Value is { } v)
                    changed((int)Math.Clamp(Math.Round(v), min, max));
            };
            return spinner;
        }
    }

    /// <summary>
    /// A segmented bar of choices (the options dialogs' <c>Border.segments</c> of
    /// <c>SegmentCell</c> radios), built in code for the preset fields. <see cref="Select"/> moves
    /// the check without reporting it, so a field can follow a value changed elsewhere (the CRF
    /// slider lighting a Quality segment).
    /// </summary>
    public sealed class SegmentBar<TValue>
    {
        private readonly List<(TValue Value, RadioButton Cell)> _cells = new();
        private bool _selecting;

        public SegmentBar(IEnumerable<(TValue Value, string Label, string Tip)> cells, Action<TValue> picked)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            var theme = Application.Current != null && Application.Current.TryFindResource("SegmentCell", out var t) ? t as ControlTheme : null;

            foreach (var (value, label, tip) in cells)
            {
                var cell = new RadioButton { Content = label };
                if (theme != null)
                    cell.Theme = theme;
                if (!String.IsNullOrEmpty(tip))
                    ToolTip.SetTip(cell, tip);

                var v = value;
                cell.IsCheckedChanged += (_, _) =>
                {
                    if (!_selecting && cell.IsChecked == true)
                        picked?.Invoke(v);
                };
                _cells.Add((value, cell));
                panel.Children.Add(cell);
            }

            // Border.segments in OptionsDialogStyles, stated here so the settings page (which does
            // not include those styles) draws the same bar
            Root = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                Child = panel,
            };
            Root.Bind(Border.BorderBrushProperty, Root.GetResourceObservable("SemiColorBorder"));
        }

        public Border Root { get; }

        /// <summary>Checks <paramref name="value"/>'s cell (none when it has none), silently.</summary>
        public void Select(TValue value)
        {
            _selecting = true;
            try
            {
                foreach (var (v, cell) in _cells)
                    cell.IsChecked = EqualityComparer<TValue>.Default.Equals(v, value);
            }
            finally
            {
                _selecting = false;
            }
        }

        /// <summary>Enables or disables <paramref name="value"/>'s cell (a choice that cannot apply
        /// here, shown but not offered).</summary>
        public void SetEnabled(TValue value, bool enabled)
        {
            foreach (var (v, cell) in _cells)
            {
                if (EqualityComparer<TValue>.Default.Equals(v, value))
                    cell.IsEnabled = enabled;
            }
        }

        /// <summary>The checked cell's value, if one is checked.</summary>
        public bool TryGetSelected(out TValue value)
        {
            foreach (var (v, cell) in _cells)
            {
                if (cell.IsChecked == true)
                {
                    value = v;
                    return true;
                }
            }

            value = default;
            return false;
        }
    }
}
