using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Prisc.Drawing;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;
using Prisc.UI.Helpers;

namespace Prisc.UI.Controls
{
    /// <summary>
    /// A live view over <see cref="DrawingCanvas.GraphicsList"/> (top of the z-stack first).
    /// Rows are rebuilt wholesale — object counts are small and the collection deliberately
    /// exposes only coarse signals (StructureChanged + SelectedItems/Count PropertyChanged);
    /// per-graphic PropertyChanged subscriptions are unsafe because reorders drop them
    /// (RemoveAt calls DisconnectFromParent). Mutations go through the canvas's public
    /// panel seam (ToggleHidden/ToggleLocked/SetPanelSelection/MoveGraphicToIndex, and the *Effect
    /// methods for the effects of an image, which are listed under it) so every change is committed
    /// to undo history by the canvas itself.
    /// </summary>
    public partial class LayersPanel : UserControl, IRowReorderDragHost
    {
        private static readonly Dictionary<Type, string> _typeNameCache = new Dictionary<Type, string>();
        private static readonly SolidColorBrush _badgeBrush = new SolidColorBrush(Color.FromUInt32(0xFF666666));

        /// <summary>Which chrome the panel wears — set by the host from its chrome styles, exactly
        /// as ThemedSpinner.IsModern is. Everything it changes that a style can reach lives in
        /// LayersPanel.axaml; this property also drives the brushes the rows are built with in
        /// code, which a style cannot reach at all.</summary>
        public static readonly StyledProperty<bool> IsModernProperty =
            AvaloniaProperty.Register<LayersPanel, bool>(nameof(IsModern));

        public bool IsModern
        {
            get => GetValue(IsModernProperty);
            set => SetValue(IsModernProperty, value);
        }

        private DrawingCanvas _canvas;
        private GraphicCollection _collection;
        private bool _hooked;
        private bool _rebuildQueued;
        private ControlTheme _rowButtonTheme;

        /// <summary>The graphics of the current build, in display order (0 = top of the panel =
        /// front of the z-stack).</summary>
        private readonly List<GraphicBase> _rowGraphics = new List<GraphicBase>();

        /// <summary>What each row of <c>rowsHost</c> stands for: a graphic, or one of the effects of
        /// an image, which are listed under it. The reorder drag works in this space.</summary>
        private readonly List<(GraphicBase Graphic, ImageEffect Effect)> _rows = new List<(GraphicBase, ImageEffect)>();
        private readonly RowReorderDrag _drag;

        /// <summary>Where a shift-click range starts: the row last clicked without Shift. Held as
        /// the graphic rather than a row index so it survives rebuilds and reorders; a graphic
        /// that has since left the canvas just means there is no anchor.</summary>
        private GraphicBase _selectionAnchor;

        /// <summary>The selection as it stood right after the anchor click. A shift-click selects
        /// this plus the range, so earlier ctrl-picks survive and a second shift-click that shrinks
        /// the range drops the rows the first one added.</summary>
        private GraphicBase[] _anchorSelection = Array.Empty<GraphicBase>();

        public LayersPanel()
        {
            DataContext = this;
            InitializeComponent();
            dropIndicator.Background = new SolidColorBrush(AppStyles.AccentColor);
            _drag = new RowReorderDrag(this, rowsHost, dropIndicator, this);
            panelRoot.PointerPressed += OnEmptyAreaPressed;

            // The modern row brushes are theme resources resolved at build time, so a variant
            // change has to rebuild the rows rather than just repaint them.
            ActualThemeVariantChanged += (_, _) => ScheduleRebuild();

            Rebuild();
        }

        /// <summary>Binds the panel to a canvas. Re-attaching the same canvas is an idempotent
        /// refresh; attaching a different canvas detaches the previous one first.</summary>
        public void Attach(DrawingCanvas canvas)
        {
            if (ReferenceEquals(_canvas, canvas))
            {
                Rebuild();
                return;
            }

            Detach();
            _canvas = canvas;
            Hook();
            Rebuild();
        }

        /// <summary>Unhooks all canvas/collection events and empties the panel.</summary>
        public void Detach()
        {
            Unhook();
            _canvas = null;
            Rebuild();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            if (_canvas != null)
            {
                Hook();
                ScheduleRebuild();
            }
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            // leak guard: drop the event subscriptions but keep _canvas so a re-attach to the
            // visual tree (OnAttachedToVisualTree above) resumes without another Attach() call
            Unhook();
        }

        // ====================================================================
        // Event hookup
        // ====================================================================

        private void Hook()
        {
            if (_canvas == null || _hooked)
                return;

            // GraphicsList is a StyledProperty: RestoreState can swap the collection instance,
            // so watch the canvas property and re-hook the new collection when it does
            _canvas.PropertyChanged += OnCanvasPropertyChanged;
            // fires on every discrete history commit including undo/redo — this is the only
            // signal for field-only changes (Hidden/Locked round-trips via undo raise neither
            // StructureChanged nor a SelectedItems/Count PropertyChanged)
            _canvas.StateUpdated += OnCanvasStateUpdated;
            _canvas.EffectSelectionChanged += OnCanvasEffectSelectionChanged;
            HookCollection(_canvas.GraphicsList);
            _hooked = true;
        }

        private void Unhook()
        {
            if (!_hooked)
                return;

            _canvas.PropertyChanged -= OnCanvasPropertyChanged;
            _canvas.StateUpdated -= OnCanvasStateUpdated;
            _canvas.EffectSelectionChanged -= OnCanvasEffectSelectionChanged;
            UnhookCollection();
            _hooked = false;
        }

        private void HookCollection(GraphicCollection collection)
        {
            _collection = collection;
            if (_collection == null)
                return;

            _collection.StructureChanged += OnCollectionStructureChanged;
            _collection.PropertyChanged += OnCollectionPropertyChanged;
        }

        private void UnhookCollection()
        {
            if (_collection == null)
                return;

            _collection.StructureChanged -= OnCollectionStructureChanged;
            _collection.PropertyChanged -= OnCollectionPropertyChanged;
            _collection = null;
        }

        private void OnCanvasPropertyChanged(object sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == DrawingCanvas.GraphicsListProperty)
            {
                UnhookCollection();
                HookCollection(e.NewValue as GraphicCollection);
                ScheduleRebuild();
            }
        }

        private void OnCanvasStateUpdated(object sender, StateChangedEventArgs e) => ScheduleRebuild();

        private void OnCanvasEffectSelectionChanged(object sender, EventArgs e) => ScheduleRebuild();

        private void OnCollectionStructureChanged(object sender, EventArgs e) => ScheduleRebuild();

        private void OnCollectionPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(GraphicCollection.SelectedItems) || e.PropertyName == nameof(GraphicCollection.Count))
                ScheduleRebuild();
        }

        // ====================================================================
        // Rebuild
        // ====================================================================

        /// <summary>Coalesces the event storm of a single user action (a reorder raises
        /// StructureChanged twice plus SelectedItems/StateUpdated) into one rebuild per
        /// dispatcher batch. Also serves as the re-entrancy guard: panel-initiated mutations
        /// re-raise the same events, which just re-arm this one post.</summary>
        private void ScheduleRebuild()
        {
            if (_rebuildQueued)
                return;

            _rebuildQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (_rebuildQueued)
                    Rebuild();
            });
        }

        private void Rebuild()
        {
            _rebuildQueued = false;

            // a rebuild from elsewhere (undo, a canvas edit) destroys the row visuals the drag is
            // holding on to — end it before, not after, its indexes go stale
            _drag.Cancel();

            rowsHost.Children.Clear();
            _rowGraphics.Clear();
            _rows.Clear();

            var graphics = _canvas?.GraphicsList?.GetGraphicList(false);
            bool empty = graphics == null || graphics.Length == 0;
            emptyText.IsVisible = empty;
            if (empty)
                return;

            // reversed: index 0 is the back of the z-stack, the panel shows the top first
            for (int i = graphics.Length - 1; i >= 0; i--)
            {
                _rowGraphics.Add(graphics[i]);
                _rows.Add((graphics[i], null));
                rowsHost.Children.Add(BuildRow(graphics[i], displayIndex: _rows.Count - 1, draggable: graphics.Length > 1));

                if (graphics[i] is GraphicImage image)
                    AddEffectRows(image);
            }
        }

        /// <summary>The effects of an image, topmost first like everything else here.</summary>
        private void AddEffectRows(GraphicImage image)
        {
            var effects = image.Effects.Where(e => e.IsListed(image)).Reverse().ToArray();
            foreach (var effect in effects)
            {
                _rows.Add((image, effect));
                rowsHost.Children.Add(BuildEffectRow(image, effect, _rows.Count - 1, draggable: effects.Length > 1));
            }
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == IsModernProperty)
                ScheduleRebuild();
        }

        private Control BuildRow(GraphicBase g, int displayIndex, bool draggable)
        {
            var canvas = _canvas;

            // an image with one of its effects selected is not itself what the next edit is about
            bool selected = g.IsSelected && g is not GraphicImage { SelectedEffect: not null };

            var grid = BuildRowGrid(GetIconKey(g), GetDisplayName(g), g.Hidden, displayIndex, draggable, out var left);
            if (g is GraphicImage)
                left.Children.Add(BuildRasterBadge());

            // eye + lock toggles route through the canvas seam (each is one undo step). The seam
            // raises no coarse collection signal for an unselected graphic, so refresh explicitly.
            var eye = BuildRowButton(g.Hidden ? "IconEyeOff" : "IconEye", g.Hidden ? "Show" : "Hide", () =>
            {
                canvas.ToggleHidden(g);
                ScheduleRebuild();
            });
            Grid.SetColumn(eye, 2);
            grid.Children.Add(eye);

            var lockBtn = BuildRowButton(g.Locked ? "IconLock" : "IconLockOpen", g.Locked ? "Unlock" : "Lock", () =>
            {
                canvas.ToggleLocked(g);
                ScheduleRebuild();
            }, iconOpacity: g.Locked ? 1.0 : 0.6);
            Grid.SetColumn(lockBtn, 3);
            grid.Children.Add(lockBtn);

            if (selected)
            {
                // sole-select first so CommandDelete's "delete selected" semantics remove only
                // this row even when the canvas has a wider multi-selection
                var delete = BuildRowButton("IconDelete", "Delete", () =>
                {
                    canvas.SetPanelSelection(g, false);
                    ((ICommand)canvas.CommandDelete).Execute(null);
                });
                Grid.SetColumn(delete, 4);
                grid.Children.Add(delete);
            }

            var row = BuildRowBorder(grid, selected);
            row.PointerPressed += (s, e) =>
            {
                // row buttons mark their presses handled, so this only fires on the row itself
                if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
                    return;

                bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
                // a range click leaves the anchor put, so successive shift-clicks pivot around it
                if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) || !SelectRange(canvas, g, additive: ctrl))
                {
                    canvas.SetPanelSelection(g, additive: ctrl);
                    _selectionAnchor = g;
                    _anchorSelection = [.. canvas.GraphicsList.SelectedItems];
                }
                canvas.ClearEffectSelection(); // a range can end on the image that was already selected
                // reveal the row's graphic if the click just selected something off screen
                canvas.EnsureVisible(g);
            };
            row.ContextMenu = BuildContextMenu(() => canvas.SetPanelSelection(g, false));
            return row;
        }

        /// <summary>How far the rows of an image's effects are set in from the image's own.</summary>
        private const double EffectRowIndent = 16;

        private Control BuildEffectRow(GraphicImage image, ImageEffect effect, int displayIndex, bool draggable)
        {
            var canvas = _canvas;
            bool visible = effect.IsVisible(image);
            bool selected = image.IsSelected && image.SelectedEffect?.Id == effect.Id;

            var grid = BuildRowGrid(effect.IconKey, effect.DisplayName, !visible || image.Hidden, displayIndex, draggable, out _);
            grid.Margin = new Thickness(EffectRowIndent, 0, 0, 0);

            var eye = BuildRowButton(visible ? "IconEye" : "IconEyeOff", visible ? "Hide" : "Show", () =>
            {
                canvas.SetEffectVisible(image, effect.Id, !visible);
                ScheduleRebuild();
            });
            Grid.SetColumn(eye, 2);
            grid.Children.Add(eye);

            // an effect has no lock of its own; the empty cell keeps the eyes in one column
            var noLock = BuildRowButton("IconLockOpen", null, () => { }, iconOpacity: 0);
            noLock.IsEnabled = false;
            noLock.IsHitTestVisible = false;
            Grid.SetColumn(noLock, 3);
            grid.Children.Add(noLock);

            if (selected)
            {
                var delete = BuildRowButton("IconDelete", "Delete", () => canvas.DeleteEffect(image, effect.Id));
                Grid.SetColumn(delete, 4);
                grid.Children.Add(delete);
            }

            var row = BuildRowBorder(grid, selected);
            row.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
                    return;

                // one effect at a time, so Ctrl and Shift mean nothing here
                canvas.SelectEffect(image, effect.Id);
                _selectionAnchor = image;
                _anchorSelection = [image];
                canvas.EnsureVisible(image, effect.Id);
            };
            row.ContextMenu = BuildContextMenu(() => canvas.SelectEffect(image, effect.Id));
            return row;
        }

        /// <summary>The part every row shares: grip, icon and name, with columns left for the
        /// buttons.</summary>
        private Grid BuildRowGrid(string iconKey, string displayName, bool dimmed, int displayIndex, bool draggable, out DockPanel left)
        {
            // GlyphIcon, not Path + Stretch.Uniform — that leaves wide glyphs hanging above the
            // vertical center (see GlyphIcon)
            var icon = new GlyphIcon(FindIcon(iconKey), RowForeground)
            {
                Width = 14,
                Height = 14,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var name = new TextBlock
            {
                Text = displayName,
                FontSize = 12,
                Foreground = RowForeground,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            // DockPanel, not a horizontal StackPanel: a StackPanel measures its children with
            // unbounded width, so the name never trims and a long text body runs under the row
            // buttons. Docked left in turn, each child gets only what the ones before it left over.
            left = new DockPanel
            {
                LastChildFill = false,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = dimmed ? 0.55 : 1.0, // hidden rows are dimmed
            };
            left.Children.Add(icon);
            left.Children.Add(name);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto") };

            // drag grip, leftmost — the cell is reserved on every row so the names stay on one
            // left edge; the dots (and the drag) are only there when there is somewhere to go
            var grip = _drag.BuildGrip(displayIndex, draggable, GripBrush, GripHoverBrush,
                new Thickness(3, 2, 8, 2));
            grid.Children.Add(grip);

            Grid.SetColumn(left, 1);
            grid.Children.Add(left);
            return grid;
        }

        private static Border BuildRowBorder(Grid grid, bool selected)
        {
            var row = new Border { Child = grid };
            row.Classes.Add("layerRow");
            if (selected)
                row.Classes.Add("selected");
            return row;
        }

        /// <summary>A left click on the panel outside every row clears the selection, as a click on
        /// empty canvas does. Row presses bubble up here too (the row handler leaves them unhandled),
        /// so anything under a row is ignored.</summary>
        private void OnEmptyAreaPressed(object sender, PointerPressedEventArgs e)
        {
            if (_canvas == null || e.Handled || !e.GetCurrentPoint(panelRoot).Properties.IsLeftButtonPressed)
                return;

            for (var v = e.Source as Visual; v != null && v != panelRoot; v = v.GetVisualParent())
            {
                if (v is Border b && b.Classes.Contains("layerRow"))
                    return;
            }

            _canvas.UnselectAll();
            _selectionAnchor = null;
            _anchorSelection = Array.Empty<GraphicBase>();
        }

        /// <summary>Shift-click: selects every row between the anchor and <paramref name="target"/>,
        /// inclusive, in panel order, on top of the selection the anchor click left
        /// (<see cref="_anchorSelection"/>); Ctrl+Shift also keeps anything selected since. Returns
        /// false when there is no usable anchor, so the click falls back to an ordinary one.</summary>
        private bool SelectRange(DrawingCanvas canvas, GraphicBase target, bool additive)
        {
            int from = _selectionAnchor == null ? -1 : _rowGraphics.IndexOf(_selectionAnchor);
            int to = _rowGraphics.IndexOf(target);
            if (from < 0 || to < 0)
                return false;

            var range = _rowGraphics.GetRange(Math.Min(from, to), Math.Abs(to - from) + 1).ToArray();
            if (!additive)
                canvas.UnselectAllExcept([.. range, .. _anchorSelection]);
            foreach (var g in range)
                g.IsSelected = true;
            return true;
        }

        // ====================================================================
        // Reorder drag (RowReorderDrag host)
        // ====================================================================

        /// <summary>Grip dots at rest (the fixed dark editor palette, like the rest of this
        /// panel's chrome); hover brightens them to white.</summary>
        private static readonly SolidColorBrush _gripBrush = new SolidColorBrush(Color.FromRgb(215, 215, 218));
        private static readonly SolidColorBrush _gripHoverBrush = new SolidColorBrush(Colors.White);

        int IRowReorderDragHost.RowCount => rowsHost.Children.Count;

        (double Top, double Height) IRowReorderDragHost.RowExtent(int row)
        {
            var bounds = rowsHost.Children[row].Bounds;
            return (bounds.Top, bounds.Height);
        }

        /// <summary>A graphic may land anywhere in the list, an effect only among those of its own
        /// image.</summary>
        (int Start, int End) IRowReorderDragHost.SlotGroup(int row)
        {
            if (_rows[row].Effect == null)
                return (0, _rows.Count - 1);

            var image = _rows[row].Graphic;
            return (_rows.FindIndex(r => r.Graphic == image) + 1, _rows.FindLastIndex(r => r.Graphic == image));
        }

        /// <summary>A graphic cannot land between an image and its effects: such a slot goes to the
        /// nearer end of that block.</summary>
        int IRowReorderDragHost.SnapSlot(int row, int slot)
        {
            if (_rows[row].Effect != null || slot >= _rows.Count || _rows[slot].Effect == null)
                return slot;

            int above = slot, below = slot;
            while (_rows[above].Effect != null)
                above--;
            while (below < _rows.Count && _rows[below].Effect != null)
                below++;
            return slot - above <= below - slot ? above : below;
        }

        bool IRowReorderDragHost.CanBeginDrag => _canvas != null;

        void IRowReorderDragHost.SetRowLifted(int row, bool lifted)
        {
            // an image takes its effects along
            var image = _rows[row].Effect == null ? _rows[row].Graphic : null;
            for (int i = row; i < _rows.Count && (i == row || _rows[i].Graphic == image); i++)
                rowsHost.Children[i].Opacity = lifted ? 0.45 : 1;
        }

        void IRowReorderDragHost.Drop(int fromRow, int dropSlot)
        {
            var (graphic, effect) = _rows[fromRow];
            if (effect != null)
            {
                var targetRow = RowReorderMath.TargetRow(fromRow, dropSlot);
                if (targetRow == fromRow || _canvas == null)
                    return;

                // the effect takes the place of the one it lands on. By id: the list also holds
                // effects that have no row
                var image = (GraphicImage)graphic;
                var landsOn = _rows[targetRow].Effect.Id;
                _canvas.MoveEffectToIndex(image, effect.Id, image.Effects.TakeWhile(e => e.Id != landsOn).Count());
                ScheduleRebuild();
                return;
            }

            // display order is the reverse of the collection's z-order, so the display index flips
            // into a collection index; the mutation raises StructureChanged, which rebuilds this
            // whole panel (one undo step, committed by the canvas seam)
            var from = _rowGraphics.IndexOf(graphic);
            var target = RowReorderMath.TargetRow(from, _rows.Take(dropSlot).Count(r => r.Effect == null));
            if (target == from)
                return;

            _canvas?.MoveGraphicToIndex(graphic, _rowGraphics.Count - 1 - target);
        }

        // The Compact chrome is the hand-picked dark palette these rows have always used; the
        // modern one takes the theme's, so the panel is not a dark island in the light theme.
        // Resolved per build rather than cached: the variant can change under a live panel.
        private IBrush RowForeground => ThemeBrush("SemiColorText0", Brushes.White);

        // The grip is an affordance, not content: the palest text step at rest, one step up on
        // hover so it still answers the pointer.
        private IBrush GripBrush => ThemeBrush("SemiColorText3", _gripBrush);

        private IBrush GripHoverBrush => ThemeBrush("SemiColorText1", _gripHoverBrush);

        private IBrush ThemeBrush(string key, IBrush compact)
        {
            if (IsModern && this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush)
                return brush;

            return compact;
        }

        private Button BuildRowButton(string iconKey, string tip, Action action, double iconOpacity = 1.0)
        {
            _rowButtonTheme ??= RowIconButton.Theme;
            var button = new Button
            {
                Theme = _rowButtonTheme,
                Margin = new Thickness(1, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new GlyphIcon(FindIcon(iconKey), RowForeground)
                {
                    Width = 12,
                    Height = 12,
                    Opacity = iconOpacity,
                },
            };
            if (tip != null)
                ToolTip.SetTip(button, tip);
            button.Click += (s, e) => action();
            return button;
        }

        private static Border BuildRasterBadge()
        {
            return new Border
            {
                Background = _badgeBrush,
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(3, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "RASTER",
                    FontSize = 9,
                    Foreground = Brushes.White,
                },
            };
        }

        /// <param name="select">Selects what the row stands for.</param>
        private ContextMenu BuildContextMenu(Action select)
        {
            var canvas = _canvas;
            var menu = new ContextMenu();
            menu.Items.Add(CreateRowMenuItem(canvas.CommandMoveToFront, select));
            menu.Items.Add(CreateRowMenuItem(canvas.CommandMoveForward, select));
            menu.Items.Add(CreateRowMenuItem(canvas.CommandMoveBackward, select));
            menu.Items.Add(CreateRowMenuItem(canvas.CommandMoveToBack, select));
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateRowMenuItem(canvas.CommandDelete, select));
            return menu;
        }

        /// <summary>The canvas RelayCommands operate on "the selection", so the row's graphic or
        /// effect is made the sole selection before the command runs (matching the panel-click
        /// semantics).</summary>
        private MenuItem CreateRowMenuItem(RelayCommand command, Action select)
        {
            var item = new MenuItem { Header = command.Text?.Replace("_", "") };
            item.Click += (s, e) =>
            {
                if (_canvas == null)
                    return;

                select();
                ((ICommand)command).Execute(null);
            };
            return item;
        }

        // ====================================================================
        // Row content helpers
        // ====================================================================

        private Geometry FindIcon(string key)
        {
            if (this.TryFindResource(key, out var value) && value is Geometry geometry)
                return geometry;

            this.TryFindResource("IconToolPointer", out var fallback);
            return fallback as Geometry;
        }

        // exact/most-derived types first: GraphicCount derives from GraphicText,
        // GraphicImage/GraphicEllipse/GraphicFilledRectangle from GraphicRectangle, GraphicArrow
        // and GraphicMeasure from GraphicLine — pattern order is load-bearing. GraphicPath and
        // GraphicBrush derive from GraphicBase directly, and GraphicHighlighter from GraphicBrush.
        private static string GetIconKey(GraphicBase g) => g switch
        {
            GraphicCount => "IconToolNumericCount",
            GraphicText => "IconToolText",
            GraphicImage => "IconPhoto",
            GraphicPath => "IconToolPen",
            GraphicHighlighter => "IconToolHighlighter",
            GraphicBrush => "IconToolBrush",
            GraphicEllipse => "IconToolEllipse",
            GraphicFilledRectangle => "IconToolFilledRectangle",
            GraphicRectangle => "IconToolRectangle",
            GraphicArrow => "IconToolArrow",
            GraphicMeasure => "IconToolMeasure",
            GraphicLine => "IconToolLine",
            _ => "IconToolPointer",
        };

        private static string GetDisplayName(GraphicBase g)
        {
            var name = GetTypeDisplayName(g.GetType());

            // text-ish rows get a short quoted body preview (GraphicCount derives from GraphicText)
            if (g is GraphicText text && !string.IsNullOrWhiteSpace(text.Body))
            {
                var body = text.Body.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (body.Length > 12)
                    body = body.Substring(0, 12) + "…";
                name = name + " “" + body + "”";
            }

            return name;
        }

        private static string GetTypeDisplayName(Type type)
        {
            if (!_typeNameCache.TryGetValue(type, out var name))
            {
                var desc = type.GetCustomAttribute<GraphicDescAttribute>();
                name = desc != null ? desc.Name : type.Name;
                _typeNameCache[type] = name;
            }

            return name;
        }
    }
}
