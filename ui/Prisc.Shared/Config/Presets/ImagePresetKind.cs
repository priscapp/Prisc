using System;
using System.Collections.Generic;
using System.Linq;

namespace Prisc.Config.Presets
{
    /// <summary>
    /// The image editor's save presets as an <see cref="IPresetKind{T}"/>: the four built-ins of
    /// <see cref="ImageSavePreset.BuiltIns"/> and the user's own in
    /// <see cref="SettingsEditor.CustomImageSavePresets"/>. A key is the preset's Guid in "N"
    /// format (<see cref="KeyOf"/> / <see cref="IdOfKey"/>).
    /// </summary>
    public sealed class ImagePresetKind : IPresetKind<ImageSavePreset>
    {
        private readonly SettingsEditor _editor;

        public ImagePresetKind(SettingsEditor editor)
        {
            _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        }

        /// <summary>A preset id as a key.</summary>
        public static string KeyOf(Guid id) => id.ToString("N");

        /// <summary>The preset id a key names, or <see cref="Guid.Empty"/> for one that is no Guid
        /// (<see cref="CustomPresets.MoreKey"/> among them).</summary>
        public static Guid IdOfKey(string key) => Guid.TryParse(key, out var id) ? id : Guid.Empty;

        public IReadOnlyList<ImageSavePreset> BuiltIns => ImageSavePreset.BuiltIns;

        public IReadOnlyList<ImageSavePreset> Custom => (_editor.CustomImageSavePresets ?? new List<ImageSavePreset>()).Where(p => p != null).ToList();

        public void SetCustom(List<ImageSavePreset> presets) => _editor.CustomImageSavePresets = presets;

        public string IdOf(ImageSavePreset preset) => KeyOf(preset.Id);

        public string NameOf(ImageSavePreset preset) => preset.Name ?? "";

        public string NewId() => KeyOf(Guid.NewGuid());

        /// <summary>A custom preset has no description (only a built-in says what it is for), so
        /// a duplicated built-in does not carry one the user can neither see nor keep current.</summary>
        public ImageSavePreset WithIdentity(ImageSavePreset preset, string id, string name) =>
            preset with { Id = IdOfKey(id), Name = name ?? "", Description = "" };

        public ImageSavePreset CreateNew() => new() { Name = "New preset", Format = ImageSaveFormat.WebP, Quality = 85, ShowInFolder = true };

        public string Summarize(ImageSavePreset preset) => ImageSavePreset.Summarize(preset);

        public bool ValuesEqual(ImageSavePreset a, ImageSavePreset b)
        {
            if (a == null || b == null)
                return ReferenceEquals(a, b);

            return Values(a) == Values(b);

            // a field the format ignores is not a difference: a PNG preset's leftover quality (the
            // dialog keeps it while the format is switched) writes the same file as any other
            static ImageSavePreset Values(ImageSavePreset p) => p with
            {
                Id = Guid.Empty,
                Name = "",
                Description = "",
                Quality = p.IsLossy ? p.Quality : 0,
                Lossless = p.Format == ImageSaveFormat.WebP && p.Lossless,
                JpegBackground = p.Format == ImageSaveFormat.Jpeg ? p.JpegBackground : default,
            };
        }

        /// <summary><see cref="SettingsEditor.LastSavePresetId"/> as a key: <see cref="Guid.Empty"/>
        /// is <see cref="CustomPresets.MoreKey"/>. Setting null puts it back to Maximum quality.</summary>
        public string LastUsedKey
        {
            get => _editor.LastSavePresetId == Guid.Empty ? CustomPresets.MoreKey : KeyOf(_editor.LastSavePresetId);
            set => _editor.LastSavePresetId = value == null
                ? ImageSavePreset.MaximumQualityId
                : value == CustomPresets.MoreKey ? Guid.Empty : IdOfKey(value);
        }

        /// <summary>The Copy default and the last-used preset fall back to Maximum quality when they
        /// named the removed preset.</summary>
        public void OnRemoved(string id)
        {
            var removed = IdOfKey(id);
            if (removed == Guid.Empty)
                return;

            if (_editor.DefaultCopyPresetId == removed)
                _editor.DefaultCopyPresetId = ImageSavePreset.MaximumQualityId;
            if (_editor.LastSavePresetId == removed)
                _editor.LastSavePresetId = ImageSavePreset.MaximumQualityId;
        }
    }
}
