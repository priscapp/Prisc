using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Avalonia.Media;

namespace Prisc.Config
{
    /// <summary>
    /// Which chrome the image and video editors wear. Not a theme (that is light/dark, and this
    /// is orthogonal to it) — it is how much room the editors' own tool surfaces take.
    /// </summary>
    public enum EditorLayout
    {
        [Description("Modern")]
        Modern,

        [Description("Compact")]
        Compact,
    }

    /// <summary>
    /// What an editor's tool strip does when it has more tools than room: wrap them onto a second
    /// lane (the original behaviour), or keep one lane and move the rest behind a "more" button.
    /// </summary>
    public enum ToolbarOverflow
    {
        [Description("Wrap")]
        Wrap,

        [Description("Hide")]
        Hide,
    }

    /// <summary>
    /// How the image editor samples bitmaps when it shows them magnified (zoom above 100%). Below
    /// 100% both are bilinear: nearest-neighbor minification drops pixels, so text and thin lines
    /// break up and shimmer as the view pans.
    /// </summary>
    public enum ZoomSampling
    {
        [Description("Smooth (Bilinear)")]
        Smooth,

        [Description("Sharp (Nearest neighbor)")]
        Sharp,
    }

    public class SavedToolSettings : SimpleNotifyObject
    {
        public Color ObjectColor
        {
            get => _objectColor ?? Colors.Red;
            set => Set(ref _objectColor, value);
        }

        public double LineWidth
        {
            get => _lineWidth ?? 3d;
            set => Set(ref _lineWidth, value);
        }

        public string FontFamily
        {
            get => _fontFamily ?? EditorFonts.Text;
            set => Set(ref _fontFamily, value);
        }

        public double FontSize
        {
            get => _fontSize ?? EditorFonts.TextSize;
            set => Set(ref _fontSize, value);
        }

        public FontStyle FontStyle
        {
            get => _fontStyle ?? FontStyle.Normal;
            set => Set(ref _fontStyle, value);
        }

        public FontWeight FontWeight
        {
            get => _fontWeight ?? FontWeight.Normal;
            set => Set(ref _fontWeight, value);
        }

        public FontStretch FontStretch
        {
            get => _fontStretch ?? FontStretch.Normal;
            set => Set(ref _fontStretch, value);
        }

        public double BlurRadius
        {
            get => _blurRadius ?? 8d;
            set => Set(ref _blurRadius, value);
        }

        public double CornerRadius
        {
            get => _cornerRadius ?? 0d;
            set => Set(ref _cornerRadius, value);
        }

        public LineDashStyle DashStyle
        {
            get => _dashStyle ?? LineDashStyle.Solid;
            set => Set(ref _dashStyle, value);
        }

        public ObscureMode ObscureMode
        {
            get => _obscureMode ?? ObscureMode.Mosaic;
            set => Set(ref _obscureMode, value);
        }

        /// <summary>Background fill of new text. Transparent by default: the old note-card yellow
        /// at zero alpha, so raising the alpha brings back a card.</summary>
        public Color FillColor
        {
            get => _fillColor ?? Color.FromArgb(0, 0xFF, 0xFF, 0xCB);
            set => Set(ref _fillColor, value);
        }

        /// <summary>New text picks its own fill (cycling pastel note cards, each slightly tilted)
        /// instead of <see cref="FillColor"/>. Off by default. (Not the old <c>AutoColor</c> key,
        /// which defaulted on and so is still stored as true in older settings files.)</summary>
        public bool AutoFill
        {
            get => _autoFill ?? false;
            set => Set(ref _autoFill, value);
        }

        /// <summary>Uniform size multiplier of new sticky notes (paper, text and limits alike).</summary>
        public double Scale
        {
            get => _scale ?? 1d;
            set => Set(ref _scale, value);
        }

        /// <summary>The tool starts out locked each time it is picked up in the image editor: it stays
        /// active after use instead of going back to the pointer. Only the starting state; toggling
        /// the lock in the editor never writes it.</summary>
        public bool Locked
        {
            get => _locked ?? false;
            set => Set(ref _locked, value);
        }

        public const double DefaultTolerance = 10;

        /// <summary>How far from the clicked color a bucket fill reaches, in percent.</summary>
        public double Tolerance
        {
            get => _tolerance ?? DefaultTolerance;
            set => Set(ref _tolerance, value);
        }

        /// <summary>Whether a bucket fill stays within the connected area that was clicked, or takes
        /// every match in the image.</summary>
        public bool Contiguous
        {
            get => _contiguous ?? true;
            set => Set(ref _contiguous, value);
        }

        /// <summary>Soft corners for new outlined rectangles (≈ 4× the default stroke).</summary>
        public const double DefaultRectangleCornerRadius = 12;

        /// <summary>New brush strokes: twice the shared default width.</summary>
        public const double DefaultBrushLineWidth = 6;

        /// <summary>New highlighter strokes: a tip tall enough to cover a line of text.</summary>
        public const double DefaultHighlighterLineWidth = 20;

        /// <summary>New highlighter strokes: fluorescent yellow. The ink is multiplied into the
        /// artwork, so this is the colour white paper turns, dark text stays dark, and the alpha
        /// is the ink's strength.</summary>
        public static readonly Color DefaultHighlighterColor = Color.FromArgb(235, 248, 255, 20);

        /// <summary>A fresh settings entry for <paramref name="tool"/>: the shared defaults, plus the
        /// few tools whose defaults differ.</summary>
        public static SavedToolSettings CreateDefault(ToolType tool)
        {
            var settings = new SavedToolSettings();
            if (tool == ToolType.Rectangle)
                settings._cornerRadius = DefaultRectangleCornerRadius;

            if (tool == ToolType.Count)
            {
                settings._fontFamily = EditorFonts.Numeric;
                settings._fontSize = EditorFonts.NumericSize;
                settings._fontWeight = EditorFonts.NumericWeight;
            }

            // freehand ink reads thin at the shared default
            if (tool == ToolType.Brush)
                settings._lineWidth = DefaultBrushLineWidth;

            if (tool == ToolType.Highlighter)
            {
                settings._lineWidth = DefaultHighlighterLineWidth;
                settings._objectColor = DefaultHighlighterColor;
            }

            return settings;
        }

        /// <summary>Puts every value back to <paramref name="tool"/>'s defaults in place, so whatever
        /// is bound to this instance (an open editor's property bar, the settings window) follows
        /// rather than being left holding an orphaned copy.</summary>
        public void ResetToDefault(ToolType tool)
        {
            var d = CreateDefault(tool);
            ObjectColor = d.ObjectColor;
            LineWidth = d.LineWidth;
            FontFamily = d.FontFamily;
            FontSize = d.FontSize;
            FontStyle = d.FontStyle;
            FontWeight = d.FontWeight;
            FontStretch = d.FontStretch;
            BlurRadius = d.BlurRadius;
            CornerRadius = d.CornerRadius;
            DashStyle = d.DashStyle;
            ObscureMode = d.ObscureMode;
            FillColor = d.FillColor;
            AutoFill = d.AutoFill;
            Scale = d.Scale;
            Locked = d.Locked;
            Tolerance = d.Tolerance;
            Contiguous = d.Contiguous;
        }

        /// <summary>A detached copy (no PropertyChanged subscribers carried over), keeping which
        /// values are set and which still fall back to the defaults.</summary>
        public SavedToolSettings Clone() => new()
        {
            _fontStretch = _fontStretch,
            _fontWeight = _fontWeight,
            _fontStyle = _fontStyle,
            _fontSize = _fontSize,
            _fontFamily = _fontFamily,
            _lineWidth = _lineWidth,
            _objectColor = _objectColor,
            _blurRadius = _blurRadius,
            _cornerRadius = _cornerRadius,
            _dashStyle = _dashStyle,
            _obscureMode = _obscureMode,
            _scale = _scale,
            _fillColor = _fillColor,
            _autoFill = _autoFill,
            _locked = _locked,
            _tolerance = _tolerance,
            _contiguous = _contiguous,
        };

        private FontStretch? _fontStretch;
        private FontWeight? _fontWeight;
        private FontStyle? _fontStyle;
        private double? _fontSize;
        private string _fontFamily;
        private double? _lineWidth;
        private Color? _objectColor;
        private double? _blurRadius;
        private double? _cornerRadius;
        private LineDashStyle? _dashStyle;
        private ObscureMode? _obscureMode;
        private double? _scale;
        private Color? _fillColor;
        private bool? _autoFill;
        private bool? _locked;
        private double? _tolerance;
        private bool? _contiguous;
    }

    public class SettingsEditor : SimpleNotifyObject
    {
        [Category("Sessions")]
        [DisplayName("Restore sessions on startup")]
        [Description("Reopen editors left open when Prisc restarts or the computer shuts down.")]
        public bool RestoreSessionsOnPriscStart
        {
            get => _restoreSessionsOnPriscStart;
            set => Set(ref _restoreSessionsOnPriscStart, value);
        }

        /// <summary>
        /// Chrome for the image and video editors. Not a theme — this is picked up live by editors
        /// that are already open, so the two looks can be compared side by side.
        /// </summary>
        [Category("Toolbars")]
        [DisplayName("Layout")]
        [Description("Modern uses floating rounded toolbars, Compact a denser flat look.")]
        public EditorLayout EditorLayout
        {
            get => _editorLayout;
            set => Set(ref _editorLayout, value);
        }

        /// <summary>
        /// What the editors' tool strips do with tools that do not fit. Picked up live, like
        /// <see cref="EditorLayout"/>, which it sits beside in both editors' customize flyouts.
        /// </summary>
        [Category("Toolbars")]
        [DisplayName("Toolbar overflow")]
        [Description("What toolbars do with tools that do not fit.")]
        public ToolbarOverflow EditorToolbarOverflow
        {
            get => _editorToolbarOverflow;
            set => Set(ref _editorToolbarOverflow, value);
        }

        /// <summary>The video editor only exists in Studio recording mode, so the row follows the
        /// Recording page's mode.</summary>
        [Category("Video Editor")]
        [VisibleWhen(nameof(SettingsRecording.Mode), RecordingMode.Studio, Section = nameof(SettingsRoot.Recording))]
        [DisplayName("Capture media keys in video editor")]
        [Description("Use the media keys to play, pause and step frames while the video editor is focused.")]
        public bool CaptureMediaKeys
        {
            get => _captureMediaKeys;
            set => Set(ref _captureMediaKeys, value);
        }

        [Category("Image Editor")]
        [DisplayName("Canvas background")]
        [Description("Color shown behind transparent areas of an image.")]
        public Color CanvasBackground
        {
            get => _canvasBackground;
            set => Set(ref _canvasBackground, value);
        }

        /// <summary>Picked up live by open editors. Only applies above 100% zoom (see
        /// <see cref="Config.ZoomSampling"/>).</summary>
        [Category("Image Editor")]
        [DisplayName("Zoom rendering")]
        [Description("How pixels look when you zoom in past 100%. Sharp shows each pixel as a hard-edged square.")]
        public ZoomSampling ZoomSampling
        {
            get => _zoomSampling;
            set => Set(ref _zoomSampling, value);
        }

        [Browsable(false)]
        public int StartupPadding
        {
            get => _startupPadding;
            set => Set(ref _startupPadding, value);
        }

        [Category("Image Editor")]
        [DisplayName("Tool defaults")]
        [Description("Each drawing tool remembers the style you last drew with. Change or reset any of them here, or lock a tool to keep it active after use.")]
        [ConfigurationKeyName("ToolsV2"), JsonPropertyName("ToolsV2")] // V2: reset for everyone after the tool rework
        public Dictionary<ToolType, SavedToolSettings> Tools
        {
            get => _tools;
            set => Set(ref _tools, value);
        }

        /// <summary>The user's own save presets, listed under the built-ins
        /// (<see cref="ImageSavePreset.BuiltIns"/>, which are never stored) in Save's menu. Empty by
        /// default. Replace the list rather than mutating it, so the change is raised; the presets
        /// are records, so an edit is a <c>with</c> copy. The setter drops nulls and entries whose
        /// id is a built-in's: the migration of 17f73f7d's files, which stored the four built-ins
        /// here as editable seeds. Still written under that build's key, so its custom presets
        /// carry over.</summary>
        [Category("Image Editor")]
        [DisplayName("Save presets")]
        [Description("Presets in Save's menu. Add your own here, or save one from More options.")]
        [ConfigurationKeyName("ImageSavePresets"), JsonPropertyName("ImageSavePresets")]
        public List<ImageSavePreset> CustomImageSavePresets
        {
            get => _customImageSavePresets;
            set => Set(ref _customImageSavePresets,
                (value ?? new List<ImageSavePreset>()).Where(p => p != null && !ImageSavePreset.IsBuiltInId(p.Id)).ToList());
        }

        /// <summary>The preset Save's menu checks for a session that has not saved yet: the one
        /// the last save used. <see cref="Guid.Empty"/> when that came from "More options…" with
        /// values matching no preset (see <see cref="LastCustomSaveOptions"/>). Written even then,
        /// so "More options…" is remembered too.</summary>
        [Browsable(false)]
        public Guid LastSavePresetId
        {
            get => _lastSavePresetId;
            set => Set(ref _lastSavePresetId, value);
        }

        /// <summary>The values the save options dialog was last accepted with, which it opens on
        /// next time when nothing closer (the session's own) applies. Prefills the dialog only:
        /// Save never encodes with it (a session's ad-hoc values are its own, in its session file).
        /// Null until the dialog has been used.</summary>
        [Browsable(false)]
        public ImageSavePreset LastCustomSaveOptions
        {
            get => _lastCustomSaveOptions;
            set => Set(ref _lastCustomSaveOptions, value);
        }

        /// <summary>The preset Copy encodes the clipboard image with (and the file it offers
        /// alongside it): a built-in or a custom preset. When the preset is deleted, Maximum
        /// quality stands in.</summary>
        [Category("Image Editor")]
        [DisplayName("Copy with")]
        [Description("Copy shrinks and compresses the image the same way, and also puts it on the clipboard as a file, so chat apps attach the smaller file.")]
        public Guid DefaultCopyPresetId
        {
            get => _defaultCopyPresetId;
            set => Set(ref _defaultCopyPresetId, value);
        }

        /// <summary>
        /// Default for <see cref="RegisterExplorerEditVerb"/>: the same as the upload entry's
        /// (<see cref="SettingsGeneral.DefaultRegisterExplorerContextMenu"/>) — Windows-only, and
        /// never in debug builds, which are not installed and so cannot register anything.
        /// </summary>
        public static bool DefaultRegisterExplorerEditVerb { get; } =
#if DEBUG
            false;
#else
            OperatingSystem.IsWindows();
#endif

        /// <summary>"Edit with Prisc" in Explorer's right-click menu: the shell extension's edit
        /// verb, shown or hidden by the <c>EditVerb</c> flag (the extension itself, with Prisc's
        /// "Open with" entries, is registered whenever Prisc is installed). macOS has no such verb;
        /// it lists Prisc under Open With from the bundle's own document types.</summary>
        [Category("Image Editor")]
        [HiddenOnMacOS]
        [DisplayName("Add 'Edit with Prisc' to Explorer")]
        [Description("Shows 'Edit with Prisc' when you right-click an image or a video in Explorer. Prisc is listed under 'Open with' either way; your default apps are not changed.")]
        public bool RegisterExplorerEditVerb
        {
            get => _registerExplorerEditVerb;
            set => Set(ref _registerExplorerEditVerb, value);
        }

        /// <summary>The video editor's own render presets, edited on this page beside the image
        /// editor's (they live in <see cref="SettingsVideoEditor.RenderUserPresets"/>). Holds no
        /// value: it only gives the settings page a row to place the list at. Not written.</summary>
        [Category("Video Editor")]
        [VisibleWhen(nameof(SettingsRecording.Mode), RecordingMode.Studio, Section = nameof(SettingsRoot.Recording))]
        [DisplayName("Render presets")]
        [Description("Presets in Render's menu. Add your own here, or save one from More options.")]
        [JsonIgnore]
        public SettingsPlaceholder RenderPresets => SettingsPlaceholder.Instance;

        /// <summary>Every save preset, as Save's menu lists them: the built-ins, then the user's.</summary>
        public IReadOnlyList<ImageSavePreset> AllImageSavePresets() =>
            ImageSavePreset.BuiltIns.Concat(CustomImageSavePresets ?? Enumerable.Empty<ImageSavePreset>()).ToList();

        /// <summary>The preset Copy uses: <see cref="DefaultCopyPresetId"/>'s (built-in or custom),
        /// or Maximum quality when that one was deleted.</summary>
        public ImageSavePreset ResolveCopyPreset() =>
            ImageSaveFormats.Find(AllImageSavePresets(), DefaultCopyPresetId) ?? ImageSavePreset.MaximumQuality;

        [Category("Sessions")]
        [DisplayName("Delete sessions after")]
        [Description("Remove captures older than this from Recent, except starred items.")]
        public TimeOption DeleteSessionsAfter
        {
            get => _deleteSessionsAfter;
            set => Set(ref _deleteSessionsAfter, value);
        }

        // NOTE: there is deliberately no SidebarVisible setting. The layers sidebar is per-editor-
        // window view state, not a preference: it always opens closed and toggling it affects only
        // the window you toggled it in. Only its width is remembered.

        [Browsable(false)]
        public double SidebarWidth
        {
            get => _sidebarWidth;
            set => Set(ref _sidebarWidth, value);
        }

        [Browsable(false)]
        [ConfigurationKeyName("ToolbarOrderV2"), JsonPropertyName("ToolbarOrderV2")] // V2: reset for everyone after the tool rework
        public List<string> ToolbarOrder
        {
            get => _toolbarOrder;
            set => Set(ref _toolbarOrder, value);
        }

        [Browsable(false)]
        [ConfigurationKeyName("HiddenToolsV2"), JsonPropertyName("HiddenToolsV2")] // V2: reset for everyone after the tool rework
        public List<string> HiddenTools
        {
            get => _hiddenTools;
            set => Set(ref _hiddenTools, value);
        }

        /// <summary>The tool last picked from the strip's "more" menu, by key. With
        /// <see cref="EditorToolbarOverflow"/> set to Hide, it keeps the last slot
        /// on the strip whenever its own place in the order has been cut off. Null for none.</summary>
        [Browsable(false)]
        public string PinnedOverflowTool
        {
            get => _pinnedOverflowTool;
            set => Set(ref _pinnedOverflowTool, value);
        }

        /// <summary>Raises a change for <see cref="Tools"/> after one of its entries changed in place,
        /// so whoever persists this object on change (the settings window) saves it. The entries
        /// are not watched individually.</summary>
        public void NotifyToolSettingsChanged() => OnPropertyChanged(nameof(Tools));

        /// <summary>Lazily creates the per-tool settings entry (replaces the old AutoDictionary
        /// indexer behavior).</summary>
        public SavedToolSettings GetToolSettings(ToolType tool)
        {
            if (!_tools.TryGetValue(tool, out var settings) || settings == null)
                _tools[tool] = settings = SavedToolSettings.CreateDefault(tool);
            return settings;
        }

        private Color _canvasBackground = Colors.Transparent;
        private ZoomSampling _zoomSampling = ZoomSampling.Smooth;
        private int _startupPadding = 30;
        private TimeOption _deleteSessionsAfter = new TimeOption(30, TimeOptionUnit.Days);
        private Dictionary<ToolType, SavedToolSettings> _tools = new Dictionary<ToolType, SavedToolSettings>();
        private bool _restoreSessionsOnPriscStart = true;
        private double _sidebarWidth = 230;
        private List<string> _toolbarOrder;
        private List<string> _hiddenTools;
        private string _pinnedOverflowTool;
        private EditorLayout _editorLayout = EditorLayout.Modern;
        private ToolbarOverflow _editorToolbarOverflow = ToolbarOverflow.Wrap;
        private bool _captureMediaKeys;
        private List<ImageSavePreset> _customImageSavePresets = new List<ImageSavePreset>();
        private Guid _lastSavePresetId = ImageSavePreset.MaximumQualityId;
        private ImageSavePreset _lastCustomSaveOptions;
        private Guid _defaultCopyPresetId = ImageSavePreset.MaximumQualityId;
        private bool _registerExplorerEditVerb = DefaultRegisterExplorerEditVerb;
    }
}
