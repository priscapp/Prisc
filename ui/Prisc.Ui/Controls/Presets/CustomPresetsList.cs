using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Prisc.Config.Presets;

namespace Prisc.UI.Controls.Presets
{
    /// <summary>
    /// The non-generic face of <see cref="CustomPresetsList{T}"/>, for the settings group's Reset
    /// (<c>SettingsGroupReset.AddCustom</c>), which watches <see cref="IsDefaultProperty"/>.
    /// </summary>
    public abstract class CustomPresetsList : Panel
    {
        public static readonly DirectProperty<CustomPresetsList, bool> IsDefaultProperty =
            AvaloniaProperty.RegisterDirect<CustomPresetsList, bool>(nameof(IsDefault), o => o.IsDefault);

        private bool _isDefault = true;

        /// <summary>True while there are no custom presets (the built-ins are not settings).</summary>
        public bool IsDefault
        {
            get => _isDefault;
            protected set => SetAndRaise(IsDefaultProperty, ref _isDefault, value);
        }

        /// <summary>Removes every custom preset, without asking: the caller is the section's header
        /// Reset, which has already confirmed.</summary>
        public abstract void ResetAll();

        /// <summary>The custom list was replaced from outside (a menu's delete, an options dialog's
        /// "save as a new preset"): the rows are rebuilt. The list's own writes are ignored.</summary>
        public abstract void OnCustomChanged();
    }

    /// <summary>
    /// One editor's presets as a settings list, the same control for the image editor's save
    /// presets and the video editor's render presets: the built-ins first, read-only, each with a
    /// Duplicate button that starts an editable copy; then the user's own, each opening in place
    /// (one at a time) into its name and the editor's fields (<see cref="IPresetFieldEditor{T}"/>),
    /// with Duplicate, Move and Delete. "Add preset" appends a new one.
    /// </summary>
    /// <remarks>
    /// <para>Every change goes through the preset kind (<see cref="CustomPresets"/>'s list
    /// operations, then <see cref="IPresetKind{T}.SetCustom"/>) and then <c>changed</c>, which saves
    /// the settings file: the video presets live in another settings section than the page's.
    /// Delete is <see cref="CustomPresets.Delete{T}"/>, the removal path the menus' delete buttons
    /// take too, so both clean up the same references.</para>
    /// <para>The name renames on commit (focus leaving the box, or Enter), not per keystroke, and
    /// never to a name another preset has (<see cref="CustomPresets.Rename{T}"/>). An empty name
    /// is allowed and shows as "Untitled".</para>
    /// <para>The rows hold only a preset's key and read the preset back from the kind each time.</para>
    /// </remarks>
    public sealed class CustomPresetsList<T> : CustomPresetsList where T : class
    {
        private const double LabelWidth = 110;

        private readonly IPresetKind<T> _kind;
        private readonly IPresetFieldEditor<T> _fields;
        private readonly Action _changed;
        private readonly Func<T, string> _builtInSummary;
        private readonly Func<T, string> _builtInTip;
        private readonly StackPanel _stack = new();
        private readonly List<Row> _rows = new();
        private bool _writing;
        private bool _rebuildPosted;

        /// <param name="kind">The editor's presets.</param>
        /// <param name="fields">The editor's fields, shown under the name of an open custom row.</param>
        /// <param name="changed">Called after every write (the settings window's save).</param>
        /// <param name="builtInSummary">A built-in row's one line; default
        /// <see cref="IPresetKind{T}.Summarize"/>.</param>
        /// <param name="builtInTip">A built-in row's tooltip (what it is for), or null.</param>
        public CustomPresetsList(IPresetKind<T> kind, IPresetFieldEditor<T> fields, Action changed,
            Func<T, string> builtInSummary = null, Func<T, string> builtInTip = null)
        {
            _kind = kind ?? throw new ArgumentNullException(nameof(kind));
            _fields = fields ?? throw new ArgumentNullException(nameof(fields));
            _changed = changed;
            _builtInSummary = builtInSummary ?? kind.Summarize;
            _builtInTip = builtInTip;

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
            add.Click += (_, _) =>
            {
                var list = CustomPresets.AddNew(_kind, out var added);
                Write(list, expand: _kind.IdOf(added));
            };

            Children.Add(new StackPanel { Children = { card, add } });

            // the rows are built on attach, where their icons resolve; the Reset needs this now
            UpdateIsDefault();
        }

        public override void ResetAll()
        {
            Mutate(() => CustomPresets.Clear(_kind));
            Rebuild(expand: null);
        }

        public override void OnCustomChanged()
        {
            if (_writing || _rebuildPosted)
                return;

            // posted: the change may arrive mid-way through another control's handler
            _rebuildPosted = true;
            Dispatcher.UIThread.Post(() =>
            {
                _rebuildPosted = false;
                Rebuild(ExpandedId);
            });
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);

            // rebuilt on every visit: an editor may have saved or deleted presets while the page
            // was away
            Rebuild(ExpandedId);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            // a name typed but not yet committed (the page switched with the box still focused)
            foreach (var row in _rows)
                row.CommitName();
            base.OnDetachedFromVisualTree(e);
        }

        private string ExpandedId => _rows.FirstOrDefault(r => r.IsExpanded)?.Id;

        private T Get(string id) => _kind.Custom.FirstOrDefault(p => KeyEquals(_kind.IdOf(p), id));

        private static bool KeyEquals(string a, string b) => String.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>A write through the kind, then the save; our own change is not an outside one.</summary>
        private void Mutate(Action write)
        {
            _writing = true;
            try
            {
                write();
            }
            finally
            {
                _writing = false;
            }

            _changed?.Invoke();
            UpdateIsDefault();
        }

        /// <summary>Replaces the custom list and refreshes what shows.</summary>
        private void Write(List<T> presets, string expand, bool rebuild = true)
        {
            Mutate(() => _kind.SetCustom(presets));
            if (rebuild)
                Rebuild(expand);
        }

        /// <summary>Replaces one custom preset with <paramref name="edit"/>'s copy of it, in place.</summary>
        private void Update(string id, Func<T, T> edit)
        {
            var list = _kind.Custom.ToList();
            var index = list.FindIndex(p => KeyEquals(_kind.IdOf(p), id));
            if (index < 0)
                return;

            var updated = edit(list[index]);
            if (updated == null || Equals(updated, list[index]))
                return;

            list[index] = updated;
            Write(list, expand: null, rebuild: false);
            _rows.FirstOrDefault(r => KeyEquals(r.Id, id))?.RefreshHeader();
        }

        private void Rename(string id, string name, out string applied)
        {
            var list = CustomPresets.Rename(_kind, id, name, out applied);
            if (applied == null || _kind.NameOf(Get(id)) == applied)
                return;

            Write(list, expand: null, rebuild: false);
            _rows.FirstOrDefault(r => KeyEquals(r.Id, id))?.RefreshHeader();
        }

        private void Duplicate(string id)
        {
            var list = CustomPresets.Duplicate(_kind, id, out var copy);
            if (copy != null)
                Write(list, expand: _kind.IdOf(copy));
        }

        private void Move(string id, int delta) => Write(CustomPresets.Move(_kind, id, delta), expand: id);

        private void Delete(string id)
        {
            Mutate(() => CustomPresets.Delete(_kind, id));
            Rebuild(expand: null);
        }

        private void UpdateIsDefault() => IsDefault = _kind.Custom.Count == 0;

        private void Rebuild(string expand)
        {
            _rows.Clear();
            _stack.Children.Clear();

            foreach (var preset in _kind.BuiltIns)
                Add(new Row(this, _kind.IdOf(preset), builtIn: true));

            var custom = _kind.Custom;
            foreach (var preset in custom)
            {
                // a custom preset that shadows a built-in's key is not listed (nor in the menus)
                if (!CustomPresets.IsBuiltIn(_kind, _kind.IdOf(preset)))
                    Add(new Row(this, _kind.IdOf(preset), builtIn: false));
            }

            if (expand != null && _rows.FirstOrDefault(r => !r.IsBuiltIn && KeyEquals(r.Id, expand)) is { } open)
                open.SetExpanded(true);

            UpdateIsDefault();

            void Add(Row row)
            {
                if (_stack.Children.Count > 0)
                    row.Root.BorderThickness = new Thickness(0, 1, 0, 0);
                _rows.Add(row);
                _stack.Children.Add(row.Root);
            }
        }

        private void OnRowExpanding(Row row)
        {
            foreach (var other in _rows)
                if (!ReferenceEquals(other, row) && other.IsExpanded)
                    other.SetExpanded(false);
        }

        /// <summary>
        /// One preset: a header (name, a "Built-in" tag, summary; a chevron for a custom preset, a
        /// Duplicate button for a built-in) and, for a custom preset, the form it opens into.
        /// </summary>
        private sealed class Row
        {
            public string Id { get; }
            public bool IsBuiltIn { get; }
            public Border Root { get; }
            public bool IsExpanded { get; private set; }

            private readonly CustomPresetsList<T> _owner;
            private readonly TextBlock _title;
            private readonly TextBlock _summary;
            private readonly Border _header;
            private readonly RotateTransform _chevronRotation = new();
            private readonly Border _body;
            private TextBox _nameBox;
            private Button _deleteButton;

            // the name CommitName last put in the box (or the one it opened with)
            private string _appliedName;

            public Row(CustomPresetsList<T> owner, string id, bool builtIn)
            {
                _owner = owner;
                Id = id;
                IsBuiltIn = builtIn;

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

                var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto") };
                headerGrid.Children.Add(_title);
                if (builtIn)
                    headerGrid.Children.Add(Tag("Built-in"));
                Grid.SetColumn(_summary, 2);
                headerGrid.Children.Add(_summary);

                _header = new Border
                {
                    Padding = new Thickness(14, 10, 14, 10),
                    MinHeight = 44,
                    Background = Brushes.Transparent,
                    Child = headerGrid,
                };

                if (builtIn)
                {
                    headerGrid.Children.Add(DuplicateButton());
                }
                else
                {
                    var chevron = new PathIcon
                    {
                        Width = 10,
                        Height = 10,
                        Opacity = 0.65,
                        // centred under a built-in row's Duplicate icon (14px, flush with the edge)
                        Margin = new Thickness(8, 0, 2, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        RenderTransform = _chevronRotation,
                    };
                    if (owner.TryFindResource("IconChevronDown", out var chevronGeometry) && chevronGeometry is Geometry cg)
                        chevron.Data = cg;
                    Grid.SetColumn(chevron, 3);
                    headerGrid.Children.Add(chevron);
                    MakeToggle(_header);
                }

                _body = new Border { Padding = new Thickness(14, 2, 16, 16), IsVisible = false };

                var stack = new StackPanel { Children = { _header, _body } };
                Root = new Border { Child = stack };
                Root.Bind(Border.BorderBrushProperty, Root.GetResourceObservable("SemiColorBorder"));

                RefreshHeader();
            }

            private T Preset => IsBuiltIn
                ? CustomPresets.Find(_owner._kind, Id)
                : _owner.Get(Id);

            private string Title => CustomPresets.DisplayName(Preset is { } p ? _owner._kind.NameOf(p) : null);

            public void RefreshHeader()
            {
                if (Preset is not { } preset)
                    return;

                _title.Text = Title;
                _summary.Text = IsBuiltIn ? _owner._builtInSummary(preset) : _owner._kind.Summarize(preset);
                AutomationProperties.SetName(_header, _title.Text);
                if (_deleteButton != null)
                    AutomationProperties.SetName(_deleteButton, $"Delete {_title.Text}");
                if (IsBuiltIn && _owner._builtInTip?.Invoke(preset) is { Length: > 0 } tip)
                    ToolTip.SetTip(_header, tip);
            }

            public void SetExpanded(bool expanded)
            {
                if (IsBuiltIn || expanded == IsExpanded)
                    return;

                if (!expanded)
                    CommitName();

                IsExpanded = expanded;
                if (expanded)
                {
                    _owner.OnRowExpanding(this);
                    _body.Child = BuildForm();
                }
                else
                {
                    _body.Child = null;
                    _nameBox = null;
                    _deleteButton = null;
                }

                _body.IsVisible = expanded;
                _chevronRotation.Angle = expanded ? 180 : 0;
            }

            /// <summary>Applies a name typed into the open row's box, if it differs.</summary>
            public void CommitName()
            {
                if (_nameBox == null || Preset is not { } preset)
                    return;

                var typed = _nameBox.Text ?? "";
                if (typed == _owner._kind.NameOf(preset))
                    return;

                _owner.Rename(Id, typed, out var applied);
                if (applied == null || _nameBox == null)
                    return;

                var clean = CustomPresets.CleanName(typed) ?? "";
                _appliedName = applied;
                _nameBox.Text = applied;
                if (_nameBox.Tag is TextBlock hint)
                    hint.IsVisible = applied != clean;
            }

            private void MakeToggle(Border header)
            {
                header.Cursor = new Cursor(StandardCursorType.Hand);
                header.Focusable = true;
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
            }

            private Control DuplicateButton()
            {
                var icon = new PathIcon { Width = 14, Height = 14 };
                if (_owner.TryFindResource("IconCopyDocument", out var geometry) && geometry is Geometry g)
                    icon.Data = g;

                var button = new Button
                {
                    Content = icon,
                    Padding = new Thickness(6, 4),
                    Margin = new Thickness(8, -4, -6, -4),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var app = Application.Current;
                if (app != null && app.TryGetResource("BorderlessButton", app.ActualThemeVariant, out var theme) && theme is ControlTheme borderless)
                    button.Theme = borderless;
                button.Classes.Add("Tertiary");
                Grid.SetColumn(button, 3);

                var name = Title;
                AutomationProperties.SetName(button, $"Duplicate {name}");
                ToolTip.SetTip(button, $"Duplicate {name} as a preset of your own, to change");
                button.Click += (_, e) =>
                {
                    e.Handled = true;
                    _owner.Duplicate(Id);
                };
                return button;
            }

            /// <summary>The "Built-in" tag beside a built-in's name.</summary>
            private static Control Tag(string text)
            {
                var tag = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1),
                    Margin = new Thickness(0, 0, 12, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = text, FontSize = 11, Opacity = 0.75 },
                };
                tag.Bind(Border.BorderBrushProperty, tag.GetResourceObservable("SemiColorBorder"));
                Grid.SetColumn(tag, 1);
                return tag;
            }

            // ---- the form ---------------------------------------------------------------------

            private Control BuildForm()
            {
                var preset = Preset;

                // the name, owned here rather than by the fields: it renames on commit and stays
                // unique, the same for every editor's presets
                _nameBox = new TextBox
                {
                    Text = preset == null ? "" : _owner._kind.NameOf(preset),
                    Width = 240,
                    MaxLength = 60,
                    PlaceholderText = CustomPresets.UntitledName,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                AutomationProperties.SetName(_nameBox, "Name");
                var renamed = new TextBlock
                {
                    Text = "Renamed: a preset with that name exists",
                    FontSize = 12,
                    Opacity = 0.65,
                    Margin = new Thickness(0, 4, 0, 0),
                    IsVisible = false,
                };
                _nameBox.Tag = renamed;
                var box = _nameBox;
                _appliedName = box.Text;
                // TextChanged is dispatcher-posted, so CommitName's own write arrives after it showed
                // the note: only a text other than the applied name is the user typing again
                box.TextChanged += (_, _) =>
                {
                    if (box.Text != _appliedName)
                        renamed.IsVisible = false;
                };
                box.LostFocus += (_, _) => CommitName();
                box.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter)
                    {
                        e.Handled = true;
                        CommitName();
                    }
                };

                var nameRow = new Grid
                {
                    ColumnDefinitions = { new(LabelWidth, GridUnitType.Pixel), new(1, GridUnitType.Star) },
                    Margin = new Thickness(0, 0, 0, 8),
                };
                nameRow.Children.Add(new TextBlock { Text = "Name", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
                var nameStack = new StackPanel { Children = { box, renamed } };
                Grid.SetColumn(nameStack, 1);
                nameRow.Children.Add(nameStack);

                var fields = _owner._fields.Build(() => Preset, edit => _owner.Update(Id, edit),
                    new PresetFieldOptions(LabelWidth: LabelWidth));

                var duplicate = new Button { Content = "Duplicate" };
                duplicate.Click += (_, _) => _owner.Duplicate(Id);

                var up = new Button { Content = "Move up", Margin = new Thickness(8, 0, 0, 0) };
                up.Classes.Add("Tertiary");
                up.Click += (_, _) => _owner.Move(Id, -1);
                var down = new Button { Content = "Move down", Margin = new Thickness(4, 0, 0, 0) };
                down.Classes.Add("Tertiary");
                down.Click += (_, _) => _owner.Move(Id, +1);
                var custom = _owner._kind.Custom;
                up.IsEnabled = custom.Count > 0 && !KeyEquals(_owner._kind.IdOf(custom[0]), Id);
                down.IsEnabled = custom.Count > 0 && !KeyEquals(_owner._kind.IdOf(custom[^1]), Id);

                var delete = new Button { Content = "Delete", Margin = new Thickness(8, 0, 0, 0) };
                delete.Classes.Add("Danger");
                ToolTip.SetTip(delete, "Delete this preset");
                // named after the preset; RefreshHeader keeps the name current across renames
                AutomationProperties.SetName(delete, $"Delete {Title}");
                _deleteButton = delete;
                delete.Click += (_, _) => _owner.Delete(Id);

                var buttons = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(LabelWidth, 14, 0, 0),
                    Children = { duplicate, up, down, delete },
                };
                return new StackPanel { Children = { nameRow, fields, buttons } };
            }
        }
    }
}
