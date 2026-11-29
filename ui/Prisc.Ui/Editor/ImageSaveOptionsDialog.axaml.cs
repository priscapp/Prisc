using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Prisc.Config;
using Prisc.Config.Presets;
using Prisc.Imaging;
using Prisc.UI.Controls.Presets;
using Prisc.UI.Helpers;

namespace Prisc.UI
{
    /// <summary>What the save options dialog asked for: where, with what, and whether these values
    /// should also become a custom preset (its name, or null). <see cref="Preset"/> is ad hoc: no
    /// id, no name.</summary>
    public sealed record ImageSaveRequest(string Path, ImageSavePreset Preset, string SaveAsPresetName);

    /// <summary>What the save options dialog shows about the image: its size as Save renders it
    /// (the canvas content bounds, snapped out to whole pixels).</summary>
    public readonly record struct ImageSaveDialogInfo(int WidthPx, int HeightPx);

    /// <summary>
    /// The image editor's "More options…" behind Save's preset menu: every field of a save preset
    /// (<see cref="ImagePresetFields"/>), where the file goes, and "save these settings as a new
    /// preset". It saves nothing itself — it returns an <see cref="ImageSaveRequest"/> the editor
    /// saves, or null when the user backed out. The format is the path's extension: a format
    /// renames the file, and a path typed or picked with another image extension switches it.
    /// </summary>
    public partial class ImageSaveOptionsDialog : PresetOptionsDialog
    {
        private readonly SettingsEditor _editor;
        private readonly ImageSaveDialogInfo _info;
        private ImageSavePreset _values;

        // satisfies the XAML compiler's runtime-loader check (AVLN3001); the dialog is only ever
        // created through ShowAsync.
        [Obsolete("Runtime-loader signature only — use ImageSaveOptionsDialog.ShowAsync.", error: true)]
        public ImageSaveOptionsDialog()
        {
            throw new NotSupportedException("ImageSaveOptionsDialog requires the image and a starting preset.");
        }

        private ImageSaveOptionsDialog(SettingsEditor editor, ImageSaveDialogInfo info, ImageSavePreset initial,
            string suggestedPath, string currentDestination)
        {
            _editor = editor;
            _info = info;
            _values = ImageSaveMenu.AsAdHoc(initial ?? ImageSavePreset.MaximumQuality);

            InitializeComponent();
            AttachLayout(layout);

            NoPromptPath = currentDestination;
            NoticeTitle = "Can't save the image there";
            DefaultDirectory = String.IsNullOrEmpty(suggestedPath) ? null : Path.GetDirectoryName(suggestedPath);

            RebuildFields();
            layout.PathBox.Text = String.IsNullOrEmpty(suggestedPath) ? "" : ImageSaveFormats.WithExtension(suggestedPath, _values.Format);
            layout.PathBox.TextChanged += (_, _) => SyncFormatFromPath();
            UpdateMeta();

            // the path is usually right already, so the dialog opens on the format
            Opened += (_, _) =>
            {
                var first = (layout.Fields as Control)?.GetLogicalDescendants().OfType<RadioButton>()
                    .FirstOrDefault(r => r.IsChecked == true);
                (first ?? (Control)layout.PathBox).Focus();
            };
        }

        /// <summary>
        /// Shows the dialog over <paramref name="owner"/> and returns the save the user asked for,
        /// or null when they canceled. <paramref name="initial"/> is what the fields start on,
        /// <paramref name="suggestedPath"/> the full path "Save to" is pre-filled with, and
        /// <paramref name="currentDestination"/> the session's own file, which is overwritten
        /// without asking.
        /// </summary>
        public static Task<ImageSaveRequest> ShowAsync(Window owner, SettingsEditor editor, ImageSaveDialogInfo info,
            ImageSavePreset initial, string suggestedPath, string currentDestination)
        {
            ArgumentNullException.ThrowIfNull(editor);

#pragma warning disable CS0618 // the private constructor is the intended one
            var dialog = new ImageSaveOptionsDialog(editor, info, initial, suggestedPath, currentDestination);
#pragma warning restore CS0618
            return ShowCoreAsync<ImageSaveRequest>(dialog, owner);
        }

        private void RebuildFields()
        {
            layout.Fields = ImagePresetFields.Instance.Build(() => _values, Edit,
                new PresetFieldOptions(LabelWidth: 96, RowGap: 14));
        }

        private void Edit(Func<ImageSavePreset, ImageSavePreset> change)
        {
            var format = _values.Format;
            _values = change(_values);
            if (_values.Format != format)
                SyncPathExtension();
            UpdateMeta();
        }

        /// <summary>Gives the "Save to" path the format's extension, when it names an image format
        /// now (a path still being typed, with no extension yet, is left alone — saving adds it).</summary>
        private void SyncPathExtension()
        {
            var text = layout.PathBox.Text?.Trim();
            if (String.IsNullOrEmpty(text))
                return;

            var current = ImageSaveFormats.FromPath(text);
            if (current != null && current != _values.Format)
                layout.PathBox.Text = ImageSaveFormats.WithExtension(text, _values.Format);
        }

        /// <summary>A path typed or picked with another image format's extension switches the format.</summary>
        private void SyncFormatFromPath()
        {
            var format = ImageSaveFormats.FromPath(layout.PathBox.Text?.Trim());
            if (format == null || format == _values.Format)
                return;

            _values = _values with { Format = format.Value };
            RebuildFields();
            UpdateMeta();
        }

        /// <summary>The footer: the image's size, what the scale and caps make of it, and the format.</summary>
        private void UpdateMeta()
        {
            if (_info.WidthPx <= 0 || _info.HeightPx <= 0)
            {
                layout.MetaText.Text = ImageSaveFormats.Label(_values.Format);
                return;
            }

            var (width, height) = ImageSaveEncoder.TargetSize(_info.WidthPx, _info.HeightPx, _values);
            var size = width == _info.WidthPx && height == _info.HeightPx
                ? String.Format(CultureInfo.InvariantCulture, "{0}×{1}", width, height)
                : String.Format(CultureInfo.InvariantCulture, "{0}×{1} → {2}×{3}", _info.WidthPx, _info.HeightPx, width, height);
            layout.MetaText.Text = size + " · " + ImageSaveFormats.Label(_values.Format);
        }

        protected override string ResolveTypedPath(out string problem) =>
            ImageSaveFormats.ResolveImagePath(layout.PathBox.Text, DefaultDirectory, _values.Format, out problem);

        protected override FilePickerSaveOptions CreateBrowseOptions(string currentPath)
        {
            // the checked format first, so it is the one the picker opens on; picking another
            // switches the dialog's format (OnBrowsed, then the path's own change)
            var types = Enum.GetValues<ImageSaveFormat>()
                .OrderBy(f => f == _values.Format ? 0 : 1)
                .Select(NiceDialog.ImageFileType)
                .ToList();

            return new FilePickerSaveOptions
            {
                Title = "Save image",
                SuggestedFileName = String.IsNullOrEmpty(currentPath) ? null : Path.GetFileName(currentPath),
                DefaultExtension = ImageSaveFormats.Extension(_values.Format),
                FileTypeChoices = types,
                SuggestedFileType = types[0],
            };
        }

        protected override string OnBrowsed(string pickedPath) =>
            ImageSaveFormats.WithExtension(pickedPath, ImageSaveFormats.FromPath(pickedPath) ?? _values.Format);

        protected override CustomPresets.NameClash CheckPresetName(string name, out string clashingName)
        {
            var clash = CustomPresets.CheckName(new ImagePresetKind(_editor), name, null, out var clashing);
            clashingName = clashing?.Name;
            return clash;
        }

        protected override Task<object> BuildResultAsync(string presetName, string path) =>
            Task.FromResult<object>(new ImageSaveRequest(path, ImageSaveMenu.AsAdHoc(_values), presetName));
    }
}
