using System;
using System.Globalization;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Prisc.Config;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;
using Prisc.Drawing.History;
using Prisc.Drawing.Rendering;
using Prisc.Drawing.Tools;
using Prisc.UI.Helpers;

namespace Prisc.Drawing
{
    public class DrawingCanvas : Canvas
    {
        // ====================================================================
        // Styled properties (decision table #2: hand-written, exact names/defaults,
        // TwoWay default binding mode where the WPF DependencyProperty declared it)
        // ====================================================================

        public static readonly StyledProperty<ToolType> ToolProperty =
            AvaloniaProperty.Register<DrawingCanvas, ToolType>(nameof(Tool));

        public static readonly StyledProperty<Color> ArtworkBackgroundProperty =
            AvaloniaProperty.Register<DrawingCanvas, Color>(nameof(ArtworkBackground));

        public static readonly StyledProperty<double> LineWidthProperty =
            AvaloniaProperty.Register<DrawingCanvas, double>(nameof(LineWidth), 3d, defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<Color> ObjectColorProperty =
            AvaloniaProperty.Register<DrawingCanvas, Color>(nameof(ObjectColor), defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<double> ObjectAngleProperty =
            AvaloniaProperty.Register<DrawingCanvas, double>(nameof(ObjectAngle), defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<Color> ObjectFillProperty =
            AvaloniaProperty.Register<DrawingCanvas, Color>(nameof(ObjectFill), defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<bool> ObjectFillAutoProperty =
            AvaloniaProperty.Register<DrawingCanvas, bool>(nameof(ObjectFillAuto), defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<double> ObjectScaleProperty =
            AvaloniaProperty.Register<DrawingCanvas, double>(nameof(ObjectScale), 1d, defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<bool> ObjectCursorVisibleProperty =
            AvaloniaProperty.Register<DrawingCanvas, bool>(nameof(ObjectCursorVisible), defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<Color> HandleColorProperty =
            AvaloniaProperty.Register<DrawingCanvas, Color>(nameof(HandleColor));

        public static readonly StyledProperty<string> TextFontFamilyNameProperty =
            AvaloniaProperty.Register<DrawingCanvas, string>(nameof(TextFontFamilyName), EditorFonts.Text, defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<FontStyle> TextFontStyleProperty =
            AvaloniaProperty.Register<DrawingCanvas, FontStyle>(nameof(TextFontStyle), FontStyle.Normal, defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<FontWeight> TextFontWeightProperty =
            AvaloniaProperty.Register<DrawingCanvas, FontWeight>(nameof(TextFontWeight), FontWeight.Normal, defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<FontStretch> TextFontStretchProperty =
            AvaloniaProperty.Register<DrawingCanvas, FontStretch>(nameof(TextFontStretch), FontStretch.Normal,
                                                                  defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<double> TextFontSizeProperty =
            AvaloniaProperty.Register<DrawingCanvas, double>(nameof(TextFontSize), EditorFonts.TextSize, defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<double> BlurRadiusProperty =
            AvaloniaProperty.Register<DrawingCanvas, double>(nameof(BlurRadius), 8d, defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<double> CornerRadiusProperty =
            AvaloniaProperty.Register<DrawingCanvas, double>(nameof(CornerRadius), 0d, defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<LineDashStyle> DashStyleProperty =
            AvaloniaProperty.Register<DrawingCanvas, LineDashStyle>(nameof(DashStyle), LineDashStyle.Solid,
                                                                    defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<ObscureMode> ObscureModeProperty =
            AvaloniaProperty.Register<DrawingCanvas, ObscureMode>(nameof(ObscureMode), ObscureMode.Mosaic,
                                                                  defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<double> FillToleranceProperty =
            AvaloniaProperty.Register<DrawingCanvas, double>(nameof(FillTolerance), SavedToolSettings.DefaultTolerance,
                                                             defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<bool> FillContiguousProperty =
            AvaloniaProperty.Register<DrawingCanvas, bool>(nameof(FillContiguous), true, defaultBindingMode: BindingMode.TwoWay);

        public static readonly StyledProperty<bool> IsPanningProperty =
            AvaloniaProperty.Register<DrawingCanvas, bool>(nameof(IsPanning));

        public static readonly StyledProperty<Point> ContentOffsetProperty =
            AvaloniaProperty.Register<DrawingCanvas, Point>(nameof(ContentOffset));

        public static readonly StyledProperty<double> ContentScaleProperty =
            AvaloniaProperty.Register<DrawingCanvas, double>(nameof(ContentScale), 1d);

        /// <summary>
        /// <see cref="ContentScale"/> as seen by UI zoom controls (the toolbar spinner): reads the
        /// same value, but writing it zooms about the viewport center instead of the top-left.
        /// </summary>
        public static readonly DirectProperty<DrawingCanvas, double> ViewportZoomProperty =
            AvaloniaProperty.RegisterDirect<DrawingCanvas, double>(nameof(ViewportZoom),
                o => o.ViewportZoom, (o, v) => o.ViewportZoom = v, 1d);

        public static readonly StyledProperty<GraphicCollection> GraphicsListProperty =
            AvaloniaProperty.Register<DrawingCanvas, GraphicCollection>(nameof(GraphicsList));

        public static readonly StyledProperty<Skill> SubjectSkillProperty =
            AvaloniaProperty.Register<DrawingCanvas, Skill>(nameof(SubjectSkill));

        public static readonly StyledProperty<string> SubjectTypeProperty =
            AvaloniaProperty.Register<DrawingCanvas, string>(nameof(SubjectType));

        public static readonly StyledProperty<bool> IsCanvasSubjectProperty =
            AvaloniaProperty.Register<DrawingCanvas, bool>(nameof(IsCanvasSubject));

        public static readonly StyledProperty<bool> HasStyleSubjectProperty =
            AvaloniaProperty.Register<DrawingCanvas, bool>(nameof(HasStyleSubject));

        public static readonly StyledProperty<bool> HasMeasureSubjectProperty =
            AvaloniaProperty.Register<DrawingCanvas, bool>(nameof(HasMeasureSubject));

        public static readonly StyledProperty<string> SubjectNameProperty =
            AvaloniaProperty.Register<DrawingCanvas, string>(nameof(SubjectName));

        public static readonly StyledProperty<bool> IsOverlayModeProperty =
            AvaloniaProperty.Register<DrawingCanvas, bool>(nameof(IsOverlayMode));

        public static readonly DirectProperty<DrawingCanvas, bool> IsToolLockedProperty =
            AvaloniaProperty.RegisterDirect<DrawingCanvas, bool>(nameof(IsToolLocked), o => o.IsToolLocked);

        public static readonly StyledProperty<ZoomSampling> ZoomSamplingProperty =
            AvaloniaProperty.Register<DrawingCanvas, ZoomSampling>(nameof(ZoomSampling));

        public ToolType Tool
        {
            get => GetValue(ToolProperty);
            set => SetValue(ToolProperty, value);
        }

        public Color ArtworkBackground
        {
            get => GetValue(ArtworkBackgroundProperty);
            set => SetValue(ArtworkBackgroundProperty, value);
        }

        /// <summary>How bitmaps are sampled when the zoom magnifies them (see
        /// <see cref="ApplyZoomSampling"/>).</summary>
        public ZoomSampling ZoomSampling
        {
            get => GetValue(ZoomSamplingProperty);
            set => SetValue(ZoomSamplingProperty, value);
        }

        public double LineWidth
        {
            get => GetValue(LineWidthProperty);
            set => SetValue(LineWidthProperty, value);
        }

        public Color ObjectColor
        {
            get => GetValue(ObjectColorProperty);
            set => SetValue(ObjectColorProperty, value);
        }

        public double ObjectAngle
        {
            get => GetValue(ObjectAngleProperty);
            set => SetValue(ObjectAngleProperty, value);
        }

        public Color ObjectFill
        {
            get => GetValue(ObjectFillProperty);
            set => SetValue(ObjectFillProperty, value);
        }

        public bool ObjectFillAuto
        {
            get => GetValue(ObjectFillAutoProperty);
            set => SetValue(ObjectFillAutoProperty, value);
        }

        public double ObjectScale
        {
            get => GetValue(ObjectScaleProperty);
            set => SetValue(ObjectScaleProperty, value);
        }

        public bool ObjectCursorVisible
        {
            get => GetValue(ObjectCursorVisibleProperty);
            set => SetValue(ObjectCursorVisibleProperty, value);
        }

        public Color HandleColor
        {
            get => GetValue(HandleColorProperty);
            set => SetValue(HandleColorProperty, value);
        }

        public string TextFontFamilyName
        {
            get => GetValue(TextFontFamilyNameProperty);
            set => SetValue(TextFontFamilyNameProperty, value);
        }

        public FontStyle TextFontStyle
        {
            get => GetValue(TextFontStyleProperty);
            set => SetValue(TextFontStyleProperty, value);
        }

        public FontWeight TextFontWeight
        {
            get => GetValue(TextFontWeightProperty);
            set => SetValue(TextFontWeightProperty, value);
        }

        public FontStretch TextFontStretch
        {
            get => GetValue(TextFontStretchProperty);
            set => SetValue(TextFontStretchProperty, value);
        }

        public double TextFontSize
        {
            get => GetValue(TextFontSizeProperty);
            set => SetValue(TextFontSizeProperty, value);
        }

        public double BlurRadius
        {
            get => GetValue(BlurRadiusProperty);
            set => SetValue(BlurRadiusProperty, value);
        }

        public double CornerRadius
        {
            get => GetValue(CornerRadiusProperty);
            set => SetValue(CornerRadiusProperty, value);
        }

        public LineDashStyle DashStyle
        {
            get => GetValue(DashStyleProperty);
            set => SetValue(DashStyleProperty, value);
        }

        /// <summary>Item source for the property bar's dash-style picker.</summary>
        public static readonly LineDashStyle[] DashStyleValues =
            (LineDashStyle[])Enum.GetValues(typeof(LineDashStyle));

        public ObscureMode ObscureMode
        {
            get => GetValue(ObscureModeProperty);
            set => SetValue(ObscureModeProperty, value);
        }

        /// <summary>Item source for the property-bar mode selector — XAML cannot enumerate an enum.</summary>
        public static ObscureMode[] ObscureModeValues { get; } = (ObscureMode[])Enum.GetValues(typeof(ObscureMode));

        /// <summary>The bucket fill's tolerance, in percent.</summary>
        public double FillTolerance
        {
            get => GetValue(FillToleranceProperty);
            set => SetValue(FillToleranceProperty, value);
        }

        public bool FillContiguous
        {
            get => GetValue(FillContiguousProperty);
            set => SetValue(FillContiguousProperty, value);
        }

        public bool IsPanning
        {
            get => GetValue(IsPanningProperty);
            set => SetValue(IsPanningProperty, value);
        }

        public Point ContentOffset
        {
            get => GetValue(ContentOffsetProperty);
            set => SetValue(ContentOffsetProperty, value);
        }

        public double ContentScale
        {
            get => GetValue(ContentScaleProperty);
            set => SetValue(ContentScaleProperty, value);
        }

        public double ViewportZoom
        {
            get => ContentScale;
            set => ZoomCentered(value);
        }

        public GraphicCollection GraphicsList
        {
            get => GetValue(GraphicsListProperty);
            set => SetValue(GraphicsListProperty, value);
        }

        public Skill SubjectSkill
        {
            get => GetValue(SubjectSkillProperty);
            private set => SetValue(SubjectSkillProperty, value);
        }

        public string SubjectType
        {
            get => GetValue(SubjectTypeProperty);
            private set => SetValue(SubjectTypeProperty, value);
        }

        /// <summary>
        /// True while the active tool works on the canvas itself — pan or pointer — rather than
        /// drawing into it. Separate from <see cref="SubjectSkill"/> because that describes what is
        /// SELECTED, and the canvas-level rows (zoom, canvas colour) belong to the tool: they stay
        /// put while the pointer moves from one object to another, and are gone the moment a
        /// drawing tool is picked up.
        /// </summary>
        public bool IsCanvasSubject
        {
            get => GetValue(IsCanvasSubjectProperty);
            private set => SetValue(IsCanvasSubjectProperty, value);
        }

        /// <summary>
        /// True while the property bar describes exactly one selected graphic that carries a
        /// style (color, stroke, font...) and that a tool draws — the subject of <see cref="CopyStyleToSimilar"/> and
        /// <see cref="CopyStyleToSettings"/>.
        /// </summary>
        public bool HasStyleSubject
        {
            get => GetValue(HasStyleSubjectProperty);
            private set => SetValue(HasStyleSubjectProperty, value);
        }

        /// <summary>True while the property bar describes exactly one selected measure — the
        /// reference line the measure units are calibrated from.</summary>
        public bool HasMeasureSubject
        {
            get => GetValue(HasMeasureSubjectProperty);
            private set => SetValue(HasMeasureSubjectProperty, value);
        }

        /// <summary>The unit every measure on this canvas reads in (see <see cref="SetMeasureUnits"/>).</summary>
        public MeasureUnitService MeasureUnits { get; } = new MeasureUnitService();

        public string SubjectName
        {
            get => GetValue(SubjectNameProperty);
            private set => SetValue(SubjectNameProperty, value);
        }

        /// <summary>
        /// The draw-on-screen overlay (default false; the editor never sets it). Every behaviour
        /// difference from the editor is gated on this one flag: the clickable surface is
        /// transparent but still hit-testable, the view is fixed at 1:1 with the screen
        /// (canvas units are DIPs, no pan, no wheel zoom), a double-click goes to a drawing tool like
        /// a single click, a right press is ignored (the overlay host handles it), tools stay sticky
        /// and leave nothing selected after a gesture, and a press that ends a text edit only
        /// commits the text.
        /// </summary>
        public bool IsOverlayMode
        {
            get => GetValue(IsOverlayModeProperty);
            set => SetValue(IsOverlayModeProperty, value);
        }

        /// <summary>
        /// The active tool is locked: it stays active after a gesture, leaving nothing selected, so
        /// the next press draws again. Starts at the tool's saved <see cref="SavedToolSettings.Locked"/>
        /// each time a tool becomes active and is toggled from there (<see cref="ToggleToolLock"/>)
        /// without being saved. Always false for a tool that cannot be locked and in overlay mode,
        /// where every tool is sticky anyway.
        /// </summary>
        public bool IsToolLocked
        {
            get => _isToolLocked;
            private set => SetAndRaise(IsToolLockedProperty, ref _isToolLocked, value);
        }

        // ====================================================================
        // Public surface
        // ====================================================================

        public GraphicBase this[int index]
        {
            get
            {
                if (index >= 0 && index < Count)
                    return GraphicsList[index];
                return null;
            }
        }

        public int SelectedCount => GraphicsList.SelectedItems.Length;

        public int Count => GraphicsList.Count;

        public event EventHandler<StateChangedEventArgs> StateUpdated;

        /// <summary>
        /// Raised once per non-empty history step appended by a user action — never for a merge
        /// into the current step, an undo or a redo. Cheap (no serialization): the overlay's
        /// cross-canvas undo history records on this rather than subscribing to
        /// <see cref="StateUpdated"/>.
        /// </summary>
        public event EventHandler HistoryAppended;

        /// <summary>True while a tool drag operation is in progress (EditorWindow guards on this).</summary>
        public bool IsToolDragActive => _isToolMouseDown;

        /// <summary>True while the text tool's in-place TextBox is open on a graphic.</summary>
        public bool IsTextEditing { get; private set; }

        /// <summary>Raised when <see cref="IsTextEditing"/> changes.</summary>
        public event EventHandler TextEditingChanged;

        /// <summary>The effect selected within the one selected image, or null. The image itself stays
        /// selected; anything that would select another graphic, or a second one, ends it.</summary>
        public ImageEffect SelectedEffect => EffectOwner?.SelectedEffect;

        private GraphicImage EffectOwner => GraphicsList?.SelectedItems is { Length: 1 } sel ? sel[0] as GraphicImage : null;

        /// <summary>Raised when another effect, or none, becomes the <see cref="SelectedEffect"/>.</summary>
        public event EventHandler EffectSelectionChanged;

        /// <summary>Raised when a bucket fill could not be made because its mask could not be saved.</summary>
        public event EventHandler FillFailed;

        /// <summary>
        /// Where the tool skills bind their settings (color, line width, font...). Null means the
        /// editor's persisted <c>SettingsRoot.Current.Editor.GetToolSettings</c>; the overlay
        /// supplies its own per-session dictionary so the editor's preferences are never read or
        /// written by it.
        /// </summary>
        public Func<ToolType, SavedToolSettings> ToolSettingsResolver { get; set; }

        public RelayCommand CommandSelectAll { get; }
        public RelayCommand CommandUnselectAll { get; }
        public RelayCommand CommandDelete { get; }
        public RelayCommand CommandDeleteAll { get; }
        public RelayCommand CommandMoveToFront { get; }
        public RelayCommand CommandMoveToBack { get; }
        public RelayCommand CommandMoveForward { get; }
        public RelayCommand CommandMoveBackward { get; }
        public RelayCommand CommandResetRotation { get; }
        public RelayCommand CommandLock { get; }
        public RelayCommand CommandUnlock { get; }
        public RelayCommand CommandUndo { get; }
        public RelayCommand CommandRedo { get; }
        public RelayCommand CommandZoomPanAuto { get; }
        public RelayCommand CommandZoomPanActualSize { get; }
        public RelayCommand CommandZoomReset { get; }
        public RelayCommand CommandZoomIn { get; }
        public RelayCommand CommandZoomOut { get; }
        public RelayCommand CommandCropImage { get; }

        internal ToolPointer ToolPointer { get; }
        internal ToolText ToolText { get; }
        internal ToolPen ToolPen { get; }
        internal ToolBrush ToolBrush { get; }
        internal ToolEraser ToolEraser { get; }

        private ToolDesc CurrentTool;

        private readonly Dictionary<ToolType, ToolDesc> _toolStore;
        private readonly CheckeredBackground _clickable;
        private readonly ArtworkView _artworkView;
        private readonly UndoManager _undoManager;
        private readonly RelayCommand[] _allCommands;
        private bool _isToolMouseDown;
        private bool _isAutoFit;

        // the lock of the active tool, and the saved setting it was last taken from: only a change
        // of that setting overrides a lock toggled by hand (see SyncSavedToolLock)
        private bool _isToolLocked;
        private bool _savedToolLock;

        // pointer / capture state (decision table #5/#6/#8)
        private IPointer _capturedPointer;
        private PointerState? _lastPointerState;

        // The cached pointer position for synthetic replays, kept in ROOT-WINDOW space rather than
        // canvas space. A replay resolves it back through the CURRENT canvas transform, so a
        // transform change between caching and replaying (Ctrl+0..3 recenter, or a window resize
        // shifting ContentOffset) can no longer manufacture a delta out of the epoch mismatch and
        // teleport the dragged geometry — the same reason ToolPointer keeps its own drag
        // bookkeeping in root space.
        private Point? _lastPointerRoot;

        // guards the synthetic move replay against key auto-repeat (see OnKeyDown)
        private bool _shiftReplayed;

        // whether a text edit was open when the current press started (see OnPreviewPointerPressed)
        private bool _textEditingAtPress;

        // SyncObjectState bindings (decision table #11/#12)
        private readonly List<IDisposable> _skillBindings = new List<IDisposable>();
        // a binding holds its source weakly and nothing else refers to these: without the list one is
        // collected while in use, and the property bar's edits are lost
        private readonly List<EffectSettingSource> _effectSettingSources = new List<EffectSettingSource>();
        private readonly HashSet<string> _boundGraphicProps = new HashSet<string>();
        private GraphicBase _boundGraphic;
        private bool _syncingState;
        private bool _documentDirtySinceCommit;

        // persistence boundary (final-design §B.6): immediate StateUpdated for discrete history
        // actions, 150ms trailing-edge debounce for merge-in-place rewrites (the scrub path)
        private readonly AutosaveThrottle _autosaveThrottle;

        // SyncObjectState inputs-changed early-out (final-design §B.6): the rebind (dispose +
        // recreate every skill binding) only runs when what it depends on actually changed —
        // history raises StateChanged once per merged scrub step, and rebinding per pointer
        // event was part of the R2 storm. SelectedItems identity is a valid input because the
        // collection keeps the same array instance when membership+order are unchanged.
        private GraphicBase[] _lastSyncSelection;
        private string _lastSyncEffectId;
        private ToolType _lastSyncTool;
        private bool _lastSyncPanning;
        private bool _syncStateForced = true; // force the first run + after undo/redo/restore

        // what EffectSelectionChanged was last raised for
        private GraphicImage _lastEffectOwner;
        private string _lastEffectId;

        private ScaleTransform _scaleTransform2;
        private TranslateTransform _translateTransform;

        private record struct ToolDesc(string Name, ToolBase Instance, Type ObjectType = null, Skill Skills = Skill.None);

        /// <summary>What each tool draws, and any skills it has beyond that graphic's own. The one
        /// source for both the tool store and <see cref="GetToolSettingSkills"/>, so the settings
        /// window offers a tool exactly the fields its property bar does. Tools missing here
        /// (panning, the eraser) draw nothing and have no settings.</summary>
        private static readonly Dictionary<ToolType, (Type ObjectType, Skill Skills)> ToolKinds = new()
        {
            [ToolType.Pointer] = (null, Skill.CanvasBackground),
            [ToolType.Rectangle] = (typeof(GraphicRectangle), Skill.None),
            [ToolType.FilledRectangle] = (typeof(GraphicFilledRectangle), Skill.None),
            [ToolType.Ellipse] = (typeof(GraphicEllipse), Skill.None),
            [ToolType.Line] = (typeof(GraphicLine), Skill.None),
            [ToolType.Arrow] = (typeof(GraphicArrow), Skill.None),
            [ToolType.Pen] = (typeof(GraphicPath), Skill.None),
            [ToolType.Brush] = (typeof(GraphicBrush), Skill.None),
            [ToolType.Highlighter] = (typeof(GraphicHighlighter), Skill.None),
            [ToolType.Text] = (typeof(GraphicText), Skill.AutoFill),
            [ToolType.StickyNote] = (typeof(GraphicStickyNote), Skill.None),
            [ToolType.Count] = (typeof(GraphicCount), Skill.None),
            [ToolType.Pixelate] = (null, Skill.BlurRadius | Skill.ObscureMode),
            [ToolType.BucketFill] = (null, Skill.Color | Skill.Tolerance | Skill.Contiguous),
            [ToolType.Measure] = (typeof(GraphicMeasure), Skill.None),
        };

        /// <summary>The skills the property bar shows while <paramref name="tool"/> is in hand with
        /// nothing selected: those of the graphic it draws plus its own, less the angle (a tool
        /// cannot preset one). Each binds to a <see cref="SavedToolSettings"/> property, except
        /// the pointer's canvas background.</summary>
        public static Skill GetToolSettingSkills(ToolType tool)
        {
            var kind = ToolKinds.GetValueOrDefault(tool);
            return ToolSettingSkills(kind.ObjectType, kind.Skills);
        }

        private static Skill ToolSettingSkills(Type objectType, Skill toolSkills)
        {
            var skills = toolSkills;
            if (objectType?.GetCustomAttribute<GraphicDescAttribute>() is { } attr)
                skills |= attr.Skills;

            // we do not allow the angle to be set in the tool.
            return skills & ~Skill.Angle;
        }

        public DrawingCanvas()
        {
            Focusable = true; // to handle keyboard messages

            // ...but not a tab stop. The canvas is the document surface, not a widget: it takes
            // focus from a click or from the editor handing it back, and Tab belongs to the
            // toolbar. It was also the one stop whose focus ring was nonsense — the theme adorns
            // the whole control, and the border draws through the canvas's own zoom/pan transform,
            // so it landed out in the artwork rather than on the viewport edge. No ring either
            // way; a local value outranks the theme's setter.
            IsTabStop = false;
            FocusAdorner = null;

            UseLayoutRounding = false;

            InitializeZoom();

            // visual tree order (bottom→top, final-design §A.1): _clickable (Children[0] →
            // VisualChildren[0], the ONLY hit-testable surface), _artworkView (VisualChildren[1],
            // the whole document in one SceneRenderer pass), then any remaining Children (e.g.
            // ToolText's TextBox overlay) appended at the end so they render above the artwork.
            _clickable = new CheckeredBackground();
            Children.Add(_clickable);

            _artworkView = new ArtworkView(this);
            VisualChildren.Add(_artworkView);

            MeasureUnits.Changed += OnMeasureUnitsChanged;
            GraphicsList = new GraphicCollection(this);

            // create array of drawing tools
            ToolPointer = new ToolPointer();
            ToolText = new ToolText();
            ToolPen = new ToolPen();
            ToolBrush = new ToolBrush();
            ToolEraser = new ToolEraser();

            // the create lambdas close over this canvas, so a new graphic starts out with the
            // property-bar values for every skill its type declares
            var toolRectangle = new ToolDraggable<GraphicRectangle>(
                () => CursorResources.Rect,
                point => new GraphicRectangle(ObjectColor, LineWidth, new Rect(point, new Size(1, 1)))
                {
                    CornerRadius = CornerRadius,
                    DashStyle = DashStyle,
                },
                (point, g) => g.MoveHandleTo(point, 5),
                snapMode: SnapMode.Diagonal);

            var toolFilledRectangle = new ToolDraggable<GraphicFilledRectangle>(
                () => CursorResources.Rect,
                point => new GraphicFilledRectangle(ObjectColor, new Rect(point, new Size(1, 1)))
                {
                    CornerRadius = CornerRadius,
                },
                (point, g) => g.MoveHandleTo(point, 5),
                snapMode: SnapMode.Diagonal);

            var toolEllipse = new ToolDraggable<GraphicEllipse>(
                () => CursorResources.Ellipse,
                point => new GraphicEllipse(ObjectColor, LineWidth, new Rect(point, new Size(1, 1)))
                {
                    DashStyle = DashStyle,
                },
                (point, g) => g.MoveHandleTo(point, 5),
                snapMode: SnapMode.Diagonal);

            var toolLine = new ToolDraggable<GraphicLine>(
                () => CursorResources.Line,
                point => new GraphicLine(ObjectColor, LineWidth, point, point)
                {
                    DashStyle = DashStyle,
                },
                (point, g) => g.MoveHandleTo(point, 2),
                snapMode: SnapMode.All);

            var toolArrow = new ToolDraggable<GraphicArrow>(
                () => CursorResources.Arrow,
                point => new GraphicArrow(ObjectColor, LineWidth, point, point)
                {
                    DashStyle = DashStyle,
                },
                (point, g) => g.MoveHandleTo(point, 2),
                snapMode: SnapMode.All);

            var toolMeasure = new ToolDraggable<GraphicMeasure>(
                () => CursorResources.Measure,
                point => new GraphicMeasure(ObjectColor, LineWidth, point, point, ObjectScale),
                (point, g) => g.MoveHandleTo(point, 2),
                snapMode: SnapMode.All);

            ToolDesc Desc(ToolType tool, string name, ToolBase instance)
            {
                var kind = ToolKinds.GetValueOrDefault(tool);
                return new ToolDesc(name, instance, kind.ObjectType, kind.Skills);
            }

            _toolStore = new Dictionary<ToolType, ToolDesc>();
            _toolStore[ToolType.None] = Desc(ToolType.None, "Panning", new ToolPanning());
            _toolStore[ToolType.Pointer] = Desc(ToolType.Pointer, "Pointer", ToolPointer);
            _toolStore[ToolType.Rectangle] = Desc(ToolType.Rectangle, "Rectangle", toolRectangle);
            _toolStore[ToolType.FilledRectangle] = Desc(ToolType.FilledRectangle, "Filled Rectangle", toolFilledRectangle);
            _toolStore[ToolType.Ellipse] = Desc(ToolType.Ellipse, "Ellipse", toolEllipse);
            _toolStore[ToolType.Line] = Desc(ToolType.Line, "Line", toolLine);
            _toolStore[ToolType.Arrow] = Desc(ToolType.Arrow, "Arrow", toolArrow);
            // no entry for ToolType.PolyLine: the legacy pencil is gone (the pen and the brush
            // replaced it); the enum member only survives so saved toolbar orders still parse
            _toolStore[ToolType.Pen] = Desc(ToolType.Pen, "Pen", ToolPen);
            _toolStore[ToolType.Brush] = Desc(ToolType.Brush, "Brush", ToolBrush);
            _toolStore[ToolType.Highlighter] = Desc(ToolType.Highlighter, "Highlighter", new ToolHighlighter());
            _toolStore[ToolType.Text] = Desc(ToolType.Text, "Text", ToolText);
            _toolStore[ToolType.StickyNote] = Desc(ToolType.StickyNote, "Sticky Note", new ToolStickyNote());
            _toolStore[ToolType.Count] = Desc(ToolType.Count, "Step Count", new ToolCount());
            _toolStore[ToolType.Pixelate] = Desc(ToolType.Pixelate, "Pixelate", new ToolPixelate());
            _toolStore[ToolType.BucketFill] = Desc(ToolType.BucketFill, "Bucket Fill", new ToolBucketFill());
            _toolStore[ToolType.Measure] = Desc(ToolType.Measure, "Measure", toolMeasure);
            // overlay-only (not in the editor's toolbar or ToolRegistry): no object type and no
            // skills, so SyncObjectState never creates a settings entry for it
            _toolStore[ToolType.Eraser] = Desc(ToolType.Eraser, "Eraser", ToolEraser);

            _autosaveThrottle = new AutosaveThrottle(this);
            _undoManager = new UndoManager(this);
            _undoManager.StateChanged += UndoManagerStateChanged;

            AddHandler(PointerPressedEvent, OnPreviewPointerPressed, RoutingStrategies.Tunnel);

            double parseDoubleOrDefault(object obj, double def)
            {
                if (obj == null) return def;
                if (obj is string str)
                    if (double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var i))
                        return i;
                try { return Convert.ToDouble(obj, CultureInfo.InvariantCulture); }
                catch { return def; }
            }

            CommandSelectAll = new RelayCommand()
            {
                Executed = (obj) => SelectAll(),
                CanExecute = (obj) => Count > 0,
                Text = "_Select all",
                Gesture = new SimpleKeyGesture(Key.A, KeyModifiers.Control),
            };
            CommandUnselectAll = new RelayCommand()
            {
                Executed = (obj) => CancelCurrentOperation(), // this resets the tool, unselects all, etc
                CanExecute = (obj) => SelectedCount > 0,
                Text = "Unselect all",
                Gesture = new SimpleKeyGesture(Key.Escape),
            };
            CommandDelete = new RelayCommand()
            {
                Executed = (obj) => Delete(),
                CanExecute = (obj) => SelectedCount > 0,
                Text = "_Delete",
                Gesture = new SimpleKeyGesture(Key.Delete),
            };
            CommandDeleteAll = new RelayCommand()
            {
                Executed = (obj) => DeleteAll(),
                CanExecute = (obj) => Count > 0,
                Text = "Delete all",
            };
            CommandMoveToFront = new RelayCommand()
            {
                Executed = (obj) => MoveToFront(),
                CanExecute = (obj) => SelectedCount > 0,
                Text = "Move to front",
                Gesture = new SimpleKeyGesture(Key.Home),
            };
            CommandMoveToBack = new RelayCommand()
            {
                Executed = (obj) => MoveToBack(),
                CanExecute = (obj) => SelectedCount > 0,
                Text = "Move to back",
                Gesture = new SimpleKeyGesture(Key.End),
            };
            CommandMoveForward = new RelayCommand()
            {
                Executed = (obj) => MoveForward(),
                CanExecute = (obj) => SelectedCount > 0,
                Text = "Move forward",
                Gesture = new SimpleKeyGesture(Key.Home, KeyModifiers.Control),
            };
            CommandMoveBackward = new RelayCommand()
            {
                Executed = (obj) => MoveBackward(),
                CanExecute = (obj) => SelectedCount > 0,
                Text = "Move backward",
                Gesture = new SimpleKeyGesture(Key.End, KeyModifiers.Control),
            };
            CommandResetRotation = new RelayCommand()
            {
                Executed = (obj) => ResetRotation(),
                CanExecute = (obj) => SelectedCount > 0,
                Text = "Reset rotation",
            };
            CommandLock = new RelayCommand()
            {
                Executed = (obj) => SetSelectionLocked(true),
                CanExecute = (obj) => GraphicsList.SelectedItems.Any(g => !g.Locked),
                Text = "Lock",
            };
            CommandUnlock = new RelayCommand()
            {
                Executed = (obj) => SetSelectionLocked(false),
                CanExecute = (obj) => GraphicsList.SelectedItems.Any(g => g.Locked),
                Text = "Unlock",
            };
            CommandZoomPanAuto = new RelayCommand()
            {
                Executed = (obj) => ZoomPanAuto(),
                CanExecute = (obj) => Count > 0,
                Text = "Zoom to fit content",
                GestureText = OperatingSystem.IsMacOS() ? "Cmd+0" : "Ctrl+0",
            };
            CommandZoomPanActualSize = new RelayCommand()
            {
                Executed = (obj) => ZoomPanActualSize(parseDoubleOrDefault(obj, 1)),
                CanExecute = (obj) => Count > 0,
                Text = "Zoom to actual size",
                GestureText = OperatingSystem.IsMacOS() ? "Cmd+1" : "Ctrl+1",
            };
            CommandZoomReset = new RelayCommand()
            {
                Executed = (obj) => ZoomReset(),
                Text = "Reset zoom",
            };
            CommandZoomIn = new RelayCommand()
            {
                Executed = (obj) => ZoomStepCentered(1),
                CanExecute = (obj) => NextZoomStop(1) != 0,
                Text = "Zoom in",
                GestureText = OperatingSystem.IsMacOS() ? "Cmd+=" : "Ctrl+=",
            };
            CommandZoomOut = new RelayCommand()
            {
                Executed = (obj) => ZoomStepCentered(-1),
                CanExecute = (obj) => NextZoomStop(-1) != 0,
                Text = "Zoom out",
                GestureText = OperatingSystem.IsMacOS() ? "Cmd+-" : "Ctrl+-",
            };
            CommandUndo = new RelayCommand()
            {
                Executed = (obj) => Undo(),
                CanExecute = (obj) => _undoManager.CanUndo,
                Text = "_Undo",
                Gesture = new SimpleKeyGesture(Key.Z, KeyModifiers.Control),
            };
            CommandRedo = new RelayCommand()
            {
                Executed = (obj) => Redo(),
                CanExecute = (obj) => _undoManager.CanRedo,
                Text = "_Redo",
                Gesture = new SimpleKeyGesture(Key.Y, KeyModifiers.Control),
            };
            CommandCropImage = new RelayCommand()
            {
                Executed = (obj) => CropSelectedImage(),
                CanExecute = (obj) => SelectedCount == 1 && GraphicsList.SelectedItems[0] is GraphicImage,
                Text = "Crop",
            };

            _allCommands = new[]
            {
                CommandSelectAll, CommandUnselectAll, CommandDelete, CommandDeleteAll,
                CommandMoveToFront, CommandMoveToBack, CommandMoveForward, CommandMoveBackward,
                CommandResetRotation, CommandLock, CommandUnlock, CommandUndo, CommandRedo, CommandZoomPanAuto,
                CommandZoomPanActualSize, CommandZoomIn, CommandZoomOut, CommandCropImage,
            };

            // decision table #17: ContextMenu opens at the pointer on right-click release.
            var contextMenu = new ContextMenu { Placement = PlacementMode.Pointer };
            contextMenu.Items.Add(CommandSelectAll.CreateMenuItem());
            contextMenu.Items.Add(CommandUnselectAll.CreateMenuItem());
            contextMenu.Items.Add(CommandDelete.CreateMenuItem());
            contextMenu.Items.Add(CommandDeleteAll.CreateMenuItem());
            contextMenu.Items.Add(new Separator());
            contextMenu.Items.Add(CommandMoveToFront.CreateMenuItem());
            contextMenu.Items.Add(CommandMoveForward.CreateMenuItem());
            contextMenu.Items.Add(CommandMoveToBack.CreateMenuItem());
            contextMenu.Items.Add(CommandMoveBackward.CreateMenuItem());
            contextMenu.Items.Add(new Separator());
            contextMenu.Items.Add(CommandResetRotation.CreateMenuItem());
            contextMenu.Items.Add(CommandLock.CreateMenuItem());
            contextMenu.Items.Add(CommandUnlock.CreateMenuItem());
            contextMenu.Items.Add(new Separator());
            contextMenu.Items.Add(CommandZoomPanAuto.CreateMenuItem());
            contextMenu.Items.Add(CommandZoomPanActualSize.CreateMenuItem());
            ContextMenu = contextMenu;

            Tool = ToolType.Pointer;
        }

        private void CropSelectedImage()
        {
            if (SelectedCount != 1) return;
            var obj = GraphicsList.SelectedItems[0];
            if (obj is not GraphicImage img) return;
            img.Activate(this);
        }

        // ====================================================================
        // Styled property change dispatch (decision table #2)
        // ====================================================================

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == ToolProperty)
                OnToolChanged(change.GetNewValue<ToolType>());
            else if (change.Property == GraphicsListProperty)
                OnGraphicsListChanged(change.GetOldValue<GraphicCollection>(), change.GetNewValue<GraphicCollection>());
            else if (change.Property == HandleColorProperty)
                OnHandleColorChanged(change.GetNewValue<Color>());
            else if (change.Property == ArtworkBackgroundProperty)
                OnArtworkBackgroundChanged();
            else if (change.Property == ContentScaleProperty)
            {
                OnContentScaleChanged();
                RaisePropertyChanged(ViewportZoomProperty, change.GetOldValue<double>(), change.GetNewValue<double>());
            }
            else if (change.Property == IsOverlayModeProperty)
                OnOverlayModeChanged(change.GetNewValue<bool>());
            else if (change.Property == ZoomSamplingProperty)
                ApplyZoomSampling();

            // the brush and highlighter cursors are drawn at the stroke's on-screen size
            if ((change.Property == ContentScaleProperty || change.Property == LineWidthProperty)
                && (Tool == ToolType.Brush || Tool == ToolType.Highlighter) && _toolStore != null)
                CurrentTool.Instance.SetCursor(this);
            else if (change.Property == ContentOffsetProperty)
                OnContentOffsetChanged(change.GetNewValue<Point>());
        }

        private void OnToolChanged(ToolType newValue)
        {
            if (_toolStore == null)
                return; // property set during construction, before the tool store exists

            if (_isToolMouseDown)
            {
                // if there is an operation in progress while the tool changes, try to abort it
                CurrentTool.Instance.AbortOperation(this);
                _isToolMouseDown = false;
                // drag over: the drag may have cleared Bounds caches without a raise
                GraphicsList?.RequestValidation();
            }

            // a persisted name that no longer has a tool (the legacy pencil) falls back to the
            // pointer — through the property, so Tool and CurrentTool never disagree
            if (!_toolStore.TryGetValue(newValue, out var desc))
            {
                Tool = ToolType.Pointer;
                return;
            }

            // the outgoing tool finalizes anything it holds between gestures (a pen path still
            // being extended) so the switch never leaves a half-built graphic behind. Its commit
            // may already have run SyncObjectState against the new Tool value with the OLD
            // CurrentTool, so the resync below is forced rather than early-outing on it.
            CurrentTool.Instance?.CommitPending(this);
            _syncStateForced = true;

            CurrentTool = desc;
            _savedToolLock = GetSavedToolLock(newValue);
            IsToolLocked = _savedToolLock;
            CurrentTool.Instance.SetCursor(this);
            SetHoveredGraphic(null);
            SetHoveredGraphics(null);
            _artworkView?.InvalidateVisual(); // effect outlines come and go with the pointer tool

            SyncObjectState();
        }

        // ====================================================================
        // Tool lock
        // ====================================================================

        /// <summary>Whether <paramref name="tool"/> can be locked: every tool that would otherwise go
        /// back to the pointer after use. The pointer and panning never do, and neither does the
        /// eraser.</summary>
        public static bool CanLockTool(ToolType tool) => ToolKinds.ContainsKey(tool) && tool != ToolType.Pointer;

        /// <summary>The tool stays active after a gesture: it is locked, or this is the overlay.</summary>
        internal bool KeepsTool => IsOverlayMode || IsToolLocked;

        /// <summary>The persisted setting, read without creating an entry for the tool. Not through
        /// <see cref="ToolSettingsResolver"/>: that may hand back a style saved for one window, and
        /// the lock is not part of a style.</summary>
        private bool GetSavedToolLock(ToolType tool)
            => !IsOverlayMode && CanLockTool(tool)
               && SettingsRoot.Current?.Editor.Tools is { } tools
               && tools.TryGetValue(tool, out var settings) && settings is { Locked: true };

        /// <summary>Locks or unlocks the active tool until it stops being active. The saved setting is
        /// not touched. No-op for a tool that cannot be locked.</summary>
        public void ToggleToolLock()
        {
            if (!IsOverlayMode && CanLockTool(Tool))
                SetToolLocked(!IsToolLocked);
        }

        /// <summary>Brings the active tool's lock in line with its saved setting when that setting has
        /// changed since the tool became active. Safe to call for any settings change: one that left
        /// the lock alone does not undo a lock toggled by hand.</summary>
        public void SyncSavedToolLock()
        {
            var saved = GetSavedToolLock(Tool);
            if (saved == _savedToolLock)
                return;

            _savedToolLock = saved;
            SetToolLocked(saved);
        }

        private void SetToolLocked(bool locked)
        {
            if (locked == IsToolLocked)
                return;

            // an open text edit belongs to the lock it was started under (what is left selected
            // afterwards, whether the next press draws), so it ends with it
            CommitTextEdit();
            IsToolLocked = locked;
            CurrentTool.Instance.OnMouseLeave(this); // drop hover chrome only the other state offers
        }

        /// <summary>The active tool with its lock, for a momentary detour to another tool.</summary>
        public readonly record struct ToolState(ToolType Tool, bool Locked, bool SavedLock);

        /// <summary>What <see cref="RestoreToolState"/> needs to come back from a detour (holding Space
        /// to pan) as if the tool had been active throughout.</summary>
        public ToolState CaptureToolState() => new(Tool, IsToolLocked, _savedToolLock);

        /// <summary>Makes the captured tool active again with the lock it had, unless its saved setting
        /// changed in the meantime. Leaves the lock alone if the tool is active already.</summary>
        public void RestoreToolState(ToolState state)
        {
            if (Tool == state.Tool)
                return;

            Tool = state.Tool;
            if (_savedToolLock == state.SavedLock)
                SetToolLocked(state.Locked);
        }

        private void OnOverlayModeChanged(bool overlay)
        {
            if (_clickable == null)
                return; // property set during construction

            // the surface stays the one hit-testable child (so the tools keep receiving the
            // pointer), it just stops painting the checker over the desktop
            _clickable.IsTransparent = overlay;
            _clickable.InvalidateVisual();

            if (overlay)
            {
                // the overlay host owns the right button (it drops to click-through)
                ContextMenu = null;
                ContentOffset = default;
                ApplyOverlayScale();
            }
        }

        /// <summary>
        /// Pins the view at 1:1 with the screen: ContentScale = DpiZoom makes the render scale
        /// (ContentScale / DpiZoom) exactly 1, so canvas units are DIPs and
        /// <see cref="CanvasUiElementScale"/> is 1; the offset is zero. Re-applied whenever the
        /// window's scaling changes (OnLoaded, UpdateForScalingChange).
        /// </summary>
        private void ApplyOverlayScale()
        {
            ContentScale = DpiZoom;
            ContentOffset = default;
            if (_translateTransform != null)
            {
                // the offset setter only re-floors the display translate when the value changed
                _translateTransform.X = 0;
                _translateTransform.Y = 0;
            }

            UpdateScaleTransform();
            UpdateClickableSurface();
        }

        private void OnGraphicsListChanged(GraphicCollection oldValue, GraphicCollection newValue)
        {
            if (oldValue != null)
            {
                oldValue.PropertyChanged -= GraphicsListPropertyChanged;
                oldValue.Clear();
            }

            newValue.PropertyChanged += GraphicsListPropertyChanged;
            _artworkView.InvalidateVisual();
        }

        private void OnHandleColorChanged(Color newValue)
        {
            GraphicBase.HandleBrush = RenderResources.GetBrush(newValue);
            _artworkView?.InvalidateVisual();
        }

        private void OnArtworkBackgroundChanged()
        {
            // history dirt for the commit path (final-design §B.2): the undo engine consumes this
            // alongside GraphicCollection.ConsumeDirty() to know a document-level compare is needed
            _documentDirtySinceCommit = true;
            _artworkView?.InvalidateVisual();
        }

        private void OnContentScaleChanged()
        {
            if (_scaleTransform2 == null)
                return;
            UpdateScaleTransform();
            UpdateClickableSurface();
            _isAutoFit = false;
            // zoom in/out disable at either end of the stops
            CommandZoomIn?.RaiseCanExecuteChanged();
            CommandZoomOut?.RaiseCanExecuteChanged();
        }

        private void OnContentOffsetChanged(Point newValue)
        {
            if (_translateTransform == null)
                return;
            double dpiZoom = DpiZoom;
            // translate floored to whole device pixels so screenshots stay sharp
            _translateTransform.X = Math.Floor(newValue.X * dpiZoom) / dpiZoom;
            _translateTransform.Y = Math.Floor(newValue.Y * dpiZoom) / dpiZoom;
            UpdateClickableSurface();
            _isAutoFit = false;
        }

        // ====================================================================
        // Graphic operations
        // ====================================================================

        private void ApplyGraphicPropertyChange<TType, T>(T newValue, Func<TType, T> getTextProp, Action<TType, T> setTextProp)
            where TType : GraphicBase
        {
            bool wasChange = false;

            foreach (GraphicBase g in GraphicsList.SelectedItems)
            {
                if (g is TType obj)
                {
                    if (!Equals(getTextProp(obj), newValue))
                    {
                        setTextProp(obj, newValue);
                        wasChange = true;
                    }
                }
            }

            if (wasChange)
            {
                AddCommandToHistory(true);
            }
        }

        // ---- measure units --------------------------------------------------------------

        /// <summary>Calibrates the canvas's measure units so that <paramref name="reference"/>'s
        /// line reads <paramref name="length"/> <paramref name="unit"/>; every measure on the canvas
        /// then reads in that unit. Document state: saved with the session and undoable.</summary>
        public void SetMeasureUnits(GraphicMeasure reference, double length, string unit)
        {
            ArgumentNullException.ThrowIfNull(reference);
            unit = Drawing.MeasureUnits.NormalizeUnit(unit);
            if (unit == null || !double.IsFinite(length) || length <= 0 || reference.PixelLength <= 0)
                throw new ArgumentException("A measure unit needs a name, a positive length and a line with length.");
            if (MeasureUnits.Set(new MeasureUnits(unit, reference.PixelLength / length)))
                AddCommandToHistory(false);
        }

        /// <summary>Returns every measure on the canvas to reading in canvas pixels.</summary>
        public void ResetMeasureUnits()
        {
            if (MeasureUnits.Set(null))
                AddCommandToHistory(false);
        }

        // the history engine's write path: no commit, the engine owns the shadow
        internal void RestoreMeasureUnits(MeasureUnits units) => MeasureUnits.Set(units);

        private void OnMeasureUnitsChanged(object sender, EventArgs e)
        {
            _documentDirtySinceCommit = true;

            // every measure's label (and so its bounds) derives from the units; no graphic field
            // changed, so drop the caches by hand and let the frame validator repaint once
            foreach (var g in GraphicsList)
            {
                if (g is GraphicMeasure)
                    g.RenderCache.Clear(InvalidationAspects.Bounds | InvalidationAspects.Geometry | InvalidationAspects.Text);
            }
            GraphicsList.RequestValidation();
        }

        public Bitmap DrawGraphicsToBitmap() => GraphicsList.DrawGraphicsToBitmap(new ImmutableSolidColorBrush(ArtworkBackground));

        public void AddGraphic(GraphicBase g)
        {
            // center the object in the current viewport. The viewport→canvas inverse is
            // (v - offset) / s with s = ContentScale/DpiZoom (UpdateScaleTransform) — dividing by
            // ContentScale alone lands the graphic at 1/DpiZoom of the intended spot, i.e. dragged
            // toward the origin rather than centered, on any monitor above 100%.
            var itemBounds = g.Bounds;
            var scale = ContentScale / DpiZoom;
            var transformX = (-itemBounds.Left - itemBounds.Width / 2) + ((Bounds.Width / 2 - ContentOffset.X) / scale);
            var transformY = (-itemBounds.Top - itemBounds.Height / 2) + ((Bounds.Height / 2 - ContentOffset.Y) / scale);
            g.Move(transformX, transformY);

            // only the newly added item should be selected
            this.UnselectAll();
            g.IsSelected = true;
            g.Normalize();
            this.GraphicsList.Add(g);
            AddCommandToHistory(false);
        }

        public void AddGraphics(GraphicBase[] graphics)
        {
            if (graphics.Length is 0 or 1)
            {
                if (graphics.Length == 1)
                {
                    AddGraphic(graphics[0]);
                }
                return;
            }

            // center the collection of items in the current viewport
            Rect bounds = graphics[0].Bounds;
            for (int i = 1; i < graphics.Length; i++)
                bounds = bounds.Union(graphics[i].Bounds);

            // same viewport→canvas inverse as AddGraphic: s = ContentScale/DpiZoom, not ContentScale
            var scale = ContentScale / DpiZoom;
            var transformX = (-bounds.Left - bounds.Width / 2) + ((Bounds.Width / 2 - ContentOffset.X) / scale);
            var transformY = (-bounds.Top - bounds.Height / 2) + ((Bounds.Height / 2 - ContentOffset.Y) / scale);

            foreach (var g in graphics)
                g.Move(transformX, transformY);

            // only the newly added items should be selected
            this.UnselectAll();
            foreach (var g in graphics)
            {
                g.IsSelected = true;
                g.Normalize();
                this.GraphicsList.Add(g);
            }
            AddCommandToHistory(false);
        }

        public void SetBackgroundColor(Color clr)
        {
            CommitPendingToolWork();
            ArtworkBackground = clr;
            AddCommandToHistory(true);
        }

        /// <summary>
        /// The commands that commit a step of their own while a tool may be holding a multi-gesture
        /// edit between pointer events (a pen path still being extended) let the tool finish that
        /// edit as its own step first — the same order Undo/Redo use — so the command's step never
        /// swallows a half-built graphic, and undoing it never leaves a partial path behind.
        /// </summary>
        private void CommitPendingToolWork() => CurrentTool.Instance?.CommitPending(this);

        public void SelectAll()
        {
            ClearEffectSelection(); // on its own, an image that is already selected would keep it
            // batch path (final-design §A.4): the collection flips IsSelected in one O(n) sweep
            // with a single deferred SelectedItems rebuild instead of a rebuild per item
            GraphicsList.SelectAll();
        }

        public void UnselectAll()
        {
            GraphicsList.UnselectAll();
        }

        public void UnselectAllExcept(params GraphicBase[] excluded)
        {
            GraphicsList.UnselectAllExcept(excluded);
        }

        // ====================================================================
        // Layers-panel mutation seam (opt-in editor features): explicit per-graphic operations
        // the panel drives regardless of the current canvas selection.
        // ====================================================================

        /// <summary>Toggles a graphic's Hidden flag. If it becomes hidden while selected it is
        /// unselected first (a hidden graphic is not canvas-interactive).</summary>
        public void ToggleHidden(GraphicBase g)
        {
            if (g == null || !GraphicsList.Contains(g))
                return;

            CommitPendingToolWork();

            if (!g.Hidden && g.IsSelected)
                g.IsSelected = false; // becoming hidden: drop it from the canvas selection first

            g.Hidden = !g.Hidden;
            AddCommandToHistory(false);
            GraphicsList.RequestValidation();
        }

        /// <summary>Toggles a graphic's Locked flag. Any existing (panel-driven) selection is left
        /// as-is — a locked graphic remains a valid panel selection.</summary>
        public void ToggleLocked(GraphicBase g)
        {
            if (g == null || !GraphicsList.Contains(g))
                return;

            CommitPendingToolWork();
            g.Locked = !g.Locked;
            AddCommandToHistory(false);
            GraphicsList.RequestValidation();
        }

        /// <summary>Deletes a single graphic, selected or not. The rest of the selection is kept.</summary>
        public void DeleteGraphic(GraphicBase g)
        {
            if (g == null || !GraphicsList.Contains(g))
                return;

            CommitPendingToolWork();
            DeleteGraphics([g]);
        }

        /// <summary>Locks or unlocks every selected graphic. The selection is kept, so the
        /// handles come and go in place. One history step; a no-op when nothing would change.</summary>
        public void SetSelectionLocked(bool locked)
        {
            var selected = GraphicsList.SelectedItems;
            if (selected.All(g => g.Locked == locked))
                return;

            CommitPendingToolWork();
            foreach (var g in selected)
                g.Locked = locked;
            AddCommandToHistory(false);
            GraphicsList.RequestValidation();
            RequeryCommands(); // Lock/Unlock CanExecute read the flags, which raise no selection change
        }

        /// <summary>
        /// Panel-driven selection: additive toggles the graphic's selection, non-additive makes it
        /// the sole selection. Deliberately bypasses the canvas hit-test rules so the panel can
        /// select even a locked graphic. No history commit — selection is transient; the change
        /// flows through the SelectedItems validation funnel, which raises PropertyChanged and drives
        /// the property-bar SyncObjectState.
        /// </summary>
        public void SetPanelSelection(GraphicBase g, bool additive)
        {
            if (g == null || !GraphicsList.Contains(g))
                return;

            var selectedEffect = SelectedEffect;
            ClearEffectSelection(); // the row of an image stands for the image, not for its effect
            if (additive)
            {
                g.IsSelected = !g.IsSelected || (selectedEffect != null && g is GraphicImage);
            }
            else
            {
                UnselectAllExcept(g);
                g.IsSelected = true;
            }
        }

        /// <summary>
        /// Reorders a single graphic to <paramref name="newIndex"/> (clamped) regardless of the
        /// current selection. Uses the same RemoveAt+Insert approach as <see cref="MoveToIndex"/>.
        /// </summary>
        public void MoveGraphicToIndex(GraphicBase g, int newIndex)
        {
            if (g == null || !GraphicsList.Contains(g))
                return;

            int currentIndex = GraphicsList.IndexOf(g);
            if (newIndex < 0)
                newIndex = 0;
            if (newIndex > Count - 1)
                newIndex = Count - 1;
            if (newIndex == currentIndex)
                return;

            CommitPendingToolWork();
            GraphicsList.RemoveAt(currentIndex);
            if (newIndex > GraphicsList.Count)
                GraphicsList.Add(g);
            else
                GraphicsList.Insert(newIndex, g);

            // RemoveAt→DisconnectFromParent cleared g's PropertyChanged delegates (skill bindings +
            // BoundGraphicPropertyChanged); force the StateChanged-driven SyncObjectState to rebind
            // even though the selection array instance is unchanged.
            _syncStateForced = true;
            AddCommandToHistory(false);
            GraphicsList.RequestValidation();
            // a no-op commit raises no StateChanged, so resync here to guarantee the forced rebind
            // still happens (early-outs to O(1) when the commit already ran it).
            SyncObjectState();
        }

        // ====================================================================
        // Image effects: selection, and the operations the canvas and the layers panel share. Each
        // is one history step.
        // ====================================================================

        /// <summary>Selects an effect of <paramref name="image"/>, along with the image and nothing
        /// else. No history commit, like any selection.</summary>
        public void SelectEffect(GraphicImage image, string id)
        {
            if (image == null || !GraphicsList.Contains(image))
                return;

            image.EndCrop();
            UnselectAllExcept(image);
            image.IsSelected = true;
            image.SelectedEffectId = id;
        }

        /// <summary>Deselects the effect, leaving its image selected.</summary>
        public void ClearEffectSelection()
        {
            if (EffectOwner is { } image)
                image.SelectedEffectId = null;
        }

        /// <summary>Shows or hides an effect. Hiding the selected one deselects it, as hiding a
        /// graphic does.</summary>
        public void SetEffectVisible(GraphicImage image, string id, bool visible)
        {
            if (image?.FindEffect(id) is not { } effect || !GraphicsList.Contains(image) || effect.IsVisible(image) == visible)
                return;

            CommitPendingToolWork();
            if (!visible && image.SelectedEffectId == id)
                image.SelectedEffectId = null;
            effect.SetVisible(image, visible);
            AddCommandToHistory(false);
        }

        /// <summary>Deletes an effect. The captured cursor is only switched off, so that the cursor
        /// button can bring it back.</summary>
        public void DeleteEffect(GraphicImage image, string id)
        {
            if (image?.FindEffect(id) is not { } effect || !GraphicsList.Contains(image))
                return;

            CommitPendingToolWork();
            if (image.SelectedEffectId == id)
                image.SelectedEffectId = null;
            effect.Delete(image);
            AddCommandToHistory(false);
        }

        /// <summary>Moves an effect to <paramref name="index"/> (clamped) among its image's effects,
        /// counted from the bottom.</summary>
        public void MoveEffectToIndex(GraphicImage image, string id, int index)
        {
            if (image?.FindEffect(id) == null || !GraphicsList.Contains(image))
                return;

            CommitPendingToolWork();
            image.MoveEffect(id, index);
            AddCommandToHistory(false);
        }

        /// <summary>The reorder commands, for a selected effect: one place up or down among those
        /// the layers panel lists, or all the way. False when no effect is selected.</summary>
        private bool TryMoveSelectedEffect(int direction, bool allTheWay)
        {
            if (SelectedEffect is not { } effect)
                return false;

            var image = EffectOwner;
            var effects = image.Effects;
            var index = effects.TakeWhile(e => e.Id != effect.Id).Count();
            var target = index;
            for (int i = index + direction; i >= 0 && i < effects.Count; i += direction)
            {
                if (!effects[i].IsListed(image))
                    continue;
                target = i;
                if (!allTheWay)
                    break;
            }

            if (target != index)
                MoveEffectToIndex(image, effect.Id, target);
            return true;
        }

        internal void OnFillFailed() => FillFailed?.Invoke(this, EventArgs.Empty);

        /// <summary>Deletes the selected effect if there is one, otherwise the selected graphics.</summary>
        public void Delete()
        {
            if (SelectedEffect is { } effect)
            {
                DeleteEffect(EffectOwner, effect.Id);
                return;
            }

            DeleteGraphics(GraphicsList.SelectedItems);
        }

        /// <summary>
        /// Removes every one of <paramref name="targets"/> still in the list as ONE history step
        /// (none when nothing was removed). The selection is left alone: the eraser deletes what
        /// it hovers or marquees without ever selecting it. Returns whether anything was removed.
        /// </summary>
        public bool DeleteGraphics(IReadOnlyCollection<GraphicBase> targets)
        {
            if (targets == null || targets.Count == 0)
                return false;

            bool wasChange = false;
            foreach (var g in targets)
            {
                if (GraphicsList.Remove(g))
                    wasChange = true;
            }

            if (wasChange)
            {
                AddCommandToHistory(false);
            }

            return wasChange;
        }

        public void DeleteAll()
        {
            if (GraphicsList.Count > 0)
            {
                GraphicsList.Clear();
                AddCommandToHistory(false);
            }
        }

        public void RestoreState(JsonObject data)
        {
            var prev = _syncingState;
            _syncingState = true;
            try
            {
                // any armed autosave tail belongs to the document being replaced — drop it
                // (contract #23: no StateUpdated raise on restore-load)
                _autosaveThrottle.Cancel();

                // in-place load (final-design §B.4): deserialize, Normalize each, Clear+AddRange
                // into the SAME collection, seed the committed shadow, no StateChanged raise
                _undoManager.ClearHistory(data);

                // release escape hatch (final-design risk #5): the first commit after a restore
                // full-scans the document, so a load-time mutation that somehow bypassed the
                // PropertyChanged funnel still lands in history
                _undoManager.FullScanNextCommit = true;

                _syncStateForced = true; // property-bar bindings must resync to the loaded doc
            }
            finally
            {
                _syncingState = prev;
            }

            // ClearHistory raised Count (and requeried) while the OLD history node was still
            // current, then reset _node without a StateChanged raise (contract #23) — refresh
            // Undo/Redo CanExecute against the reset history.
            RequeryCommands();
        }

        public void Nudge(int offsetX, int offsetY)
        {
            if (SelectedCount > 0 && (offsetX != 0 || offsetY != 0))
            {
                CommitPendingToolWork();
                if (SelectedEffect is { } effect)
                {
                    // the arrows are about the effect; one that cannot move leaves the image where it is
                    if (EffectOwner is { Locked: false } image && effect is IQuadEffect quad)
                    {
                        image.MoveQuadEffect(effect.Id, quad.Quad, image.CanvasToImage(new Point(offsetX, offsetY)) - image.CanvasToImage(default));
                        AddCommandToHistory(true);
                    }

                    return;
                }

                foreach (var obj in GraphicsList.SelectedItems)
                {
                    if (!obj.Locked)
                        obj.Move(offsetX, offsetY);
                }
                // route through AddCommandToHistory so the _syncingState re-entrancy guard is
                // enforced uniformly at the single commit choke point
                AddCommandToHistory(true);
            }
        }

        public void MoveToFront()
        {
            if (!TryMoveSelectedEffect(1, allTheWay: true))
                MoveToIndex(int.MaxValue);
        }

        public void MoveForward()
        {
            if (TryMoveSelectedEffect(1, allTheWay: false))
                return;

            int idx = GraphicsList.IndexOf(b => b.IsSelected);
            if (idx >= 0)
            {
                MoveToIndex(idx + 1);
            }
        }

        public void MoveBackward()
        {
            if (TryMoveSelectedEffect(-1, allTheWay: false))
                return;

            int idx = GraphicsList.IndexOf(b => b.IsSelected);
            if (idx >= 0)
            {
                MoveToIndex(idx == 0 ? 0 : idx - 1);
            }
        }

        public void MoveToBack()
        {
            if (!TryMoveSelectedEffect(-1, allTheWay: true))
                MoveToIndex(0);
        }

        private void MoveToIndex(int idx)
        {
            CommitPendingToolWork();

            List<GraphicBase> list = new List<GraphicBase>();

            for (int i = Count - 1; i >= 0; i--)
            {
                if (this[i].IsSelected)
                {
                    list.Add(this[i]);
                    GraphicsList.RemoveAt(i);
                }
            }

            var shouldAdd = idx > GraphicsList.Count;

            if (list.Count > 0)
            {
                foreach (GraphicBase g in list)
                {
                    if (shouldAdd)
                    {
                        GraphicsList.Add(g);
                    }
                    else
                    {
                        GraphicsList.Insert(idx, g);
                    }
                }
                // RemoveAt→DisconnectFromParent cleared the selected graphics' PropertyChanged
                // delegates (skill bindings + BoundGraphicPropertyChanged); force the
                // StateChanged-driven SyncObjectState to rebind even though the selection array
                // instance is unchanged.
                _syncStateForced = true;
                AddCommandToHistory(false);
                // a no-op move (graphic already at the target index) commits an empty change set,
                // which raises no StateChanged — resync here so the forced rebind still happens
                // (early-outs to O(1) when the commit already ran it)
                SyncObjectState();
            }
        }

        public void ResetRotation()
        {
            ApplyGraphicPropertyChange<GraphicRectangle, double>(0, t => t.Angle, (t, v) => t.Angle = v);
        }

        // ---- styles ---------------------------------------------------------------------

        /// <summary>The skills that make up a graphic's style: everything the property bar edits
        /// except geometry (angle) and per-object state (crop, cursor).</summary>
        private const Skill StyleSkills = Skill.Color | Skill.Fill | Skill.Stroke | Skill.Radius | Skill.DashStyle
                                          | Skill.Font | Skill.FontFamily | Skill.Scale;

        /// <summary>One style property: the skill that exposes it, the graphic type that carries
        /// it, its property on that graphic, and the <see cref="SavedToolSettings"/> property new
        /// graphics read it from. Mirrors the skill bindings in <see cref="SyncObjectState"/>.</summary>
        private record struct StyleProp(Skill Skill, Type GraphicType, Func<GraphicBase, string> GraphicProp, string Setting);

        private static readonly StyleProp[] StyleProps =
        {
            new(Skill.Color, typeof(GraphicBase), g => g.ColorPropertyName, nameof(SavedToolSettings.ObjectColor)),
            new(Skill.Fill, typeof(GraphicText), _ => nameof(GraphicText.ObjectColor), nameof(SavedToolSettings.FillColor)),
            new(Skill.Stroke, typeof(GraphicBase), _ => nameof(GraphicBase.LineWidth), nameof(SavedToolSettings.LineWidth)),
            new(Skill.Radius, typeof(GraphicRectangle), _ => nameof(GraphicRectangle.CornerRadius), nameof(SavedToolSettings.CornerRadius)),
            new(Skill.DashStyle, typeof(GraphicBase), _ => nameof(GraphicBase.DashStyle), nameof(SavedToolSettings.DashStyle)),
            new(Skill.Font | Skill.FontFamily, typeof(GraphicText), _ => nameof(GraphicText.FontName), nameof(SavedToolSettings.FontFamily)),
            new(Skill.Font, typeof(GraphicText), _ => nameof(GraphicText.FontWeight), nameof(SavedToolSettings.FontWeight)),
            new(Skill.Font, typeof(GraphicText), _ => nameof(GraphicText.FontStretch), nameof(SavedToolSettings.FontStretch)),
            new(Skill.Font, typeof(GraphicText), _ => nameof(GraphicText.FontSize), nameof(SavedToolSettings.FontSize)),
            new(Skill.Font, typeof(GraphicText), _ => nameof(GraphicText.FontStyle), nameof(SavedToolSettings.FontStyle)),
            new(Skill.Scale, typeof(GraphicStickyNote), _ => nameof(GraphicStickyNote.Scale), nameof(SavedToolSettings.Scale)),
            new(Skill.Scale, typeof(GraphicMeasure), _ => nameof(GraphicMeasure.Scale), nameof(SavedToolSettings.Scale)),
        };

        /// <summary>The style properties <paramref name="g"/> exposes, as (graphic property, setting).</summary>
        private static IEnumerable<(PropertyInfo Graphic, PropertyInfo Setting)> GetStyleProps(GraphicBase g)
        {
            var skills = g.GetType().GetCustomAttribute<GraphicDescAttribute>()?.Skills ?? Skill.None;
            foreach (var p in StyleProps)
            {
                if ((skills & p.Skill) == Skill.None || !p.GraphicType.IsInstanceOfType(g))
                    continue;
                yield return (g.GetType().GetProperty(p.GraphicProp(g)), typeof(SavedToolSettings).GetProperty(p.Setting));
            }
        }

        private GraphicBase StyleSubject
            => HasStyleSubject && GraphicsList.SelectedItems is { Length: 1 } sel ? sel[0] : null;

        /// <summary>The tool that draws graphics like the selected one, or null when there is no
        /// style subject.</summary>
        public ToolType? StyleSubjectTool => StyleSubject is { } g ? ToolForGraphicType(g.GetType()) : null;

        /// <summary>The tool that draws graphics of exactly <paramref name="type"/>, or null when
        /// none does (images).</summary>
        private ToolType? ToolForGraphicType(Type type)
        {
            if (_toolStore == null)
                return null;
            foreach (var (tool, desc) in _toolStore)
                if (desc.ObjectType == type)
                    return tool;
            return null;
        }

        /// <summary>The settings the given tool draws with: the host's
        /// <see cref="ToolSettingsResolver"/>, or the editor's persisted settings.</summary>
        public SavedToolSettings ResolveToolSettings(ToolType tool)
            => ToolSettingsResolver != null ? ToolSettingsResolver(tool) : SettingsRoot.Current.Editor.GetToolSettings(tool);

        /// <summary>Applies the selected graphic's style to every other graphic of exactly the same
        /// type (an arrow's goes to arrows, not to lines), as one undo step. Returns how many
        /// graphics changed.</summary>
        public int CopyStyleToSimilar()
        {
            var source = StyleSubject;
            if (source == null)
                return 0;

            var props = GetStyleProps(source).Select(p => p.Graphic).ToArray();
            int changed = 0;
            foreach (var g in GraphicsList)
            {
                if (ReferenceEquals(g, source) || g.GetType() != source.GetType())
                    continue;

                bool any = false;
                foreach (var prop in props)
                {
                    var value = prop.GetValue(source);
                    if (!Equals(prop.GetValue(g), value))
                    {
                        prop.SetValue(g, value);
                        any = true;
                    }
                }
                if (any)
                    changed++;
            }

            if (changed > 0)
                AddCommandToHistory(false);
            return changed;
        }

        /// <summary>Writes the selected graphic's style into <paramref name="settings"/>, so the
        /// tool that draws it makes new graphics that look the same. Returns false when there is
        /// no style subject.</summary>
        public bool CopyStyleToSettings(SavedToolSettings settings)
        {
            var source = StyleSubject;
            if (source == null)
                return false;

            foreach (var (graphic, setting) in GetStyleProps(source))
                setting.SetValue(settings, graphic.GetValue(source));

            // the fill just saved is this graphic's own; auto-fill would pick another one
            if (source is GraphicText && source.GetType().GetCustomAttribute<GraphicDescAttribute>()!.Skills.HasFlag(Skill.Fill))
                settings.AutoFill = false;
            return true;
        }

        public void Undo()
        {
            // a pen path still being extended becomes its own step first, so this undo takes
            // that path back rather than whatever came before it
            CurrentTool.Instance.CommitPending(this);

            // the delta apply writes fields directly (bypassing property setters), so the
            // property bar must rebind even when the selection/tool inputs look unchanged
            _syncStateForced = true;

            var prev = _syncingState;
            _syncingState = true;
            try
            {
                _undoManager.Undo();
            }
            finally
            {
                _syncingState = prev;
            }
        }

        public void Redo()
        {
            CurrentTool.Instance.CommitPending(this);

            _syncStateForced = true;

            var prev = _syncingState;
            _syncingState = true;
            try
            {
                _undoManager.Redo();
            }
            finally
            {
                _syncingState = prev;
            }
        }

        // ====================================================================
        // Visual children management (decision table #1)
        // ====================================================================

        internal void InternalAddVisualChild(Visual child) => VisualChildren.Add(child);

        internal void InternalRemoveVisualChild(Visual child) => VisualChildren.Remove(child);

        /// <summary>
        /// Children added through <see cref="Panel.Children"/> (e.g. ToolText's TextBox overlay) are
        /// always appended to the END of VisualChildren so they render above the artwork.
        /// The base Panel implementation inserts at the logical index, which would interleave them
        /// with our manually managed visuals (_clickable, _artworkView).
        /// </summary>
        protected override void ChildrenChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                {
                    var controls = e.NewItems.OfType<Control>().ToList();
                    LogicalChildren.InsertRange(Math.Min(e.NewStartingIndex, LogicalChildren.Count), controls);
                    foreach (var c in controls)
                        VisualChildren.Add(c);
                    break;
                }
                case NotifyCollectionChangedAction.Remove:
                {
                    foreach (var c in e.OldItems.OfType<Control>())
                    {
                        LogicalChildren.Remove(c);
                        VisualChildren.Remove(c);
                    }
                    break;
                }
                case NotifyCollectionChangedAction.Replace:
                {
                    foreach (var c in e.OldItems.OfType<Control>())
                    {
                        LogicalChildren.Remove(c);
                        VisualChildren.Remove(c);
                    }
                    var added = e.NewItems.OfType<Control>().ToList();
                    LogicalChildren.InsertRange(Math.Min(e.NewStartingIndex, LogicalChildren.Count), added);
                    foreach (var c in added)
                        VisualChildren.Add(c);
                    break;
                }
                case NotifyCollectionChangedAction.Move:
                    // logical-only reorder; not used by Prisc
                    break;
                default:
                    throw new NotSupportedException("Reset is not supported on the Children collection.");
            }

            InvalidateMeasure();
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var result = base.ArrangeOverride(finalSize);

            // _artworkView is a visual-only child (not in Children), so the Canvas layout pass
            // does not see it; arrange it over the full canvas. Its content draws at absolute
            // canvas coordinates and is not clipped to these bounds (the EditorWindow Border
            // ClipToBounds provides the viewport clip), same as the old graphic visuals.
            _artworkView.Measure(Size.Infinity);
            _artworkView.Arrange(new Rect(finalSize));

#if DEBUG
            // final-design §A.3: Visual.Effect is never used again anywhere in the canvas tree
            foreach (var child in VisualChildren)
                System.Diagnostics.Debug.Assert(child.Effect == null,
                                                "Visual.Effect must not be used in the DrawingCanvas tree (final-design §A.3)");
#endif

            return result;
        }

        /// <summary>
        /// One re-record of the whole artwork (final-design §A.4). Called by the collection's
        /// frame validator (once per frame, no matter how many changes arrived) and by the
        /// Dpi/HandleColor/ArtworkBackground retargets.
        /// </summary>
        internal void InvalidateArtwork() => _artworkView?.InvalidateVisual();

        /// <summary>
        /// The graphic under the pointer tool while the mouse is up, set by its hover hit-test; null
        /// for none. The scene pass outlines it unless it is already selected.
        /// </summary>
        internal GraphicBase HoveredGraphic { get; private set; }

        internal void SetHoveredGraphic(GraphicBase graphic)
        {
            if (ReferenceEquals(HoveredGraphic, graphic))
                return;

            HoveredGraphic = graphic;
            _artworkView?.InvalidateVisual();
        }

        /// <summary>
        /// The graphics the eraser's marquee currently encloses, each outlined like
        /// <see cref="HoveredGraphic"/> (same pen, same suppression rules); null for none.
        /// </summary>
        internal IReadOnlySet<GraphicBase> HoveredGraphics { get; private set; }

        internal void SetHoveredGraphics(IEnumerable<GraphicBase> graphics)
        {
            var set = graphics == null ? null : new HashSet<GraphicBase>(graphics, ReferenceEqualityComparer.Instance);
            if (set is { Count: 0 })
                set = null;

            if (HoveredGraphics == null && set == null)
                return;
            if (HoveredGraphics != null && set != null && HoveredGraphics.SetEquals(set))
                return;

            HoveredGraphics = set;
            _artworkView?.InvalidateVisual();
        }

        // ====================================================================
        // Text-edit seam (the overlay commits an open text edit before toolbar actions)
        // ====================================================================

        /// <summary>ToolText reports its in-place TextBox opening and closing here.</summary>
        internal void SetTextEditing(bool editing)
        {
            if (IsTextEditing == editing)
                return;

            IsTextEditing = editing;
            TextEditingChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Ends an open text edit as a click on the canvas would: focusing the canvas takes focus
        /// off the TextBox, whose LostFocus runs the text tool's FinishEdit. No-op otherwise.
        /// </summary>
        public void CommitTextEdit()
        {
            if (IsTextEditing)
                Focus();
        }

        /// <summary>
        /// A one-shot drawing tool's gesture is over (ToolBase.OnMouseUp), or the pen has finished a
        /// path. The editor hands the result to the pointer, selected, for immediate editing; a
        /// locked tool and the overlay keep the tool (so the next press draws again) and leave
        /// nothing selected — editing is then the select tool's job, picked on purpose.
        /// </summary>
        internal void OnToolGestureEnded()
        {
            if (KeepsTool)
            {
                UnselectAll();
                CurrentTool.Instance.SetCursor(this);
            }
            else
            {
                Tool = ToolType.Pointer;
                Cursor = HelperFunctions.DefaultCursor;
            }
        }

        // ====================================================================
        // State synchronization
        // ====================================================================

        private void GraphicsListPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(GraphicCollection.SelectedItems))
            {
                OnEffectSelectionMayHaveChanged();
                SyncObjectState();
                RequeryCommands();
            }
            else if (e.PropertyName == nameof(GraphicImage.SelectedEffect))
            {
                OnEffectSelectionMayHaveChanged();
                // an undo or restore is still writing fields; it syncs once it is through
                if (!_syncingState)
                    SyncObjectState();
            }
            else if (e.PropertyName == nameof(GraphicCollection.Count))
            {
                // structural changes need no visual-tree work anymore — the collection's frame
                // validator re-records the artwork view; only command state depends on Count here
                RequeryCommands();
            }
            else if (e.PropertyName == nameof(GraphicCollection.ContentBounds))
            {
                _isAutoFit = false;
                _artworkView?.InvalidateVisual(); // the background fill covers the new bounds
            }
        }

        private void OnEffectSelectionMayHaveChanged()
        {
            // an effect is only ever selected within a sole selection
            var selected = GraphicsList.SelectedItems;
            if (selected.Length > 1)
                foreach (var g in selected)
                    if (g is GraphicImage { SelectedEffect: not null } image)
                        image.SelectedEffectId = null;

            var owner = EffectOwner is { SelectedEffect: not null } sole ? sole : null;
            if (ReferenceEquals(owner, _lastEffectOwner) && owner?.SelectedEffectId == _lastEffectId)
                return;

            _lastEffectOwner = owner;
            _lastEffectId = owner?.SelectedEffectId;
            EffectSelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Replaces WPF CommandManager.InvalidateRequerySuggested (decision table #10); called at the
        /// 3 WPF invalidation sites (GraphicsList PropertyChanged ×2, UndoManager StateChanged).
        /// </summary>
        internal void RequeryCommands()
        {
            if (_allCommands == null)
                return;
            foreach (var command in _allCommands)
                command.RaiseCanExecuteChanged();
        }

        /// <summary>Re-applies the current tool's cursor, for a host that has just made the canvas
        /// take the mouse again (an overlay leaving click-through) and wants the tool's cursor up
        /// before the first press rather than after it.</summary>
        public void RefreshToolCursor()
        {
            if (_toolStore != null)
                CurrentTool.Instance.SetCursor(this);
        }

        /// <summary>Rebinds the property bar to the current tool's SavedToolSettings. Call after
        /// Editor.Tools is replaced wholesale (reset to defaults) — the skill bindings hold the
        /// previous instances and would otherwise keep reading/writing orphaned settings.</summary>
        public void ResyncToolSettings()
        {
            _syncStateForced = true;
            SyncObjectState();
        }

        private void SyncObjectState()
        {
            // we connect the current "object config" properties on this class to the relevant object.
            // decision table #11/#12: WPF SetBinding/ClearBinding becomes this.Bind + disposables, and
            // NotifyOnSourceUpdated becomes a PropertyChanged whitelist on the bound graphic, with the
            // _syncingState re-entrancy guard active for the duration of this method.

            // inputs-changed early-out (final-design §B.6): this runs per history mutation, so a
            // merged scrub must not dispose+recreate every binding per step. The full rebind only
            // happens when an input changed: the selection array (same instance when membership
            // and order are unchanged), the tool, panning mode, or a forced resync (first run and
            // undo/redo/restore, which write fields directly underneath any active bindings).
            var selected = GraphicsList.SelectedItems;
            var selectedEffect = SelectedEffect;
            if (!_syncStateForced && ReferenceEquals(selected, _lastSyncSelection) && selectedEffect?.Id == _lastSyncEffectId &&
                Tool == _lastSyncTool && IsPanning == _lastSyncPanning)
                return;
            _syncStateForced = false;
            _lastSyncSelection = selected;
            _lastSyncEffectId = selectedEffect?.Id;
            _lastSyncTool = Tool;
            _lastSyncPanning = IsPanning;

            var prev = _syncingState;
            _syncingState = true;
            try
            {
                foreach (var binding in _skillBindings)
                    binding.Dispose();
                _skillBindings.Clear();
                _effectSettingSources.Clear();
                DetachBoundGraphic();

                // before the panning early-out below: the canvas rows are shown for a held-key pan
                // too, which is the same canvas-level context by another route. A selection takes
                // them away even under the pointer — the bar is then describing the arrow you
                // picked, and the canvas is no longer the subject.
                IsCanvasSubject = IsPanning
                                  || Tool == ToolType.None
                                  || (Tool == ToolType.Pointer && selected.Length == 0);
                HasStyleSubject = false;
                HasMeasureSubject = false;

                if (IsPanning)
                {
                    SubjectType = "Mode";
                    SubjectName = "Panning";
                    SubjectSkill = Skill.None;
                    return;
                }

                // the pen stays active with the path it just drew (or is still extending) selected,
                // and the bar then describes that path, as it would under the pointer — otherwise
                // a color or width change would land in the pen's settings and never reach it
                var editsSelection = Tool == ToolType.Pointer
                                     || (Tool == ToolType.Pen && selected.Length == 1 && selected[0] is GraphicPath);

                // if we are not editing the selection, or if there are no objects selected, use tool skills
                if (selected.Length == 0 || !editsSelection)
                {
                    Skill skills = ToolSettingSkills(CurrentTool.ObjectType, CurrentTool.Skills);

                    // a tool with no skills (the eraser, panning) has nothing to bind, so it never
                    // looks its settings up either: the lookup creates the entry, and an entry for
                    // a tool the editor does not know would land in the persisted settings
                    if (skills == Skill.None)
                    {
                        SubjectType = "Tool";
                        SubjectName = CurrentTool.Name;
                        SubjectSkill = skills;
                        return;
                    }

                    var settings = ResolveToolSettings(Tool);
                    void AddSettingBinding(Skill sk, AvaloniaProperty prop, string path)
                    {
                        if (skills.HasFlag(sk))
                        {
                            _skillBindings.Add(this.Bind(prop, new Binding(path) { Source = settings }));
                        }
                    }

                    AddSettingBinding(Skill.Color, ObjectColorProperty, nameof(SavedToolSettings.ObjectColor));
                    AddSettingBinding(Skill.Fill, ObjectFillProperty, nameof(SavedToolSettings.FillColor));
                    AddSettingBinding(Skill.AutoFill, ObjectFillAutoProperty, nameof(SavedToolSettings.AutoFill));
                    AddSettingBinding(Skill.Stroke, LineWidthProperty, nameof(SavedToolSettings.LineWidth));
                    AddSettingBinding(Skill.Font, TextFontFamilyNameProperty, nameof(SavedToolSettings.FontFamily));
                    AddSettingBinding(Skill.Font, TextFontWeightProperty, nameof(SavedToolSettings.FontWeight));
                    AddSettingBinding(Skill.Font, TextFontStretchProperty, nameof(SavedToolSettings.FontStretch));
                    AddSettingBinding(Skill.Font, TextFontSizeProperty, nameof(SavedToolSettings.FontSize));
                    AddSettingBinding(Skill.Font, TextFontStyleProperty, nameof(SavedToolSettings.FontStyle));
                    AddSettingBinding(Skill.FontFamily, TextFontFamilyNameProperty, nameof(SavedToolSettings.FontFamily));
                    AddSettingBinding(Skill.Scale, ObjectScaleProperty, nameof(SavedToolSettings.Scale));
                    AddSettingBinding(Skill.BlurRadius, BlurRadiusProperty, nameof(SavedToolSettings.BlurRadius));
                    AddSettingBinding(Skill.Radius, CornerRadiusProperty, nameof(SavedToolSettings.CornerRadius));
                    AddSettingBinding(Skill.DashStyle, DashStyleProperty, nameof(SavedToolSettings.DashStyle));
                    AddSettingBinding(Skill.ObscureMode, ObscureModeProperty, nameof(SavedToolSettings.ObscureMode));
                    AddSettingBinding(Skill.Tolerance, FillToleranceProperty, nameof(SavedToolSettings.Tolerance));
                    AddSettingBinding(Skill.Contiguous, FillContiguousProperty, nameof(SavedToolSettings.Contiguous));

                    SubjectType = "Tool";
                    SubjectName = CurrentTool.Name;
                    SubjectSkill = skills;
                }
                // an effect selected within an image has settings of its own. The image can still be
                // cropped: a new effect is left selected, and this button is the way into a crop.
                else if (selectedEffect != null)
                {
                    var skills = Skill.Crop;
                    foreach (var setting in selectedEffect.Kind.Settings)
                    {
                        var source = new EffectSettingSource(this, (GraphicImage)selected[0], selectedEffect, setting);
                        _effectSettingSources.Add(source);
                        _skillBindings.Add(this.Bind(GetSkillProperty(setting.Skill), new Binding(nameof(source.Value)) { Source = source }));
                        skills |= setting.Skill;
                    }

                    SubjectType = "Selection";
                    SubjectName = selectedEffect.DisplayName;
                    SubjectSkill = skills;
                }
                // if there is precisely 1 object selected, use the object skills
                else if (selected.Length == 1)
                {
                    var obj = selected[0];
                    var attr = obj.GetType().GetCustomAttribute<GraphicDescAttribute>();
                    var skills = attr?.Skills ?? Skill.None;

                    // this is less than ideal. need to hide Cursor button if it was not captured.
                    if (obj is GraphicImage img && !img.HasCursor) skills &= ~Skill.Cursor;

                    void AddObjectBinding<T>(Skill sk, AvaloniaProperty prop, Func<T, string> getPath) where T : GraphicBase
                    {
                        if (skills.HasFlag(sk) && obj is T x)
                        {
                            var path = getPath(x);
                            _skillBindings.Add(this.Bind(prop, new Binding(path) { Source = obj }));
                            _boundGraphicProps.Add(path);
                        }
                    }

                    AddObjectBinding<GraphicBase>(Skill.Color, ObjectColorProperty, x => x.ColorPropertyName);
                    AddObjectBinding<GraphicText>(Skill.Fill, ObjectFillProperty, x => nameof(x.ObjectColor));
                    AddObjectBinding<GraphicBase>(Skill.Stroke, LineWidthProperty, x => nameof(x.LineWidth));
                    AddObjectBinding<GraphicRectangle>(Skill.Angle, ObjectAngleProperty, x => nameof(x.Angle));
                    AddObjectBinding<GraphicRectangle>(Skill.Radius, CornerRadiusProperty, x => nameof(x.CornerRadius));
                    AddObjectBinding<GraphicBase>(Skill.DashStyle, DashStyleProperty, x => nameof(x.DashStyle));
                    AddObjectBinding<GraphicText>(Skill.Font, TextFontFamilyNameProperty, x => nameof(x.FontName));
                    AddObjectBinding<GraphicText>(Skill.Font, TextFontWeightProperty, x => nameof(x.FontWeight));
                    AddObjectBinding<GraphicText>(Skill.Font, TextFontStretchProperty, x => nameof(x.FontStretch));
                    AddObjectBinding<GraphicText>(Skill.Font, TextFontSizeProperty, x => nameof(x.FontSize));
                    AddObjectBinding<GraphicText>(Skill.Font, TextFontStyleProperty, x => nameof(x.FontStyle));
                    AddObjectBinding<GraphicText>(Skill.FontFamily, TextFontFamilyNameProperty, x => nameof(x.FontName));
                    AddObjectBinding<GraphicStickyNote>(Skill.Scale, ObjectScaleProperty, x => nameof(x.Scale));
                    AddObjectBinding<GraphicMeasure>(Skill.Scale, ObjectScaleProperty, x => nameof(x.Scale));
                    AddObjectBinding<GraphicImage>(Skill.Cursor, ObjectCursorVisibleProperty, x => nameof(x.CursorVisible));

                    if (_boundGraphicProps.Count > 0)
                    {
                        _boundGraphic = obj;
                        _boundGraphic.PropertyChanged += BoundGraphicPropertyChanged;
                    }

                    SubjectType = "Selection";
                    SubjectName = attr?.Name ?? "Unknown";
                    SubjectSkill = skills;
                    // only graphics a tool draws: the style menu's actions are about making more
                    // of them look alike, which an image never is
                    HasStyleSubject = (skills & StyleSkills) != Skill.None && ToolForGraphicType(obj.GetType()) != null;
                    HasMeasureSubject = obj is GraphicMeasure;
                }
                // if there are multiple objects selected
                else
                {
                    SubjectType = "Selection";
                    SubjectName = "Multiple";
                    SubjectSkill = Skill.None;
                }
            }
            finally
            {
                _syncingState = prev;
            }
        }

        /// <summary>The canvas property the bar edits for a skill, for the skills effects use. A new
        /// kind of effect setting needs a skill, its row here and a field in the property bar.</summary>
        private static AvaloniaProperty GetSkillProperty(Skill skill) => skill switch
        {
            Skill.Color => ObjectColorProperty,
            Skill.BlurRadius => BlurRadiusProperty,
            Skill.ObscureMode => ObscureModeProperty,
            _ => throw new ArgumentOutOfRangeException(nameof(skill), skill, "No canvas property for this skill."),
        };

        private void DetachBoundGraphic()
        {
            if (_boundGraphic != null)
                _boundGraphic.PropertyChanged -= BoundGraphicPropertyChanged;
            _boundGraphic = null;
            _boundGraphicProps.Clear();
        }

        private void BoundGraphicPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // replaces WPF NotifyOnSourceUpdated/SourceUpdated (decision table #12): a bound object
            // property was written through (or alongside) the binding, so add a mergable undo step.
            if (_syncingState)
                return;
            if (e.PropertyName == null || !_boundGraphicProps.Contains(e.PropertyName))
                return;

            // a path the pen is still extending is not committed yet: the edit rides along in the
            // path's own step rather than committing the half-built path now
            if (sender is GraphicPath path && ToolPen.IsExtending(path))
            {
                ToolPen.MarkEdited();
                return;
            }

            AddCommandToHistory(true);
        }

        private void UndoManagerStateChanged(object sender, StateChangedEventArgs e)
        {
            // command state still requeries per mutation (cheap); persistence routes through the
            // autosave throttle (final-design §B.6) — discrete actions (append/undo/redo) carry
            // the serialized document in the args and raise StateUpdated immediately, merge
            // rewrites (null State, the scrub path) only re-arm its 150ms trailing edge; and
            // SyncObjectState early-outs unless its inputs actually changed.
            RequeryCommands();
            _autosaveThrottle.OnHistoryChanged(_undoManager.LastChangeKind, e);
            SyncObjectState();

            // an empty change set never reaches here (AddCommandStep returns before raising), so
            // every Append is a real step; merges, undo and redo are not appends
            if (_undoManager.LastChangeKind == HistoryChangeKind.Append)
                HistoryAppended?.Invoke(this, EventArgs.Empty);
        }

        // ====================================================================
        // Pointer / keyboard handling
        // ====================================================================

        /// <summary>
        /// Tunnel phase of a press. A press lands on the clickable surface (a child), and
        /// Avalonia's focus-on-press handler runs AT the source during the tunnel phase, walking up
        /// to the first focusable ancestor — this canvas — before the bubbling
        /// <see cref="OnPointerPressed"/> runs. That focus change is what closes an open text edit
        /// (TextBox LostFocus → FinishEdit), so whether an edit was open has to be read here, one
        /// element earlier on the route, and not in OnPointerPressed.
        /// </summary>
        private void OnPreviewPointerPressed(object sender, PointerPressedEventArgs e)
        {
            _textEditingAtPress = IsTextEditing;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);

            // the tunnel latch, or the edit is still open because nothing has focused away from
            // its TextBox yet (then our own Focus() below closes it)
            bool wasEditing = _textEditingAtPress || IsTextEditing;
            _textEditingAtPress = false;

            this.Focus();

            var s = PointerState.From(e, this);
            _lastPointerState = s;
            _lastPointerRoot = CanvasToRoot(s.Position);

            // Re-seed the auto-repeat latch from the real modifier state at drag start. OnKeyDown /
            // OnKeyUp only observe keys routed through the canvas, so a Shift press or release that
            // happened while focus sat in a property-bar TextBox or a popup is invisible to them and
            // can leave the latch stale — which would swallow the next legitimate mid-drag replay.
            _shiftReplayed = (s.Modifiers & KeyModifiers.Shift) != 0;

            var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            if (kind == PointerUpdateKind.LeftButtonPressed)
            {
                // overlay or locked tool: a press that ended a text edit only commits it — with the
                // text tool sticky, letting it through would open a new box on every commit click
                if (KeepsTool && wasEditing)
                {
                    e.Handled = true;
                    return;
                }

                // the eraser and the bucket fill treat a double-click as two clicks (they have
                // nothing to activate), and so do locked tools and the overlay's drawing tools (they
                // are sticky: a quick second press draws again); there only the select tool hands a
                // double-click to Activate
                if (e.ClickCount == 2 && (!KeepsTool || Tool == ToolType.Pointer)
                    && Tool != ToolType.Eraser && Tool != ToolType.BucketFill)
                {
                    // on double click, execute GraphicBase.Activate().
                    // this allows GraphicText to launch an editor etc.
                    Point point = s.Position;
                    // a locked graphic still takes the double-click (it is on top), but opens no editor
                    var clicked = ToolPointer.MakeHitTest(this, point, out var handleNum, includeLocked: true);
                    if (clicked is { Locked: false })
                        clicked.Activate(this, point);
                }
                else
                {
                    _isToolMouseDown = true;
                    CurrentTool.Instance.OnMouseDown(this, s, e.ClickCount);
                }
            }
            else if (kind == PointerUpdateKind.RightButtonPressed)
            {
                // overlay: the right button belongs to the host window (it drops to click-through
                // from a tunnel handler, so this is only a backstop) — no forced pointer tool and
                // no selection change
                if (IsOverlayMode)
                    return;

                // fake a mouse up for left mouse button if user is in the middle of an operation.
                // The right button always goes to the pointer, so a locked tool ends its gesture
                // as an unlocked one would
                IsToolLocked = false;
                _isToolMouseDown = false;
                CurrentTool.Instance.OnMouseUp(this, s with { LeftPressed = false });
                Tool = ToolType.Pointer;

                // Change current selection if necessary
                Point point = s.Position;
                var hitObject = ToolPointer.MakeHitTest(this, point, out var _hn, includeLocked: true); // so the menu can unlock it
                if (hitObject == null)
                {
                    UnselectAll();
                }
                else if (!hitObject.IsSelected)
                {
                    UnselectAll();
                    hitObject.IsSelected = true;
                }
                else if (SelectedEffect != null && !ToolPointer.IsOnSelectedEffect(this, point))
                {
                    ClearEffectSelection(); // the menu is then about the image
                }

                // ContextMenu (Placement = Pointer) opens automatically on right-click release.
            }
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);

            var s = PointerState.From(e, this);
            _lastPointerState = s;
            _lastPointerRoot = CanvasToRoot(s.Position);

            if (!s.MiddlePressed && !s.RightPressed)
            {
                CurrentTool.Instance.OnMouseMove(this, s);
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);

            var s = PointerState.From(e, this);
            _lastPointerState = s;
            _lastPointerRoot = CanvasToRoot(s.Position);

            if (e.InitialPressMouseButton == MouseButton.Left)
            {
                _isToolMouseDown = false;
                CurrentTool.Instance.OnMouseUp(this, s);
                // drag over: the drag may have cleared Bounds caches without a raise (e.g. the
                // drag-end re-round in ToolPointer), so revalidate the content bounds
                GraphicsList.RequestValidation();
            }
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            SetHoveredGraphic(null);
            CurrentTool.Instance?.OnMouseLeave(this);
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);

            _capturedPointer = null;
            if (_isToolMouseDown)
            {
                // nobody asked to leave the tool: only the gesture is lost
                CancelCurrentOperation(keepTool: KeepsTool);
            }
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);

            if (IsPanning)
                return;

            // the overlay is pinned 1:1 to the screen
            if (IsOverlayMode)
                return;

            // decision table #16, revised for issue #68: integer deltas are classic wheel notches
            // (±1 per notch on Windows) and step through the discrete zoom stops. Fractional deltas
            // must NOT be pooled toward a ±1.0 threshold — on macOS every external mouse delivers
            // small accelerated line fractions (the native backend divides non-precise deltas by 5
            // and precise/trackpad streams by 50), so the old accumulator silently swallowed dozens
            // of notches and then lurched a whole stop. Fractional input instead zooms smoothly and
            // proportionally, anchored at the pointer like the stepped path.
            var delta = e.Delta.Y;
            if (delta == Math.Floor(delta))
            {
                for (var i = 0; i < Math.Abs(delta); i++)
                    ZoomStep(Math.Sign(delta), e.GetPosition(this));
            }
            else
            {
                var newZoom = Math.Clamp(ContentScale * Math.Pow(2, delta), _zoomStops[0], MaxZoom);
                ApplyZoomAnchored(newZoom, e.GetPosition(this));
            }
        }

        private const double MaxZoom = 20;
        private static readonly double[] _zoomStops = { 0.1, 0.25, 0.50, 0.75, 1, 1.5, 2, 3 };

        /// <summary>The zoom one wheel notch away in <paramref name="direction"/>, or 0 when the
        /// current zoom is already at that end of the range.</summary>
        private double NextZoomStop(int direction)
        {
            double newZoom = 0;

            if (ContentScale > 2.99)
            {
                newZoom = ContentScale + (direction > 0 ? 1 : -1);
                if (newZoom > MaxZoom) newZoom = 0;
            }
            else if (direction > 0)
            {
                newZoom = _zoomStops.Where(z => z > ContentScale).Min();
            }
            else if (direction < 0 && ContentScale > 0.1)
            {
                newZoom = _zoomStops.Where(z => z < ContentScale).Max();
            }

            return newZoom;
        }

        private void ZoomStep(int direction, Point relativeMouse)
        {
            var newZoom = NextZoomStop(direction);
            if (newZoom == 0)
                return;

            ApplyZoomAnchored(newZoom, relativeMouse);
        }

        /// <summary>One wheel notch of zoom, anchored at the viewport center rather than the
        /// pointer: what the zoom buttons and keys do, where there is no pointer to anchor to.</summary>
        public void ZoomStepCentered(int direction)
        {
            var newZoom = NextZoomStop(direction);
            if (newZoom == 0)
                return;

            ZoomCentered(newZoom);
        }

        private void ApplyZoomAnchored(double newZoom, Point relativeMouse)
        {
            // Wheel zoom is anchored at the pointer position: the viewport point under the cursor
            // must not move. The render transform scales canvas-local coordinates by
            // ContentScale/DpiZoom (see UpdateScaleTransform), NOT by ContentScale — anchoring with
            // ContentScale alone only happens to be correct at 100% DPI, and drifts proportionally
            // to (DpiZoom - 1) everywhere else.
            // Anchor against ContentOffset, NOT _translateTransform: the transform is the *display*
            // value, floored to a whole device pixel for sharpness. Feeding that floored value back
            // in as the new offset discards the fractional part on every step, and because it is a
            // floor rather than a round the loss is signed — so repeated wheel clicks walked the
            // anchor steadily away from the pointer instead of jittering around it.
            var dpiZoom = DpiZoom;
            double absoluteX = relativeMouse.X * (ContentScale / dpiZoom) + ContentOffset.X;
            double absoluteY = relativeMouse.Y * (ContentScale / dpiZoom) + ContentOffset.Y;

            ContentScale = newZoom;

            ContentOffset = new Point(
                absoluteX - relativeMouse.X * (ContentScale / dpiZoom),
                absoluteY - relativeMouse.Y * (ContentScale / dpiZoom));
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            // Shift key replays a synthetic MouseMove, so any drag-based snapping will be updated.
            // Only the transition matters: Windows key auto-repeat delivers OnKeyDown continuously
            // while Shift is held, and re-running a drag step is not idempotent for every tool
            // (aspect-ratio resize re-derives from the graphic's *current* bounds, and a rotated
            // rectangle un-rotates the pointer about a center that has just moved), so a held Shift
            // made the shape creep with the pointer completely stationary.
            // The flag latches on the first key-down whether or not a drag is in progress, so that
            // Shift held from BEFORE the drag started cannot land a replay part-way through it.
            if (e.Key == Key.LeftShift || e.Key == Key.RightShift)
            {
                if (_shiftReplayed)
                    return;

                _shiftReplayed = true;

                if (IsMouseCaptured)
                    ReplayCachedPointerMove(addShift: true);
            }
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);

            // Shift key replays a synthetic MouseMove, so any drag-based snapping will be updated.
            // Releasing ONE of two held shift keys is not a transition: KeyModifiers still reports
            // Shift, so replaying un-shifted would pop the shape out of its constrained aspect for a
            // frame, and clearing the latch would re-arm the replay the next auto-repeat delivers.
            if ((e.Key == Key.LeftShift || e.Key == Key.RightShift) && (e.KeyModifiers & KeyModifiers.Shift) == 0)
            {
                _shiftReplayed = false;

                if (IsMouseCaptured)
                    ReplayCachedPointerMove(addShift: false);
            }
        }

        /// <summary>
        /// Replays the cached PointerState as a synthetic move with updated modifiers (decision
        /// table #8 — replaces WPF's synthesized MouseMove on Shift press/release mid-drag).
        /// The synthetic state carries a null Pointer so capture state is unchanged.
        /// </summary>
        private void ReplayCachedPointerMove(bool addShift)
        {
            if (_lastPointerState is not { } last)
                return;

            var modifiers = addShift ? last.Modifiers | KeyModifiers.Shift : last.Modifiers & ~KeyModifiers.Shift;

            // resolve the cached point through the transform as it is NOW, not as it was when the
            // point was cached — see _lastPointerRoot
            var position = _lastPointerRoot is { } root ? RootToCanvas(root) : last.Position;

            // null Pointer and Args ⇔ synthetic: no capture change, no new input sample to read
            var synthetic = new PointerState(position, modifiers, last.LeftPressed, last.MiddlePressed, last.RightPressed,
                                             null, last.Timestamp, null);
            _lastPointerState = synthetic;

            if (!synthetic.MiddlePressed && !synthetic.RightPressed)
            {
                CurrentTool.Instance.OnMouseMove(this, synthetic);
            }
        }

        /// <summary>Aborts the gesture in progress, leaves nothing selected and returns to the pointer,
        /// from a locked tool too (Escape). The overlay keeps its tool.</summary>
        public void CancelCurrentOperation() => CancelCurrentOperation(keepTool: IsOverlayMode);

        private void CancelCurrentOperation(bool keepTool)
        {
            if (Tool == ToolType.Pointer)
            {
                if (GraphicsList.Count > 0)
                {
                    if (GraphicsList[GraphicsList.Count - 1] is GraphicSelectionRectangle sel)
                    {
                        // Delete selection rectangle if it exists
                        GraphicsList.Remove(sel);
                    }
                    else
                    {
                        // Pointer tool moved or resized graphics object.
                        // Add this action to the history
                        AddCommandToHistory(false);
                    }
                }
            }
            else
            {
                // Delete last graphics object which is currently drawn
                CurrentTool.Instance.AbortOperation(this);
            }

            // the overlay's tools are sticky: cancelling aborts the gesture but keeps the tool
            // (and its cursor), and so does losing the pointer capture under a locked tool
            if (!keepTool)
                Tool = ToolType.Pointer;
            _isToolMouseDown = false;
            GraphicsList.RequestValidation(); // the gesture may have cleared Bounds caches without a raise

            this.ReleaseMouseCapture();
            if (keepTool)
                CurrentTool.Instance.SetCursor(this);
            else
                this.Cursor = HelperFunctions.DefaultCursor;
            UnselectAll();
        }

        /// <summary>Bare-key dispatch for the editor's tunnel handler: the tool first, then
        /// single-anchor deletion on a selected path. True when the key was consumed.</summary>
        public bool HandleToolKey(Key key)
        {
            if (CurrentTool.Instance.OnKeyDown(this, key))
                return true;

            // Enter confirms an image's crop and Escape cancels it, leaving the image selected.
            // Mid-drag, Escape keeps its usual abort-the-gesture path.
            if ((key == Key.Enter || key == Key.Escape) && !IsToolDragActive && SelectedCount == 1
                && GraphicsList.SelectedItems[0] is GraphicImage { Editing: true } img)
            {
                img.EndCrop(commit: key == Key.Enter);
                return true;
            }

            // the first Escape goes from an effect back to its image, the next one deselects that
            if (key == Key.Escape && !IsToolDragActive && SelectedEffect != null)
            {
                ClearEffectSelection();
                return true;
            }

            if ((key == Key.Delete || key == Key.Back) && SelectedCount == 1
                && GraphicsList.SelectedItems[0] is GraphicPath path && path.TryRemoveActiveAnchor())
            {
                AddCommandToHistory(false);
                return true;
            }

            return false;
        }

        internal void AddCommandToHistory(bool mergable)
        {
            // the guard is enforced HERE, not just at the callers (final-design §B.4): the
            // in-place restore resets selection/editing state, and side effects of that (e.g.
            // GraphicImage.IsSelected=false → EndCrop → AddCommandToHistory) must be inert
            // while an undo/redo/restore is applying — they would otherwise commit phantom
            // steps mid-restore
            if (_syncingState)
                return;
            // a crop is one step: the handle drags inside crop mode change the bounds but not
            // the Crop, and a snapshot of that half-done state restores (outside crop mode) as
            // the whole bitmap squeezed into the dragged bounds. GraphicImage.EndCrop commits
            // once crop mode has closed, taking every drag with it.
            if (IsCropOpen())
                return;
            _undoManager.AddCommandStep(mergable);
        }

        private bool IsCropOpen()
        {
            foreach (var g in GraphicsList.SelectedItems)
                if (g is GraphicImage { Editing: true })
                    return true;
            return false;
        }

        /// <summary>
        /// Fires any armed autosave trailing edge synchronously (final-design §B.6): if a merged
        /// scrub's 150ms debounce is still pending, the live document is serialized once and
        /// <see cref="StateUpdated"/> raised before this returns. Called by EditorWindow during
        /// teardown (before it flushes its background graphics.json writer) and on
        /// DetachedFromVisualTree, so the latest committed state always reaches disk.
        /// </summary>
        public void FlushPendingState() => _autosaveThrottle.Flush();

        /// <summary>Serializes the undo chain for history.json (MIGRATION.md §8.8); the autosave
        /// throttle attaches it to every <see cref="StateUpdated"/> raise that carries a
        /// document, so graphics.json and history.json always land as a consistent pair.</summary>
        internal JsonObject SerializeHistory() => _undoManager.SerializeHistory();

        /// <summary>
        /// Rehydrates undo/redo history persisted alongside a graphics.json document (session
        /// reopen — MIGRATION.md §8.8). Call immediately after <see cref="RestoreState"/> with
        /// the same state object: the history is accepted only if replaying its baseline to its
        /// saved cursor reproduces <paramref name="expectedState"/> exactly (graphics.json
        /// remains the authority; null compares against the live document), and is discarded
        /// silently otherwise — identical to opening with no history file. The load boundary is
        /// never mergable: the first commit after a successful rehydrate starts a fresh merge
        /// chain. Raises no <see cref="StateUpdated"/> (contract #23 extends to history loading).
        /// </summary>
        public bool TryRestoreHistory(JsonObject history, JsonObject expectedState = null)
        {
            var ok = _undoManager.TryRehydrateHistory(history, expectedState ?? UndoManager.SerializeDocument(this));
            if (ok)
                RequeryCommands(); // Undo/Redo CanExecute now reflect the rehydrated chain
            return ok;
        }

        /// <summary>Raises <see cref="StateUpdated"/>; the autosave throttle is the only caller
        /// (every payload funnels through the §B.6 policy).</summary>
        internal void RaiseStateUpdated(StateChangedEventArgs e) => StateUpdated?.Invoke(this, e);

        /// <summary>The throttle skips building the history payload (and its emission caches)
        /// when nothing consumes the event — e.g. headless/benchmark canvases.</summary>
        internal bool HasStateUpdatedSubscribers => StateUpdated != null;

        /// <summary>
        /// Companion to <see cref="GraphicCollection.ConsumeDirty"/> (final-design §B.2): true if
        /// a document-level property (ArtworkBackground, the measure units) changed since the last
        /// consume. Read by the history engine at commit.
        /// </summary>
        internal bool ConsumeDocumentDirty()
        {
            var dirty = _documentDirtySinceCommit;
            _documentDirtySinceCommit = false;
            return dirty;
        }

        // ====================================================================
        // Mouse capture (decision table #6)
        // ====================================================================

        internal bool IsMouseCaptured => _capturedPointer != null;

        internal void CaptureMouse(IPointer pointer)
        {
            if (pointer == null)
                return; // synthetic replay — capture state is unchanged
            _capturedPointer = pointer;
            pointer.Capture(this);
        }

        internal void ReleaseMouseCapture()
        {
            var pointer = _capturedPointer;
            _capturedPointer = null;
            if (pointer != null && ReferenceEquals(pointer.Captured, this))
            {
                pointer.Capture(null);
            }
        }

        // ====================================================================
        // Zoom / pan
        // ====================================================================

        public DpiScale CanvasUiElementScale
        {
            get
            {
                var dpi = DpiZoom;
                return new DpiScale(dpi * (1 / ContentScale), dpi * (1 / ContentScale));
            }
        }

        internal double DpiZoom => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

        private Point CanvasToRoot(Point canvasPt) =>
            this.TranslatePoint(canvasPt, (Visual)TopLevel.GetTopLevel(this) ?? this) ?? canvasPt;

        private Point RootToCanvas(Point rootPt) =>
            ((Visual)TopLevel.GetTopLevel(this) ?? this).TranslatePoint(rootPt, this) ?? rootPt;

        /// <summary>
        /// Re-applies every scaling-derived value after the window moves to a monitor with different
        /// DPI. UpdateScaleTransform alone is not enough: the display translate is still floored onto
        /// the OLD monitor's device-pixel grid (so raster content renders soft until the next pan or
        /// zoom happens to re-floor it), and the clickable hit surface still pairs the new scale with
        /// geometry sized for the old one, which can leave dead zones for the pointer.
        /// </summary>
        public void UpdateForScalingChange()
        {
            if (_scaleTransform2 == null)
                return;

            // the overlay follows the monitor's scaling 1:1 rather than keeping a zoom of its own
            if (IsOverlayMode)
            {
                ApplyOverlayScale();
                return;
            }

            UpdateScaleTransform();

            var dpiZoom = DpiZoom;
            _translateTransform.X = Math.Floor(ContentOffset.X * dpiZoom) / dpiZoom;
            _translateTransform.Y = Math.Floor(ContentOffset.Y * dpiZoom) / dpiZoom;

            UpdateClickableSurface();
        }

        protected override void OnLoaded(RoutedEventArgs e)
        {
            base.OnLoaded(e);

            // Full scaling refresh, not just the scale transform: DpiZoom falls back to 1.0 while
            // detached, so a ContentOffset restored before attach was floored onto the logical grid
            // rather than the monitor's device-pixel grid. On a >100% monitor that leaves restored
            // sessions rendering soft until the first pan or zoom happens to re-floor it.
            UpdateForScalingChange();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            // teardown flush (final-design §B.6): a debounced scrub tail must not die with the
            // visual tree — serialize and raise StateUpdated now so the session writer gets it
            FlushPendingState();
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);

            // the overlay's origin is the screen's: no recentering shift and no auto-fit, but the
            // hit surface still has to grow with the window
            if (IsOverlayMode)
            {
                ContentOffset = default;
                UpdateClickableSurface();
                return;
            }

            bool isAutoFit = _isAutoFit;
            ContentOffset = new Point(
                ContentOffset.X + e.NewSize.Width / 2 - e.PreviousSize.Width / 2,
                ContentOffset.Y + e.NewSize.Height / 2 - e.PreviousSize.Height / 2);
            if (isAutoFit)
                ZoomPanAuto();
        }

        public void UpdateClickableSurface()
        {
            if (_scaleTransform2 == null)
                return;

            // _clickable is an element that simply spans the entire visible canvas area
            // this is necessary because the "real" canvas element may actually not even be on screen
            // (for example, if the current translation is large) and if that's the case, we would not
            // receive any mouse events.

            // the parallax calculation here is to give the effect that the background is moving when the
            // canvas is being dragged (despite it actually being stationary and fixed to the viewport)
            double parallaxSize = 100 * _scaleTransform2.ScaleX;
            var xp = ((_translateTransform.X % parallaxSize) - parallaxSize) / _scaleTransform2.ScaleX;
            var yp = ((_translateTransform.Y % parallaxSize) - parallaxSize) / _scaleTransform2.ScaleY;

            // this is to "undo" the current zoom/pan transform on the canvas
            Canvas.SetLeft(_clickable, -_translateTransform.X / _scaleTransform2.ScaleX + xp);
            Canvas.SetTop(_clickable, -_translateTransform.Y / _scaleTransform2.ScaleY + yp);
            _clickable.Width = Bounds.Width / _scaleTransform2.ScaleX + Math.Abs(xp);
            _clickable.Height = Bounds.Height / _scaleTransform2.ScaleY + Math.Abs(yp);
        }

        public void UpdateScaleTransform()
        {
            if (_scaleTransform2 == null)
                return;

            double adjustment = 1 / DpiZoom; // undo the current dpi zoom so screenshots appear sharp

            _scaleTransform2.ScaleX = ContentScale * adjustment;
            _scaleTransform2.ScaleY = ContentScale * adjustment;

            // ui controls (resize handles) scale with canvas zoom + dpi
            GraphicsList.Dpi = CanvasUiElementScale;

            ApplyZoomSampling();
        }

        /// <summary>
        /// Sets how every bitmap in the canvas is sampled for the current zoom. Set on the canvas
        /// itself, it reaches the graphics drawn inside it: Avalonia merges render options outer
        /// first, so an Unspecified child keeps this value. <see cref="ContentScale"/> is device
        /// pixels per image pixel (the DPI is undone in <see cref="UpdateScaleTransform"/>), so
        /// above 1 the image is magnified. Nearest-neighbor applies only then; below 1 it would drop
        /// pixels, so Unspecified (bilinear) stays.
        /// </summary>
        private void ApplyZoomSampling()
        {
            var mode = ZoomSampling == ZoomSampling.Sharp && ContentScale > 1
                ? BitmapInterpolationMode.None
                : BitmapInterpolationMode.Unspecified;
            if (RenderOptions.GetBitmapInterpolationMode(this) != mode)
                RenderOptions.SetBitmapInterpolationMode(this, mode);
        }

        private void InitializeZoom()
        {
            TransformGroup group = new TransformGroup();
            _scaleTransform2 = new ScaleTransform();
            group.Children.Add(_scaleTransform2);
            _translateTransform = new TranslateTransform();
            group.Children.Add(_translateTransform);
            RenderTransform = group;
            // decision table #15: Avalonia defaults to center; WPF implicitly used the top-left
            RenderTransformOrigin = new RelativePoint(0.0, 0.0, RelativeUnit.Relative);
        }

        public void ZoomPanFit()
        {
            var rect = GraphicsList.ContentBounds;
            var dpiZoom = DpiZoom;
            ContentScale = Math.Min(Bounds.Width / rect.Width * dpiZoom, Bounds.Height / rect.Height * dpiZoom);
            ZoomPanCenter();
        }

        public void ZoomPanActualSize(double zoom = 1d)
        {
            ContentScale = zoom;
            ZoomPanCenter();
        }

        /// <summary>
        /// Returns to 100% zoom anchored at the viewport center, so the part of the drawing being
        /// looked at stays put. If that would leave too little of the drawing on screen (less than
        /// a tenth of what could be visible), falls back to <see cref="ZoomPanActualSize"/>, which
        /// also recenters the drawing. Used by the toolbar's zoom reset dot.
        /// </summary>
        public void ZoomReset()
        {
            const double newZoom = 1d;
            var rect = GraphicsList.ContentBounds;
            if (rect.Width <= 0 || rect.Height <= 0 || Bounds.Width <= 0 || Bounds.Height <= 0)
            {
                ZoomPanActualSize(newZoom);
                return;
            }

            var offset = CenteredZoomOffset(newZoom);
            var newScale = newZoom / DpiZoom;

            var left = rect.Left * newScale + offset.X;
            var top = rect.Top * newScale + offset.Y;
            var right = rect.Right * newScale + offset.X;
            var bottom = rect.Bottom * newScale + offset.Y;
            var visibleArea = Math.Max(0, Math.Min(right, Bounds.Width) - Math.Max(left, 0))
                * Math.Max(0, Math.Min(bottom, Bounds.Height) - Math.Max(top, 0));

            // measured against the smaller of drawing and viewport, so a small drawing that is
            // fully on screen never triggers the recenter just for being small
            var possibleArea = Math.Min((right - left) * (bottom - top), Bounds.Width * Bounds.Height);
            if (visibleArea < possibleArea * 0.1)
            {
                ZoomPanActualSize(newZoom);
                return;
            }

            ContentScale = newZoom;
            ContentOffset = offset;
        }

        /// <summary>Zooms to <paramref name="newZoom"/> keeping the canvas point under the
        /// viewport center fixed (no other pan).</summary>
        public void ZoomCentered(double newZoom)
        {
            if (newZoom == ContentScale)
                return;
            if (Bounds.Width <= 0 || Bounds.Height <= 0)
            {
                ContentScale = newZoom;
                return;
            }

            var offset = CenteredZoomOffset(newZoom);
            ContentScale = newZoom;
            ContentOffset = offset;
        }

        /// <summary>The ContentOffset that keeps the canvas point under the viewport center fixed
        /// when the zoom changes from the current one to <paramref name="newZoom"/>.</summary>
        private Point CenteredZoomOffset(double newZoom)
        {
            // canvas space -> viewport space is v = c * scale + ContentOffset (see EnsureVisible)
            var dpiZoom = DpiZoom;
            var oldScale = ContentScale / dpiZoom;
            var newScale = newZoom / dpiZoom;
            var cx = Bounds.Width / 2;
            var cy = Bounds.Height / 2;
            return new Point(
                cx - (cx - ContentOffset.X) / oldScale * newScale,
                cy - (cy - ContentOffset.Y) / oldScale * newScale);
        }

        public void ZoomPanCenter()
        {
            var rect = GraphicsList.ContentBounds;
            var scale = ContentScale / DpiZoom;
            var x = Bounds.Width / 2 - rect.Width * scale / 2 - rect.Left * scale;
            var y = Bounds.Height / 2 - rect.Height * scale / 2 - rect.Top * scale;
            ContentOffset = new Point(x, y);
        }

        /// <summary>
        /// Pans (never zooms) so <paramref name="g"/> is fully on screen. The shift is the smallest
        /// one that brings the graphic inside the viewport with a small margin; a graphic too big to
        /// fit is centered instead, unless it already covers the whole viewport, in which case
        /// nothing moves. Used by the layers panel so selecting an off-screen row reveals it.
        /// </summary>
        public void EnsureVisible(GraphicBase g, double padding = 16)
        {
            if (g != null)
                EnsureVisible(g.Bounds, padding);
        }

        /// <summary>The same for an effect: the part of its image it covers, or the whole image for
        /// one that is not about a part.</summary>
        public void EnsureVisible(GraphicImage image, string effectId)
        {
            if (image?.FindEffect(effectId) is { } effect)
                EnsureVisible(image.GetEffectOutline(effect)?.Bounds ?? image.Bounds, 16);
        }

        private void EnsureVisible(Rect b, double padding)
        {
            if (Bounds.Width <= 0 || Bounds.Height <= 0)
                return;

            // canvas space -> viewport space is v = c * scale + ContentOffset, with the same
            // s = ContentScale/DpiZoom the rest of the zoom/pan code uses
            var scale = ContentScale / DpiZoom;
            var offset = ContentOffset;

            var dx = PanShift(b.Left * scale + offset.X, b.Width * scale, Bounds.Width, padding);
            var dy = PanShift(b.Top * scale + offset.Y, b.Height * scale, Bounds.Height, padding);
            if (dx == 0 && dy == 0)
                return;

            ContentOffset = new Point(offset.X + dx, offset.Y + dy);
        }

        /// <summary>One axis of <see cref="EnsureVisible"/>: how far the viewport-space span
        /// [start, start+size] must move to sit inside [0, viewport].</summary>
        private static double PanShift(double start, double size, double viewport, double padding)
        {
            double end = start + size;

            if (size > viewport)
            {
                // cannot fit: leave it alone while it spans the whole viewport, otherwise center it
                if (start <= 0 && end >= viewport)
                    return 0;

                return (viewport - size) / 2 - start;
            }

            // never let the margin push the graphic back out of the viewport it just fit into
            padding = Math.Min(padding, (viewport - size) / 2);

            if (start < padding)
                return padding - start;
            if (end > viewport - padding)
                return viewport - padding - end;

            return 0;
        }

        public void ZoomPanAuto()
        {
            var artBounds = GraphicsList.ContentBounds;
            var dpiZoom = DpiZoom;
            if (Bounds.Height * dpiZoom > artBounds.Height && Bounds.Width * dpiZoom > artBounds.Width)
                ZoomPanActualSize();
            else
                ZoomPanFit();
            _isAutoFit = true;
        }
    }
}
