using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Prisc.Config;
using Prisc.Config.Presets;
using Prisc.UI.Controls;
using Prisc.UI.Controls.Presets;
using Prisc.UI.Helpers;
using Prisc.UI.Services;
using Prisc.VideoSDK.Editing;

namespace Prisc.UI.VideoEditor
{
    /// <summary>What the render dialog needs to know about the project it is about to render: the
    /// canvas the edit composes into, the fastest frame rate it can be rendered at, and how long the
    /// edit runs. All of it is shown (the footer's "0:42 · 1920×1080 · 60 fps"); the canvas decides
    /// which size caps could shrink the output at all, and the rate which frame-rate caps could.</summary>
    /// <param name="WidthPx">Output canvas width in pixels.</param>
    /// <param name="HeightPx">Output canvas height in pixels.</param>
    /// <param name="FpsNum">Numerator of the frame-rate ceiling (<see cref="RenderFrameRate.Ceiling"/>):
    /// the fastest clip, what "Actual" renders at.</param>
    /// <param name="FpsDen">Its denominator.</param>
    /// <param name="Duration">How long the rendered video will be.</param>
    public readonly record struct RenderProjectInfo(int WidthPx, int HeightPx, int FpsNum, int FpsDen, TimeSpan Duration);

    /// <summary>
    /// The "Render video" dialog behind the Render menu's "More options…" row: every field of a
    /// render preset (<see cref="RenderPresetFields"/>, the settings list's own, here built with
    /// the project so caps that cannot shrink it are disabled and the size and rate the file will
    /// have are captioned), where the file goes, and "save these settings as a new preset". It
    /// renders nothing itself — it returns a <see cref="RenderRequest"/> the caller starts, or null
    /// when the user backed out.
    ///
    /// Built on the shared options shell (<see cref="PresetOptionsDialog"/>), which owns "Save to"
    /// and its Browse, "save as a new preset" with its name rules, and the accept checks (name,
    /// path, folder, overwrite); this class is the fields' values and the request they make. The
    /// container is the path's extension: a container renames the file, and a path typed or
    /// picked with the other extension switches it.
    ///
    /// H.264 and aac, x264 <c>fast</c>, is the only thing the renderer encodes today, so there is
    /// no codec or speed row: every row here is a choice that actually changes the file.
    /// </summary>
    public partial class RenderOptionsDialog : PresetOptionsDialog
    {
        private static readonly FilePickerFileType Mp4FileType = new FilePickerFileType("MP4 video")
        {
            Patterns = new[] { "*.mp4" },
            MimeTypes = new[] { "video/mp4" },
        };

        private static readonly FilePickerFileType MkvFileType = new FilePickerFileType("MKV video")
        {
            Patterns = new[] { "*.mkv" },
            MimeTypes = new[] { "video/x-matroska" },
        };

        private readonly SettingsVideoEditor _settings;
        private readonly RenderPresetFields _fields;
        private readonly bool _canDeleteSession;

        // what the fields show. A cap this project cannot use (Share's 1080p on a 720p canvas, its
        // 60 fps on a 30 fps recording) shows as Actual but stays in the values until another cell
        // is picked: it renders identically, and the menu can still tell it was Share.
        private RenderUserPreset _values;

        // satisfies the XAML compiler's runtime-loader check (AVLN3001); the dialog is only ever
        // created through ShowAsync.
        [Obsolete("Runtime-loader signature only — use RenderOptionsDialog.ShowAsync.", error: true)]
        public RenderOptionsDialog()
        {
            throw new NotSupportedException("RenderOptionsDialog requires a project and a starting request.");
        }

        private RenderOptionsDialog(SettingsVideoEditor settings, RenderProjectInfo project, RenderRequest initial,
            string defaultOutputPath, string currentDestination, bool canDeleteSession)
        {
            _settings = settings;
            _canDeleteSession = canDeleteSession;
            _values = RenderPresets.ToUserPreset(initial with { SaveAsPresetName = null });
            var ceiling = project.FpsNum > 0 && project.FpsDen > 0
                ? (project.FpsNum, project.FpsDen)
                : (RenderFrameRate.NoVideoCeilingFps, 1);
            _fields = RenderPresetFields.ForProject(new RenderFieldsProject(project.WidthPx, project.HeightPx, ceiling, canDeleteSession));

            InitializeComponent();
            AttachLayout(layout);

            NoPromptPath = currentDestination;
            NoticeTitle = "Can't save the video there";
            DefaultDirectory = RenderOutputPath.DirectoryOf(defaultOutputPath);

            RebuildFields();
            layout.PathBox.Text = RenderOutputPath.WithExtension(defaultOutputPath, _values.Container);
            layout.PathBox.TextChanged += (_, _) => SyncContainerFromPath();
            layout.MetaText.Text = DescribeProject(project);

            // the path is the only thing here that is usually right already, so the dialog opens
            // on the quality row rather than dropping the caret into it.
            Opened += (_, _) =>
            {
                var fields = (layout.Fields as Control)?.GetLogicalDescendants().ToList();
                var first = fields?.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)
                            ?? (Control)fields?.OfType<Slider>().FirstOrDefault();
                (first ?? layout.PathBox).Focus();
            };
        }

        /// <summary>
        /// Shows the dialog over <paramref name="owner"/> and returns the render the user asked
        /// for, or null when they canceled. <paramref name="initial"/> is what the rows start on
        /// (the last-used preset, or the last custom values), and
        /// <paramref name="defaultOutputPath"/> the full path the "Save to" box is pre-filled with.
        /// <paramref name="currentDestination"/> is the session's own file (where it was last
        /// rendered), which is rendered over again without asking. <paramref name="settings"/>
        /// holds the custom presets a "new preset" name is checked against.
        /// <paramref name="canDeleteSession"/> offers "Delete session", which needs a Recents session
        /// to delete (<c>--video-edit</c> edits a bare file, and <c>--video-edit-session</c> keeps its
        /// session out of Recents).
        /// </summary>
        public static Task<RenderRequest> ShowAsync(Window owner, SettingsVideoEditor settings, RenderProjectInfo project,
            RenderRequest initial, string defaultOutputPath, string currentDestination, bool canDeleteSession)
        {
            ArgumentNullException.ThrowIfNull(initial);

#pragma warning disable CS0618 // the private constructor is the intended one
            var dialog = new RenderOptionsDialog(settings, project, initial, defaultOutputPath, currentDestination, canDeleteSession);
#pragma warning restore CS0618
            return ShowCoreAsync<RenderRequest>(dialog, owner);
        }

        /// <summary>The footer's meta line: how long the video is, the project's own output canvas
        /// and its frame rate. The cap's effect on the size is shown on the Size row itself, which
        /// is where the user is choosing it.</summary>
        private static string DescribeProject(RenderProjectInfo project) =>
            String.Format(CultureInfo.InvariantCulture, "{0} · {1}×{2} · {3} fps",
                FormatDuration(project.Duration), project.WidthPx, project.HeightPx, FormatFps(project));

        private static string FormatDuration(TimeSpan duration)
        {
            if (duration < TimeSpan.Zero)
                duration = TimeSpan.Zero;

            return duration.TotalHours >= 1
                ? String.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}",
                    (int)duration.TotalHours, duration.Minutes, duration.Seconds)
                : String.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", duration.Minutes, duration.Seconds);
        }

        /// <summary>"60", or "23.98" for the fractional rates NTSC material carries.</summary>
        private static string FormatFps(RenderProjectInfo project) =>
            RenderFrameRate.Format((project.FpsNum, project.FpsDen));

        // ---- the fields and the path ------------------------------------------------------------

        private void RebuildFields()
        {
            layout.Fields = _fields.Build(() => _values, Edit,
                new PresetFieldOptions(LabelWidth: 96, RowGap: 14));
        }

        private void Edit(Func<RenderUserPreset, RenderUserPreset> change)
        {
            var container = _values.Container;
            _values = change(_values);
            if (_values.Container != container)
                SyncPathExtension();
        }

        /// <summary>Gives the "Save to" path the checked container's extension, when it names one
        /// of the two now (a path still being typed, with no extension yet, is left alone — the
        /// render adds it).</summary>
        private void SyncPathExtension()
        {
            var text = layout.PathBox.Text;
            if (String.IsNullOrWhiteSpace(text))
                return;

            var current = RenderOutputPath.ContainerOf(text.Trim());
            if (current != null && current != _values.Container)
                layout.PathBox.Text = RenderOutputPath.WithExtension(text.Trim(), _values.Container);
        }

        /// <summary>A path typed or picked with the other container's extension checks that
        /// container.</summary>
        private void SyncContainerFromPath()
        {
            var current = RenderOutputPath.ContainerOf(layout.PathBox.Text?.Trim());
            if (current == null || current == _values.Container)
                return;

            var values = _values.Clone();
            values.Container = current.Value;
            _values = values;
            RebuildFields();
        }

        // ---- the shell's hooks ------------------------------------------------------------------

        /// <summary>A checked Custom with its box cleared: the box is empty, and the render would
        /// otherwise use the last number it held behind a box that shows none.</summary>
        protected override async Task<bool> ValidateFieldsAsync()
        {
            var empty = (layout.Fields as Control)?.GetLogicalDescendants().OfType<ScrollableUrsaSpinner>()
                .FirstOrDefault(s => s.IsEffectivelyVisible && s.Value == null);
            if (empty == null)
                return true;

            var height = AutomationProperties.GetName(empty) == RenderPresetFields.CustomHeightName;
            await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning,
                height
                    ? "Enter the maximum height for the video, or pick one of the other sizes."
                    : "Enter the maximum frame rate for the video, or pick one of the other rates.",
                height ? "The custom size needs a height" : "The custom frame rate needs a number");
            empty.Focus();
            return false;
        }

        /// <summary>What the "Save to" box currently names, with the same rules the Render button
        /// applies (<see cref="RenderOutputPath"/>).</summary>
        protected override string ResolveTypedPath(out string problem) =>
            RenderOutputPath.Resolve(layout.PathBox.Text, DefaultDirectory, _values.Container, out problem);

        protected override FilePickerSaveOptions CreateBrowseOptions(string currentPath) => new FilePickerSaveOptions
        {
            Title = "Render video",
            SuggestedFileName = String.IsNullOrEmpty(currentPath) ? null : System.IO.Path.GetFileName(currentPath),
            DefaultExtension = _values.Container.ToExtension().TrimStart('.'),
            // the checked container first, so it is the one the picker opens on
            FileTypeChoices = _values.Container == VideoContainer.Mkv
                ? new[] { MkvFileType, Mp4FileType }
                : new[] { Mp4FileType, MkvFileType },
        };

        /// <summary>A picked file keeps its own container's extension (which then checks that
        /// container), or gets the checked one's.</summary>
        protected override string OnBrowsed(string pickedPath) =>
            RenderOutputPath.WithExtension(pickedPath, RenderOutputPath.ContainerOf(pickedPath) ?? _values.Container);

        protected override CustomPresets.NameClash CheckPresetName(string name, out string clashingName)
        {
            clashingName = null;
            if (_settings == null)
                return CustomPresets.NameClash.None;

            var clash = CustomPresets.CheckName(new RenderPresetKind(_settings), name, null, out var clashing);
            clashingName = clashing?.Name;
            return clash;
        }

        protected override Task<object> BuildResultAsync(string presetName, string path) =>
            Task.FromResult<object>(RenderPresets.Create(_values) with
            {
                OutputPath = path,
                DeleteSession = _canDeleteSession && _values.DeleteSession,
                SaveAsPresetName = presetName,
            });
    }
}
