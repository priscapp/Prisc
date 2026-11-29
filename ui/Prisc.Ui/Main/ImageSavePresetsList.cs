using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Prisc.Config;
using Prisc.UI.Controls;
using Prisc.UI.Helpers;

namespace Prisc.UI.Config
{
    /// <summary>
    /// The image editor's save presets (<see cref="SettingsEditor.ImageSavePresets"/>) as a settings
    /// list, in the shape of <see cref="ToolDefaultsList"/>: one row per preset, its name and what
    /// it does at a glance, opening in place (one at a time) into the preset's fields. Add,
    /// Duplicate and Delete edit the list; there is always at least one preset.
    /// </summary>
    /// <remarks>
    /// The presets are records and the list is replaced wholesale on every edit, which is what
    /// raises the change the settings window saves on (and what an open editor's Save menu and the
    /// two default-preset dropdowns follow). The rows hold only a preset's id and read it back
    /// from the current list each time, so a change made elsewhere (the group Reset) rebuilds them.
    /// </remarks>
    public class ImageSavePresetsList : Panel
    {
        public static readonly DirectProperty<ImageSavePresetsList, bool> IsDefaultProperty =
            AvaloniaProperty.RegisterDirect<ImageSavePresetsList, bool>(nameof(IsDefault), o => o.IsDefault);

        /// <summary>True while the list is exactly the four seeds.</summary>
        public bool IsDefault
        {
            get => _isDefault;
            private set => SetAndRaise(IsDefaultProperty, ref _isDefault, value);
        }

        private readonly SettingsEditor _editor;
        private readonly StackPanel _stack = new();
        private readonly List<PresetRow> _rows = new();
        private List<ImageSavePreset> _bound;
        private bool _writing;
        private bool _isDefault = true;

        public ImageSavePresetsList(SettingsEditor editor)
        {
            _editor = editor;
            HorizontalAlignment = HorizontalAlignment.Left;
            MaxWidth = 720;
            MinWidth = 420;

            var card = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = _stack,
            };
            card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("SemiColorBorder"));
            card.Bind(Border.BackgroundProperty, card.GetResourceObservable("ButtonDefaultBackground"));

            var add = new Button { Content = "Add preset", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            add.Classes.Add("Tertiary");
            add.Click += (_, _) => AddPreset();

            var layout = new StackPanel();
            layout.Children.Add(card);
            layout.Children.Add(add);
            Children.Add(layout);
        }

        /// <summary>Every preset back to the four seeds, without asking: the caller is the Saving
        /// section's header Reset (<see cref="SettingsGroupReset"/>), which has already confirmed.</summary>
        public void ResetAll() => Write(ImageSavePreset.CreateDefaults(), expand: null);

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _editor.PropertyChanged += OnEditorPropertyChanged;
            Rebuild(expand: null);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            _editor.PropertyChanged -= OnEditorPropertyChanged;
            base.OnDetachedFromVisualTree(e);
        }

        private void OnEditorPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // our own writes refresh the rows they touched; anything else (the group Reset, an
            // editor that... nothing else today, but cheap to honour) rebuilds
            if (_writing || e.PropertyName is not (null or nameof(SettingsEditor.ImageSavePresets)))
                return;
            if (!ReferenceEquals(_bound, _editor.ImageSavePresets))
                Dispatcher.UIThread.Post(() => Rebuild(_rows.FirstOrDefault(r => r.IsExpanded)?.Id));
        }

        private List<ImageSavePreset> Presets => _editor.ImageSavePresets;

        private ImageSavePreset Get(Guid id) => ImageSaveFormats.Find(Presets, id);

        /// <summary>Replaces the list (the settings write) and refreshes what shows.</summary>
        private void Write(List<ImageSavePreset> presets, Guid? expand, bool rebuild = true)
        {
            _writing = true;
            try
            {
                _editor.ImageSavePresets = presets;
            }
            finally
            {
                _writing = false;
            }

            _bound = _editor.ImageSavePresets;
            if (rebuild)
                Rebuild(expand);
            UpdateIsDefault();
        }

        /// <summary>Replaces one preset with <paramref name="edit"/>'s copy of it, in place.</summary>
        private void Update(Guid id, Func<ImageSavePreset, ImageSavePreset> edit)
        {
            var list = Presets.ToList();
            var index = list.FindIndex(p => p?.Id == id);
            if (index < 0)
                return;

            var updated = edit(list[index]);
            if (updated == list[index])
                return;

            list[index] = updated;
            Write(list, expand: null, rebuild: false);
            _rows.FirstOrDefault(r => r.Id == id)?.RefreshHeader();
        }

        private void AddPreset()
        {
            var list = Presets.ToList();
            var preset = new ImageSavePreset { Name = "New preset", Format = ImageSaveFormat.WebP, Quality = 85 };
            list.Add(preset);
            Write(list, expand: preset.Id);
        }

        private void Duplicate(Guid id)
        {
            var list = Presets.ToList();
            var index = list.FindIndex(p => p?.Id == id);
            if (index < 0)
                return;

            var copy = list[index].Duplicate();
            list.Insert(index + 1, copy);
            Write(list, expand: copy.Id);
        }

        private void Delete(Guid id)
        {
            var list = Presets.ToList();
            if (list.Count <= 1)
                return; // the editor always has something to save with

            list.RemoveAll(p => p?.Id == id);
            // the two defaults fall back to the first preset on their own (SettingsEditor.Resolve*)
            Write(list, expand: null);
        }

        private void UpdateIsDefault() => IsDefault = SettingsReset.ValuesEqual(Presets, ImageSavePreset.CreateDefaults());

        private void Rebuild(Guid? expand)
        {
            _rows.Clear();
            _stack.Children.Clear();
            _bound = _editor.ImageSavePresets;

            foreach (var preset in Presets.Where(p => p != null))
            {
                var row = new PresetRow(this, preset.Id);
                if (_stack.Children.Count > 0)
                    row.Root.BorderThickness = new Thickness(0, 1, 0, 0);
                _rows.Add(row);
                _stack.Children.Add(row.Root);
            }

            if (expand is { } id && _rows.FirstOrDefault(r => r.Id == id) is { } open)
                open.SetExpanded(true);

            UpdateIsDefault();
        }

        private void OnRowExpanding(PresetRow row)
        {
            foreach (var other in _rows)
                if (!ReferenceEquals(other, row) && other.IsExpanded)
                    other.SetExpanded(false);
        }

        /// <summary>"WebP · quality 90 · 50% · up to 1 MB": what a preset does, in one line.</summary>
        public static string Summarize(ImageSavePreset preset)
        {
            var parts = new List<string> { ImageSaveFormats.Label(preset.Format) };
            if (preset.Format == ImageSaveFormat.WebP && preset.Lossless)
                parts.Add("lossless");
            else if (preset.IsLossy)
                parts.Add($"quality {preset.Quality}");

            if (preset.ScalePercent < 100)
                parts.Add($"{preset.ScalePercent}%");
            if (preset.MaxWidth > 0 && preset.MaxHeight > 0)
                parts.Add($"fits {preset.MaxWidth}×{preset.MaxHeight}");
            else if (preset.MaxWidth > 0)
                parts.Add($"at most {preset.MaxWidth} px wide");
            else if (preset.MaxHeight > 0)
                parts.Add($"at most {preset.MaxHeight} px tall");

            if (preset.MaxFileSizeKB > 0)
                parts.Add("up to " + (preset.MaxFileSizeKB >= 1024 && preset.MaxFileSizeKB % 1024 == 0
                    ? $"{preset.MaxFileSizeKB / 1024} MB"
                    : $"{preset.MaxFileSizeKB} KB"));

            if (!preset.KeepsTransparency)
                parts.Add("no transparency");

            return String.Join(" · ", parts);
        }

        /// <summary>
        /// One preset: a header (name, summary, chevron) and the form it opens into.
        /// </summary>
        private sealed class PresetRow
        {
            public Guid Id { get; }
            public Border Root { get; }
            public bool IsExpanded { get; private set; }

            private readonly ImageSavePresetsList _owner;
            private readonly TextBlock _title;
            private readonly TextBlock _summary;
            private readonly RotateTransform _chevronRotation = new();
            private readonly Border _body;

            public PresetRow(ImageSavePresetsList owner, Guid id)
            {
                _owner = owner;
                Id = id;

                _title = new TextBlock
                {
                    MinWidth = 130,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 12, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                _summary = new TextBlock
                {
                    Opacity = 0.65,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };

                var chevron = new PathIcon
                {
                    Width = 10,
                    Height = 10,
                    Opacity = 0.65,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    RenderTransform = _chevronRotation,
                };
                if (owner.TryFindResource("IconChevronDown", out var chevronGeometry) && chevronGeometry is Geometry cg)
                    chevron.Data = cg;

                var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
                headerGrid.Children.Add(_title);
                headerGrid.Children.Add(_summary);
                headerGrid.Children.Add(chevron);
                for (int i = 0; i < headerGrid.Children.Count; i++)
                    Grid.SetColumn(headerGrid.Children[i], i);

                var header = new Border
                {
                    Padding = new Thickness(14, 10, 14, 10),
                    MinHeight = 44,
                    Background = Brushes.Transparent,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Focusable = true,
                    Child = headerGrid,
                };
                IDisposable hover = null;
                header.PointerEntered += (_, _) => hover = header.Bind(Border.BackgroundProperty, header.GetResourceObservable("ButtonDefaultPointeroverBackground"));
                header.PointerExited += (_, _) =>
                {
                    hover?.Dispose();
                    header.Background = Brushes.Transparent;
                };
                header.PointerPressed += (_, e) =>
                {
                    if (e.GetCurrentPoint(header).Properties.IsLeftButtonPressed)
                        SetExpanded(!IsExpanded);
                };
                header.KeyDown += (_, e) =>
                {
                    if (e.Key is Key.Enter or Key.Space)
                    {
                        e.Handled = true;
                        SetExpanded(!IsExpanded);
                    }
                };

                _body = new Border { Padding = new Thickness(14, 2, 16, 16), IsVisible = false };

                var stack = new StackPanel();
                stack.Children.Add(header);
                stack.Children.Add(_body);
                Root = new Border { Child = stack };
                Root.Bind(Border.BorderBrushProperty, Root.GetResourceObservable("SemiColorBorder"));

                RefreshHeader();
                Avalonia.Automation.AutomationProperties.SetName(header, _title.Text);
            }

            private ImageSavePreset Preset => _owner.Get(Id);

            public void RefreshHeader()
            {
                if (Preset is not { } preset)
                    return;
                _title.Text = String.IsNullOrWhiteSpace(preset.Name) ? "Untitled" : preset.Name;
                _summary.Text = Summarize(preset);
            }

            public void SetExpanded(bool expanded)
            {
                if (expanded == IsExpanded)
                    return;

                IsExpanded = expanded;
                if (expanded)
                {
                    _owner.OnRowExpanding(this);
                    _body.Child = BuildForm();
                }
                else
                {
                    _body.Child = null;
                }

                _body.IsVisible = expanded;
                _chevronRotation.Angle = expanded ? 180 : 0;
            }

            private void Edit(Func<ImageSavePreset, ImageSavePreset> edit) => _owner.Update(Id, edit);

            // ---- the form ---------------------------------------------------------------------

            private Control BuildForm()
            {
                var preset = Preset;
                // the rows are spaced by a top margin, not RowSpacing: the grid spaces a row whose
                // controls are hidden too, so a PNG preset (no compression, quality or background)
                // showed a 24px hole under Format
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

                void AddRow(string label, Control editor, Func<ImageSavePreset, bool> visible = null, string hint = null)
                {
                    if (hint != null)
                    {
                        editor = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Children =
                            {
                                editor,
                                new TextBlock { Text = hint, Opacity = 0.65, FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                            },
                        };
                    }

                    var row = grid.RowDefinitions.Count;
                    grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                    var gap = row > 0 ? 8 : 0;
                    var text = new TextBlock
                    {
                        Text = label,
                        MinWidth = 110,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, gap, 16, 0),
                    };
                    editor.HorizontalAlignment = HorizontalAlignment.Left;
                    editor.Margin += new Thickness(0, gap, 0, 0);
                    Grid.SetRow(text, row);
                    Grid.SetRow(editor, row);
                    Grid.SetColumn(editor, 1);
                    grid.Children.Add(text);
                    grid.Children.Add(editor);

                    if (visible != null)
                    {
                        void Sync()
                        {
                            var shown = Preset is { } p && visible(p);
                            text.IsVisible = shown;
                            editor.IsVisible = shown;
                        }

                        _visibilityRules.Add(Sync);
                        Sync();
                    }
                }

                _visibilityRules.Clear();

                var name = new TextBox { Text = preset.Name, Width = 240 };
                name.TextChanged += (_, _) => Edit(p => p with { Name = name.Text ?? "" });
                AddRow("Name", name);

                var description = new TextBox { Text = preset.Description, Width = 360, TextWrapping = TextWrapping.Wrap };
                description.TextChanged += (_, _) => Edit(p => p with { Description = description.Text ?? "" });
                AddRow("Description", description);

                var format = new ComboBox
                {
                    Width = 160,
                    ItemsSource = Enum.GetValues<ImageSaveFormat>(),
                    SelectedItem = preset.Format,
                    ItemTemplate = new FuncDataTemplate<ImageSaveFormat>((f, _) => new TextBlock { Text = ImageSaveFormats.Label(f) }),
                };
                format.SelectionChanged += (_, _) =>
                {
                    if (format.SelectedItem is ImageSaveFormat f)
                        EditAndResync(p => p with { Format = f });
                };
                AddRow("Format", format);

                var lossless = new CheckBox { Content = "Lossless (keeps every pixel)", IsChecked = preset.Lossless };
                lossless.IsCheckedChanged += (_, _) => EditAndResync(p => p with { Lossless = lossless.IsChecked == true });
                AddRow("Compression", lossless, p => p.Format == ImageSaveFormat.WebP);

                var quality = new Slider { Minimum = 1, Maximum = 100, Width = 220, IsSnapToTickEnabled = true, TickFrequency = 1, Value = preset.Quality, VerticalAlignment = VerticalAlignment.Center };
                var qualityText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = 32, Margin = new Thickness(10, 0, 0, 0), Text = preset.Quality.ToString() };
                quality.ValueChanged += (_, _) =>
                {
                    var q = (int)Math.Round(quality.Value);
                    qualityText.Text = q.ToString();
                    Edit(p => p with { Quality = q });
                };
                AddRow("Quality", new StackPanel { Orientation = Orientation.Horizontal, Children = { quality, qualityText } }, p => p.IsLossy);

                // the units sit in the labels: a unit in the spinner's format would have to parse back
                AddRow("Scale (%)", Spinner(preset.ScalePercent, 1, 100, v => p => p with { ScalePercent = v }));
                AddRow("Max width (px)", Spinner(preset.MaxWidth, 0, 100_000, v => p => p with { MaxWidth = v }), hint: "0 for no limit");
                AddRow("Max height (px)", Spinner(preset.MaxHeight, 0, 100_000, v => p => p with { MaxHeight = v }), hint: "0 for no limit");
                AddRow("Max file size (KB)", Spinner(preset.MaxFileSizeKB, 0, 1_000_000, v => p => p with { MaxFileSizeKB = v }, step: 64),
                    hint: "0 for no limit. Over it, quality drops first, then the size.");

                var swatch = new Border
                {
                    Width = 28,
                    Height = 28,
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    Background = new SolidColorBrush(preset.JpegBackground),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Focusable = true,
                };
                swatch.Bind(Border.BorderBrushProperty, swatch.GetResourceObservable("SemiColorBorder"));
                async void PickBackground()
                {
                    if (Preset is not { } current)
                        return;
                    var color = await NiceDialog.ShowColorPromptAsync(swatch, current.JpegBackground);
                    swatch.Background = new SolidColorBrush(color);
                    Edit(p => p with { JpegBackground = color });
                }
                swatch.PointerPressed += (_, e) =>
                {
                    if (e.GetCurrentPoint(swatch).Properties.IsLeftButtonPressed)
                        PickBackground();
                };
                swatch.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter)
                    {
                        e.Handled = true;
                        PickBackground();
                    }
                };
                ToolTip.SetTip(swatch, "JPEG cannot store transparency; transparent pixels become this color");
                AddRow("Background", swatch, p => p.Format == ImageSaveFormat.Jpeg);

                var duplicate = new Button { Content = "Duplicate" };
                duplicate.Click += (_, _) => _owner.Duplicate(Id);
                var delete = new Button { Content = "Delete", IsEnabled = _owner.Presets.Count > 1, Margin = new Thickness(8, 0, 0, 0) };
                delete.Classes.Add("Danger");
                ToolTip.SetShowOnDisabled(delete, true);
                ToolTip.SetTip(delete, _owner.Presets.Count > 1 ? "Delete this preset" : "The editor needs at least one preset to save with");
                delete.Click += (_, _) => _owner.Delete(Id);

                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0), Children = { duplicate, delete } };
                AddRow("", buttons);

                return grid;
            }

            // fields shown only for some formats re-check after a format or lossless change
            private readonly List<Action> _visibilityRules = new();

            private void EditAndResync(Func<ImageSavePreset, ImageSavePreset> edit)
            {
                Edit(edit);
                foreach (var rule in _visibilityRules)
                    rule();
            }

            private Control Spinner(int value, int min, int max, Func<int, Func<ImageSavePreset, ImageSavePreset>> edit, double step = 1)
            {
                var spinner = new ScrollableUrsaSpinner
                {
                    Minimum = min,
                    Maximum = max,
                    Step = step,
                    Value = value,
                    FormatString = "0",
                    Width = 160,
                };
                spinner.PropertyChanged += (_, e) =>
                {
                    if (e.Property == ScrollableUrsaSpinner.ValueProperty && spinner.Value is { } v)
                        Edit(edit((int)Math.Clamp(Math.Round(v), min, max)));
                };
                return spinner;
            }
        }
    }
}
