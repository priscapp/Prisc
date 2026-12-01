using System;
using System.Collections.Generic;
using System.Linq;
using Prisc.Config;
using Prisc.Config.Presets;

namespace Prisc.UI.Services
{
    /// <summary>
    /// The video editor's render presets as an <see cref="IPresetKind{T}"/>: the three built-ins
    /// (Share, Best quality, Small file, keyed <see cref="RenderPresets.ShareKey"/> and so on, built
    /// fresh on every read by <see cref="RenderPresets.BuiltInAsUserPreset"/> because they take
    /// the standing encoder and after-render settings) and the user's own in
    /// <see cref="SettingsVideoEditor.RenderUserPresets"/>. Platform-free.
    /// </summary>
    public sealed class RenderPresetKind : IPresetKind<RenderUserPreset>
    {
        private readonly SettingsVideoEditor _settings;

        public RenderPresetKind(SettingsVideoEditor settings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            RenameBuiltInClashes();
        }

        /// <summary>
        /// The migration of render presets saved before the presets were shared: that dialog only
        /// kept a name unique among the user's own, so a custom preset may be called "Share", "Best
        /// quality" or "Small file". It becomes the first free copy name ("Share copy"), keeping its
        /// id and place, so the menu lists no two rows alike and the options dialog can replace it
        /// by its new name. Runs wherever the presets are read (every reader builds a kind); a list
        /// with no such name is left untouched. Written with the next settings save.
        /// </summary>
        private void RenameBuiltInClashes()
        {
            var list = _settings.RenderUserPresets;
            if (list == null || list.Count == 0)
                return;

            var builtInNames = new HashSet<string>(BuiltIns.Select(NameOf), StringComparer.OrdinalIgnoreCase);
            bool Clashes(RenderUserPreset p) => p != null && builtInNames.Contains(CustomPresets.CleanName(p.Name) ?? "");
            if (!list.Any(Clashes))
                return;

            var taken = builtInNames.Concat(list.Where(p => p != null).Select(NameOf)).ToList();
            var renamed = new List<RenderUserPreset>();
            foreach (var preset in list.Where(p => p != null))
            {
                if (!Clashes(preset))
                {
                    renamed.Add(preset);
                    continue;
                }

                var copy = preset.Clone();
                copy.Name = CustomPresets.CopyName(taken, preset.Name);
                taken.Add(copy.Name);
                renamed.Add(copy);
            }

            SetCustom(renamed);
        }

        public IReadOnlyList<RenderUserPreset> BuiltIns =>
            RenderPresets.BuiltInOrder.Select(p => RenderPresets.BuiltInAsUserPreset(p, _settings)).ToList();

        public IReadOnlyList<RenderUserPreset> Custom =>
            (_settings.RenderUserPresets ?? new List<RenderUserPreset>()).Where(p => p != null).ToList();

        public void SetCustom(List<RenderUserPreset> presets) => _settings.RenderUserPresets = presets;

        public string IdOf(RenderUserPreset preset) => preset.Id ?? "";

        public string NameOf(RenderUserPreset preset) => preset.Name ?? "";

        public string NewId() => Guid.NewGuid().ToString("N");

        /// <summary>A clone under <paramref name="id"/> and <paramref name="name"/>. A new identity
        /// is a new preset, stamped now; a rename keeps its creation time.</summary>
        public RenderUserPreset WithIdentity(RenderUserPreset preset, string id, string name)
        {
            var copy = preset.Clone();
            if (copy.Id != id || copy.CreatedUtc == default)
                copy.CreatedUtc = DateTime.UtcNow;
            copy.Id = id;
            copy.Name = name ?? "";
            return copy;
        }

        /// <summary>Share's caps in MP4, nothing after the render.</summary>
        public RenderUserPreset CreateNew() => new RenderUserPreset
        {
            Name = "New preset",
            Crf = RenderPresets.CrfOf(RenderPreset.Share),
            MaxHeight = RenderPresets.MaxHeightOf(RenderPreset.Share),
            MaxFps = RenderPresets.MaxFpsOf(RenderPreset.Share),
            Container = VideoContainer.Mp4,
            CreatedUtc = DateTime.UtcNow,
        };

        public string Summarize(RenderUserPreset preset) => RenderPresets.Summarize(preset);

        /// <summary>Every field that changes the render or what follows it. After a dialog run the
        /// standing settings hold the dialog's encoder, container and after-render values, so a
        /// built-in matches exactly when its caps are the dialog's (and the dialog did not tick
        /// "Delete session", which no built-in does).</summary>
        public bool ValuesEqual(RenderUserPreset a, RenderUserPreset b)
        {
            if (a == null || b == null)
                return ReferenceEquals(a, b);

            return RenderPresets.ClampCrf(a.Crf) == RenderPresets.ClampCrf(b.Crf)
                   && Math.Max(0, a.MaxHeight) == Math.Max(0, b.MaxHeight)
                   && RenderPresets.ClampFps(a.MaxFps) == RenderPresets.ClampFps(b.MaxFps)
                   && a.HardwareEncoder == b.HardwareEncoder
                   && a.Container == b.Container
                   && a.CopyToClipboard == b.CopyToClipboard
                   && a.ShowInFolder == b.ShowInFolder
                   && a.DeleteSession == b.DeleteSession;
        }

        /// <summary><see cref="SettingsVideoEditor.LastRenderPreset"/> and
        /// <see cref="SettingsVideoEditor.LastUserRenderPresetId"/> as one key
        /// (<see cref="RenderPresets.GetLastUsedKey"/>).</summary>
        public string LastUsedKey
        {
            get => RenderPresets.GetLastUsedKey(_settings);
            set => RenderPresets.SetLastUsedKey(_settings, value);
        }

        // ---- the video editor's runs (the Render menu and its "More options…" dialog) -----------

        /// <summary>The request a menu preset renders: a built-in with the standing encoder and
        /// after-render choices (<see cref="RenderPresets.Create(RenderPreset, SettingsVideoEditor, string)"/>),
        /// a user preset with everything it was saved with
        /// (<see cref="RenderPresets.Create(RenderUserPreset)"/>). No output path: a preset render
        /// goes to the default output folder.</summary>
        public RenderRequest RequestFor(RenderUserPreset preset)
        {
            ArgumentNullException.ThrowIfNull(preset);
            return RenderPresets.TryParseKey(preset.Id, out var builtIn)
                ? RenderPresets.Create(builtIn, _settings)
                : RenderPresets.Create(preset);
        }

        /// <summary>What the render dialog opens on: the last-used preset's request, or the
        /// remembered dialog values (<see cref="RenderPreset.Custom"/>) when the last render came
        /// from the dialog with values matching no preset.</summary>
        public RenderRequest LastUsedRequest()
        {
            var key = LastUsedKey;
            if (key == CustomPresets.MoreKey)
                return RenderPresets.Create(RenderPreset.Custom, _settings);

            var preset = CustomPresets.Find(this, key);
            return preset != null ? RequestFor(preset) : RenderPresets.Create(RenderPreset.Share, _settings);
        }

        /// <summary>
        /// Records a render the dialog asked for, before it starts. The dialog's values become the
        /// standing ones (the next dialog's custom values, and the encoder, container and
        /// after-render choices the built-ins render with). With a preset name the values are saved
        /// as that custom preset (replacing the one with that name, which the dialog has confirmed)
        /// and it becomes the last-used preset; otherwise the last-used preset is whichever preset
        /// the values amount to (<see cref="CustomPresets.MatchValues{T}"/>: a built-in or one of the
        /// user's own), or "More options…" when they match none. Returns that preset, or null for
        /// "More options…". The caller saves the settings.
        /// </summary>
        public RenderUserPreset RecordDialogRender(RenderRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            _settings.CustomRenderCrf = request.Crf;
            _settings.CustomRenderMaxHeight = request.MaxHeight;
            _settings.CustomRenderMaxFps = request.MaxFps;
            _settings.CopyToClipboardAfterRender = request.CopyToClipboard;
            _settings.ShowInFolderAfterRender = request.ShowInFolder;
            _settings.HardwareEncodeRender = request.HardwareEncoder;
            _settings.RenderContainer = request.Container;

            var values = RenderPresets.ToUserPreset(request);
            RenderUserPreset used;
            if (CustomPresets.CleanName(request.SaveAsPresetName) is { } name)
                SetCustom(CustomPresets.Upsert(this, values, name, out used));
            else
                used = CustomPresets.MatchValues(this, values);

            LastUsedKey = used != null ? IdOf(used) : CustomPresets.MoreKey;
            return used;
        }

        /// <summary>The last render falls back to Share when it was the removed preset.</summary>
        public void OnRemoved(string id)
        {
            if (_settings.LastRenderPreset == RenderPreset.User && _settings.LastUserRenderPresetId == id)
            {
                _settings.LastRenderPreset = RenderPreset.Share;
                _settings.LastUserRenderPresetId = null;
            }
        }
    }
}
