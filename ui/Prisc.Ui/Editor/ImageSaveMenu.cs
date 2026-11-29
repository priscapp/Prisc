using System;
using System.IO;
using Prisc.Config;
using Prisc.Config.Presets;

namespace Prisc.UI
{
    /// <summary>
    /// The image editor's Save rules, apart from the window so they are tested without a UI: which
    /// preset the primary Save writes with, which row of the preset menu carries the check (the
    /// same answer), what Save's tooltip says, what the options dialog opens on, and what a save
    /// records. Every one of them goes through <see cref="ResolveSave"/> when the session has a
    /// destination, so the check, the tip and the file Save writes can never disagree.
    /// </summary>
    public static class ImageSaveMenu
    {
        /// <summary>Whether the session has a file Save can write to without asking: a destination
        /// whose folder still exists. The one predicate behind Save's label, its chevron and Ctrl+S.</summary>
        public static bool HasUsableDestination(SessionInfo session)
        {
            var destination = session?.SaveDestination;
            if (String.IsNullOrEmpty(destination))
                return false;

            try
            {
                var directory = Path.GetDirectoryName(destination);
                return !String.IsNullOrEmpty(directory) && Directory.Exists(directory);
            }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
            {
                return false;
            }
        }

        /// <summary>The preset the primary Save writes the destination with now: the session's own
        /// ad-hoc options, else the preset it last saved with, else one in the destination's format
        /// (<see cref="ImageSaveFormats.ResolveForDestination"/>).</summary>
        public static ImageSavePreset ResolveSave(SettingsEditor editor, SessionInfo session) =>
            ImageSaveFormats.ResolveForDestination(editor.AllImageSavePresets(), session.SavePresetId, session.SaveOptions,
                session.SaveDestination);

        /// <summary>
        /// The menu row to check: with a usable destination, what <see cref="ResolveSave"/> picks
        /// ("More options…" when that is the session's ad-hoc values); without one, the preset the
        /// last save used (<see cref="SettingsEditor.LastSavePresetId"/>; a deleted one checks
        /// nothing, which the menu sorts out).
        /// </summary>
        public static string CheckedKey(SettingsEditor editor, SessionInfo session)
        {
            if (HasUsableDestination(session))
            {
                var preset = ResolveSave(editor, session);
                return preset.Id == Guid.Empty ? CustomPresets.MoreKey : ImagePresetKind.KeyOf(preset.Id);
            }

            return new ImagePresetKind(editor).LastUsedKey;
        }

        /// <summary>A menu row's caption: what the preset does (<see cref="ImageSavePreset.Summarize"/>,
        /// which starts with the format), the same line the settings list shows for it.</summary>
        public static string Caption(ImageSavePreset preset) =>
            preset == null ? "" : ImageSavePreset.Summarize(preset);

        /// <summary>What a preset is called in Save's tip and toasts: its name, or "your custom
        /// settings" for the options dialog's ad-hoc values.</summary>
        public static string NameOf(ImageSavePreset preset) =>
            preset == null || preset.Id == Guid.Empty ? "your custom settings" : CustomPresets.DisplayName(preset.Name);

        /// <summary>Save's tooltip: where Save writes and with what, or that it asks where.</summary>
        public static string SaveTip(SettingsEditor editor, SessionInfo session, string saveGesture, string menuGesture)
        {
            if (HasUsableDestination(session))
            {
                var preset = ResolveSave(editor, session);
                return $"Save to {Path.GetFileName(session.SaveDestination)} with {NameOf(preset)} ({saveGesture})"
                       + Environment.NewLine + $"Right-click or {menuGesture} for Save As with any preset.";
            }

            if (!String.IsNullOrEmpty(session?.SaveDestination))
                return $"Save As (the folder of {Path.GetFileName(session.SaveDestination)} no longer exists) ({saveGesture})";

            return $"Save As ({saveGesture})" + Environment.NewLine + "Pick a preset, then where to save the image.";
        }

        /// <summary>
        /// What the save options dialog opens on: with a usable destination, what Save would write
        /// it with (so the dialog starts on the file's own format); otherwise this session's own
        /// options or preset, then the values the dialog was last accepted with, then the preset
        /// the last save used, then Maximum quality.
        /// </summary>
        public static ImageSavePreset DialogPrefill(SettingsEditor editor, SessionInfo session)
        {
            if (HasUsableDestination(session))
                return ResolveSave(editor, session);

            var all = editor.AllImageSavePresets();
            return (session.SavePresetId == Guid.Empty ? session.SaveOptions : null)
                   ?? (session.SavePresetId == Guid.Empty ? null : ImageSaveFormats.Find(all, session.SavePresetId))
                   ?? editor.LastCustomSaveOptions
                   ?? (editor.LastSavePresetId == Guid.Empty ? null : ImageSaveFormats.Find(all, editor.LastSavePresetId))
                   ?? ImageSavePreset.MaximumQuality;
        }

        /// <summary>The options dialog's values as nobody's preset: no id, no name. What a save
        /// with them stores (<see cref="SessionInfo.SaveOptions"/>, <see cref="SettingsEditor.LastCustomSaveOptions"/>).</summary>
        public static ImageSavePreset AsAdHoc(ImageSavePreset values) =>
            values with { Id = Guid.Empty, Name = "", Description = "" };

        /// <summary>
        /// The preset an options-dialog save amounts to: the preset it was just saved as
        /// (<paramref name="savedPresetKey"/>, from "save as a new preset"), else the preset with the
        /// same values (a built-in included, <see cref="CustomPresets.MatchValues{T}"/>), else the
        /// values themselves as ad-hoc options (<see cref="AsAdHoc"/>, id <see cref="Guid.Empty"/>:
        /// "More options…").
        /// </summary>
        public static ImageSavePreset PresetForDialogRun(SettingsEditor editor, ImageSavePreset values, string savedPresetKey)
        {
            ArgumentNullException.ThrowIfNull(values);

            var kind = new ImagePresetKind(editor);
            if (savedPresetKey != null && CustomPresets.Find(kind, savedPresetKey) is { } saved)
                return saved;

            return CustomPresets.MatchValues(kind, values) ?? AsAdHoc(values);
        }

        /// <summary>
        /// Records a save that has landed, encoded with <paramref name="used"/>: the session saves
        /// with it again (its own ad-hoc options when its id is <see cref="Guid.Empty"/>, cleared
        /// otherwise), and it is the menu's check for a session that has not saved yet. The caller
        /// records the destination itself (<see cref="SessionInfo.RecordSave"/>, after the write).
        /// </summary>
        public static void RecordSaved(SettingsEditor editor, SessionInfo session, ImageSavePreset used)
        {
            ArgumentNullException.ThrowIfNull(used);

            if (session != null)
            {
                session.SavePresetId = used.Id;
                session.SaveOptions = used.Id == Guid.Empty ? used : null;
            }

            editor.LastSavePresetId = used.Id;
        }
    }
}
