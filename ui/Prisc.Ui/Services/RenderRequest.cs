using System;
using System.Globalization;
using Prisc.Config;

namespace Prisc.UI.Services
{
    /// <summary>
    /// Everything a single video render is asked to do that the project itself does not carry: the
    /// encoder quality, the encode-time size cap, where the file goes, and what should happen once
    /// it is there. One of these is built by the Render menu (from a preset) or by the "Render
    /// video" dialog and handed to <see cref="VideoRenderManager.StartRenderAsync(Prisc.SessionInfo, Prisc.VideoSDK.Model.Project, RenderRequest)"/>;
    /// the dev harnesses (<c>--video-edit</c>, <c>--video-edit-session</c>) run the same request in-process.
    /// </summary>
    public sealed record RenderRequest
    {
        /// <summary>The x264 CRF the video is encoded with, 0-51, lower being better quality and a
        /// bigger file. The three presets use <see cref="VideoQuality"/>'s values.</summary>
        public int Crf { get; init; } = (int)VideoQuality.Medium;

        /// <summary>Encode-time cap on the output height in pixels, 0 for none. The project still
        /// composes at its own canvas size — only the encoder is opened smaller, with the aspect
        /// preserved (see <c>RenderJob.CapSize</c>).</summary>
        public int MaxHeight { get; init; }

        /// <summary>Cap on the output frame rate in whole frames per second, 0 for none. Never
        /// raises the rate: the render is encoded at the project's fastest clip, or at this cap
        /// when it is lower (see <see cref="RenderFrameRate.Resolve(Prisc.VideoSDK.Model.Project, int)"/>).</summary>
        public int MaxFps { get; init; }

        /// <summary>Let the GPU encoder (NVENC, AMF or VideoToolbox, whichever opens; x264 when
        /// none does) encode the video instead of x264. Off by default: on a desktop CPU x264 fast
        /// is faster and its file smaller at the same quality setting.</summary>
        public bool HardwareEncoder { get; init; }

        /// <summary>The file the render writes: MP4 (the default) or MKV. The container follows the
        /// output path's extension, so this is what the default path is given and what the dialog
        /// keeps the "Save to" box ending in; the streams inside are the same either way.</summary>
        public VideoContainer Container { get; init; }

        /// <summary>Where to write the video, or null to let the render manager derive the default
        /// from the recording settings (output folder + filename pattern). Only the dialog sets
        /// this: a preset render never asks the user where the file goes.</summary>
        public string OutputPath { get; init; }

        /// <summary>Put the finished file on the clipboard as a file-drop list.</summary>
        public bool CopyToClipboard { get; init; }

        /// <summary>Reveal the finished file in the file manager.</summary>
        public bool ShowInFolder { get; init; }

        /// <summary>Delete the edited session (the Recents entry the editor was opened on) once the
        /// render has succeeded. Set by the dialog, or by a user preset saved with it ticked; it is
        /// not a standing setting, so the built-in rows never delete anything.</summary>
        public bool DeleteSession { get; init; }

        /// <summary>Save this request's settings (encoder and after-render) as a new preset under
        /// this name when the render starts, or null. Only the dialog sets this.</summary>
        public string SaveAsPresetName { get; init; }
    }

    /// <summary>
    /// The encoder settings behind the three built-in rows of the Render menu, their titles and
    /// taglines, the built-ins as presets of the shared preset code (<see cref="RenderPresetKind"/>,
    /// which also says which preset a set of dialog values amounts to), and the value↔choice
    /// mappings the render dialog and the settings list share.
    /// </summary>
    public static class RenderPresets
    {
        /// <summary>The CRF a preset encodes with. Custom has none of its own — the caller reads
        /// the remembered <see cref="SettingsVideoEditor.CustomRenderCrf"/> instead — so it maps to
        /// the Share value, which is what the dialog opens on the first time.</summary>
        public static int CrfOf(RenderPreset preset) => preset switch
        {
            RenderPreset.BestQuality => (int)VideoQuality.High,
            RenderPreset.SmallFile => (int)VideoQuality.Low,
            _ => (int)VideoQuality.Medium,
        };

        /// <summary>The preset's encode-time height cap, 0 for none: Share stops at 1080p (level 4.2
        /// H.264, which every phone and browser decodes; 1440p/4K60 is not), Small file at 720p, Best
        /// quality keeps the full canvas. A cap at or above the canvas changes nothing.</summary>
        public static int MaxHeightOf(RenderPreset preset) => preset switch
        {
            RenderPreset.Share => 1080,
            RenderPreset.SmallFile => 720,
            _ => 0,
        };

        /// <summary>The preset's frame-rate cap, 0 for none: Share stops at 60 (anything faster
        /// is mostly bytes a chat player drops), Small file at 30, Best quality keeps every frame
        /// the material has. A cap above the project's fastest clip changes nothing.</summary>
        public static int MaxFpsOf(RenderPreset preset) => preset switch
        {
            RenderPreset.Share => 60,
            RenderPreset.SmallFile => 30,
            _ => 0,
        };

        /// <summary>
        /// The request a built-in menu row starts: the preset's encoder settings, the encoder and
        /// after-render choices the user last ticked in the dialog, and no output path (the manager derives the default
        /// from the recording settings, exactly as every render did before the dialog existed).
        /// A <see cref="RenderPreset.Custom"/> preset takes the remembered dialog values instead.
        /// </summary>
        public static RenderRequest Create(RenderPreset preset, SettingsVideoEditor settings, string outputPath = null)
        {
            var custom = preset == RenderPreset.Custom;
            return new RenderRequest
            {
                Crf = custom && settings != null ? ClampCrf(settings.CustomRenderCrf) : CrfOf(preset),
                MaxHeight = custom && settings != null ? Math.Max(0, settings.CustomRenderMaxHeight) : MaxHeightOf(preset),
                MaxFps = custom && settings != null ? ClampFps(settings.CustomRenderMaxFps) : MaxFpsOf(preset),
                OutputPath = outputPath,
                HardwareEncoder = settings?.HardwareEncodeRender ?? false,
                Container = settings?.RenderContainer ?? VideoContainer.Mp4,
                CopyToClipboard = settings?.CopyToClipboardAfterRender ?? false,
                ShowInFolder = settings?.ShowInFolderAfterRender ?? false,
            };
        }

        /// <summary>The request a user preset renders: everything it was saved with, the
        /// after-render actions included. Nothing comes from the standing settings.</summary>
        public static RenderRequest Create(RenderUserPreset preset) => new RenderRequest
        {
            Crf = ClampCrf(preset.Crf),
            MaxHeight = Math.Max(0, preset.MaxHeight),
            MaxFps = ClampFps(preset.MaxFps),
            HardwareEncoder = preset.HardwareEncoder,
            Container = preset.Container,
            CopyToClipboard = preset.CopyToClipboard,
            ShowInFolder = preset.ShowInFolder,
            DeleteSession = preset.DeleteSession,
        };

        /// <summary>The CRF range x264 accepts. A settings file edited by hand (or written by a
        /// future build) must never reach the encoder out of range.</summary>
        public static int ClampCrf(int crf) => Math.Clamp(crf, MinCrf, MaxCrf);

        /// <summary>A frame-rate cap as the request carries it: 0 (none) for anything not
        /// positive, and never past what a preset box can hold.</summary>
        public static int ClampFps(int fps) => fps <= 0 ? 0 : Math.Min(fps, FpsPresets.MaxFps);

        /// <summary>Lowest CRF the dialog offers — lossless, enormous.</summary>
        public const int MinCrf = 0;

        /// <summary>Highest CRF the dialog offers: the encoder's own bound.</summary>
        public const int MaxCrf = Prisc.VideoSDK.Media.H264EncoderSettings.MaxCrf;

        // ---- the built-ins as presets of the shared preset code (RenderPresetKind) -----------

        /// <summary>The built-ins' keys among the render presets. Not Guids, so they can never
        /// collide with a user preset's id.</summary>
        public const string ShareKey = "builtin-share";
        public const string BestQualityKey = "builtin-best";
        public const string SmallFileKey = "builtin-small";

        /// <summary>The built-in presets in menu order.</summary>
        public static readonly RenderPreset[] BuiltInOrder = { RenderPreset.Share, RenderPreset.BestQuality, RenderPreset.SmallFile };

        /// <summary>A built-in's key; null for <see cref="RenderPreset.Custom"/> and
        /// <see cref="RenderPreset.User"/>, which are not built-ins.</summary>
        public static string KeyOf(RenderPreset preset) => preset switch
        {
            RenderPreset.Share => ShareKey,
            RenderPreset.BestQuality => BestQualityKey,
            RenderPreset.SmallFile => SmallFileKey,
            _ => null,
        };

        /// <summary>The built-in a key names.</summary>
        public static bool TryParseKey(string key, out RenderPreset preset)
        {
            foreach (var candidate in BuiltInOrder)
            {
                if (String.Equals(KeyOf(candidate), key, StringComparison.OrdinalIgnoreCase))
                {
                    preset = candidate;
                    return true;
                }
            }

            preset = RenderPreset.Share;
            return false;
        }

        /// <summary>A built-in's name in the Render menu.</summary>
        public static string TitleOf(RenderPreset preset) => preset switch
        {
            RenderPreset.BestQuality => "Best quality",
            RenderPreset.SmallFile => "Small file",
            RenderPreset.Custom => "Custom",
            _ => "Share",
        };

        /// <summary>What a built-in is for, the start of its Render menu caption (the menu adds
        /// the frame rate it renders this project at).</summary>
        public static string TaglineOf(RenderPreset preset) => preset switch
        {
            RenderPreset.BestQuality => "For YouTube or keeping a master",
            RenderPreset.SmallFile => "Fits chat upload limits · max 720p",
            _ => "Plays everywhere, sensible size · max 1080p",
        };

        /// <summary>
        /// A built-in as a <see cref="RenderUserPreset"/>, keyed <see cref="KeyOf(RenderPreset)"/>:
        /// its own CRF, height and frame-rate caps, and the encoder, container and after-render
        /// choices of the standing settings — exactly what <see cref="Create(RenderPreset, SettingsVideoEditor, string)"/>
        /// renders it with. That last part is the one way a built-in is not fixed: it follows the
        /// render dialog's last choices, which the settings list says. Never deletes the session.
        /// </summary>
        public static RenderUserPreset BuiltInAsUserPreset(RenderPreset preset, SettingsVideoEditor settings) => new RenderUserPreset
        {
            Id = KeyOf(preset),
            Name = TitleOf(preset),
            Crf = CrfOf(preset),
            MaxHeight = MaxHeightOf(preset),
            MaxFps = MaxFpsOf(preset),
            HardwareEncoder = settings?.HardwareEncodeRender ?? false,
            Container = settings?.RenderContainer ?? VideoContainer.Mp4,
            CopyToClipboard = settings?.CopyToClipboardAfterRender ?? false,
            ShowInFolder = settings?.ShowInFolderAfterRender ?? false,
        };

        /// <summary>
        /// The last render as a preset key (what <see cref="RenderPresetKind.LastUsedKey"/> reads):
        /// a built-in's key, a user preset's id while that preset still exists (Share once it is
        /// gone), or <see cref="Prisc.Config.Presets.CustomPresets.MoreKey"/> after a dialog render
        /// that matched no preset.
        /// </summary>
        public static string GetLastUsedKey(SettingsVideoEditor settings)
        {
            var last = settings?.LastRenderPreset ?? RenderPreset.Share;
            switch (last)
            {
                case RenderPreset.Custom:
                    return Prisc.Config.Presets.CustomPresets.MoreKey;
                case RenderPreset.User:
                    var id = settings?.LastUserRenderPresetId;
                    var exists = !String.IsNullOrEmpty(id) && settings.RenderUserPresets != null
                                 && settings.RenderUserPresets.Exists(p => p != null && p.Id == id);
                    return exists ? id : ShareKey;
                default:
                    return KeyOf(last) ?? ShareKey;
            }
        }

        /// <summary>Records <paramref name="key"/> as the last render: a built-in's key sets that
        /// preset, <see cref="Prisc.Config.Presets.CustomPresets.MoreKey"/> sets
        /// <see cref="RenderPreset.Custom"/>, anything else is a user preset's id (null: Share).</summary>
        public static void SetLastUsedKey(SettingsVideoEditor settings, string key)
        {
            if (settings == null)
                return;

            if (String.IsNullOrEmpty(key))
            {
                settings.LastRenderPreset = RenderPreset.Share;
                settings.LastUserRenderPresetId = null;
            }
            else if (key == Prisc.Config.Presets.CustomPresets.MoreKey)
            {
                settings.LastRenderPreset = RenderPreset.Custom;
            }
            else if (TryParseKey(key, out var builtIn))
            {
                settings.LastRenderPreset = builtIn;
            }
            else
            {
                settings.LastRenderPreset = RenderPreset.User;
                settings.LastUserRenderPresetId = key;
            }
        }

        /// <summary>A dialog request's values as a preset (new id, no name): what "save as a new
        /// preset" stores, and what the menu matches a dialog render against.</summary>
        public static RenderUserPreset ToUserPreset(RenderRequest request) => new RenderUserPreset
        {
            Name = request.SaveAsPresetName ?? "",
            Crf = request.Crf,
            MaxHeight = request.MaxHeight,
            MaxFps = request.MaxFps,
            HardwareEncoder = request.HardwareEncoder,
            Container = request.Container,
            CopyToClipboard = request.CopyToClipboard,
            ShowInFolder = request.ShowInFolder,
            DeleteSession = request.DeleteSession,
            CreatedUtc = DateTime.UtcNow,
        };

        /// <summary>What a user preset does at a glance: "CRF 23 · max 1080p · max 60 fps · MP4 ·
        /// GPU · copies · shows in folder · deletes session" (the caps and actions only when set).
        /// Without <paramref name="includeFpsCap"/> the frame-rate cap is left out: the Render
        /// menu ends every caption with the rate the project would actually be rendered at instead.</summary>
        public static string Summarize(RenderUserPreset preset, bool includeFpsCap = true)
        {
            if (preset == null)
                return "";

            var parts = new System.Collections.Generic.List<string> { "CRF " + ClampCrf(preset.Crf).ToString(CultureInfo.InvariantCulture) };
            if (preset.MaxHeight > 0)
                parts.Add("max " + preset.MaxHeight.ToString(CultureInfo.InvariantCulture) + "p");
            if (includeFpsCap && ClampFps(preset.MaxFps) > 0)
                parts.Add("max " + ClampFps(preset.MaxFps).ToString(CultureInfo.InvariantCulture) + " fps");
            parts.Add(preset.Container == VideoContainer.Mkv ? "MKV" : "MP4");
            if (preset.HardwareEncoder)
                parts.Add("GPU");
            if (preset.CopyToClipboard)
                parts.Add("copies");
            if (preset.ShowInFolder)
                parts.Add("shows in folder");
            if (preset.DeleteSession)
                parts.Add("deletes session");
            return String.Join(" · ", parts);
        }

        // ---- value <-> choice mappings shared by the render dialog and the settings list -----

        /// <summary>The Quality segment a CRF lights: one of the three presets' values, or Custom
        /// for any other.</summary>
        public static RenderQualitySegment QualitySegmentOf(int crf) => ClampCrf(crf) switch
        {
            (int)VideoQuality.Low => RenderQualitySegment.Low,
            (int)VideoQuality.Medium => RenderQualitySegment.Medium,
            (int)VideoQuality.High => RenderQualitySegment.High,
            _ => RenderQualitySegment.Custom,
        };

        /// <summary>The CRF a Quality segment stands for; null for Custom, which has none.</summary>
        public static int? CrfOfSegment(RenderQualitySegment segment) => segment switch
        {
            RenderQualitySegment.Low => (int)VideoQuality.Low,
            RenderQualitySegment.Medium => (int)VideoQuality.Medium,
            RenderQualitySegment.High => (int)VideoQuality.High,
            _ => null,
        };

        /// <summary>The fixed height caps the Size row offers, tallest first.</summary>
        public static readonly int[] SizeCapHeights = { 1080, 720, 480 };

        /// <summary>
        /// The Size choice a height cap is: Actual for none, one of the fixed caps, or Custom for
        /// any other height. With <paramref name="projectHeight"/>, a fixed cap the project cannot
        /// be shrunk to (720p on a 720p canvas — it would have to upscale, and a render never
        /// does) is Actual, which is what it renders as.
        /// </summary>
        public static RenderSizeChoice SizeChoiceOf(int maxHeight, int? projectHeight = null)
        {
            if (maxHeight <= 0)
                return RenderSizeChoice.Actual;

            var choice = maxHeight switch
            {
                1080 => RenderSizeChoice.P1080,
                720 => RenderSizeChoice.P720,
                480 => RenderSizeChoice.P480,
                _ => RenderSizeChoice.Custom,
            };

            if (choice != RenderSizeChoice.Custom && projectHeight is { } h && h <= maxHeight)
                return RenderSizeChoice.Actual;
            return choice;
        }

        /// <summary>The height cap a Size choice stands for: 0 for Actual,
        /// <paramref name="customHeight"/> (0 or less: none) for Custom.</summary>
        public static int HeightOfSizeChoice(RenderSizeChoice choice, int customHeight = 0) => choice switch
        {
            RenderSizeChoice.P1080 => 1080,
            RenderSizeChoice.P720 => 720,
            RenderSizeChoice.P480 => 480,
            RenderSizeChoice.Custom => Math.Max(0, customHeight),
            _ => 0,
        };

        /// <summary>
        /// The Frame rate choice a cap is: Actual for none (0), the preset cell holding that rate,
        /// or Custom for any other. The preset cells are the recording frame-rate presets
        /// (<paramref name="presetRates"/>, in cell order; a 0 is an empty cell), not fixed values.
        /// With <paramref name="canLower"/>, a cap that could not lower this project's rate (60 on
        /// a 30 fps recording) is Actual, which is what it renders as.
        /// </summary>
        public static RenderFpsSelection FpsChoiceOf(int maxFps, System.Collections.Generic.IReadOnlyList<int> presetRates,
            Func<int, bool> canLower = null)
        {
            var fps = ClampFps(maxFps);
            if (fps <= 0 || (canLower != null && !canLower(fps)))
                return new RenderFpsSelection(RenderFpsChoice.Actual, -1);

            if (presetRates != null)
            {
                for (var i = 0; i < presetRates.Count; i++)
                {
                    if (presetRates[i] > 0 && presetRates[i] == fps)
                        return new RenderFpsSelection(RenderFpsChoice.Preset, i);
                }
            }

            return new RenderFpsSelection(RenderFpsChoice.Custom, -1);
        }

        /// <summary>The cap a Frame rate choice stands for: 0 for Actual, the preset cell's rate,
        /// or <paramref name="customFps"/> (clamped) for Custom.</summary>
        public static int FpsOfChoice(RenderFpsSelection selection, System.Collections.Generic.IReadOnlyList<int> presetRates,
            int customFps = 0) => selection.Choice switch
        {
            RenderFpsChoice.Preset when presetRates != null && selection.PresetIndex >= 0 && selection.PresetIndex < presetRates.Count
                => ClampFps(presetRates[selection.PresetIndex]),
            RenderFpsChoice.Custom => ClampFps(customFps),
            _ => 0,
        };
    }

    /// <summary>The render dialog's Quality segments.</summary>
    public enum RenderQualitySegment
    {
        Low,
        Medium,
        High,
        Custom,
    }

    /// <summary>The render dialog's Size cells.</summary>
    public enum RenderSizeChoice
    {
        Actual,
        P1080,
        P720,
        P480,
        Custom,
    }

    /// <summary>The kinds of Frame rate cell.</summary>
    public enum RenderFpsChoice
    {
        Actual,
        Preset,
        Custom,
    }

    /// <summary>A Frame rate cell: its kind, and for <see cref="RenderFpsChoice.Preset"/> which of
    /// the preset cells (-1 otherwise).</summary>
    public readonly record struct RenderFpsSelection(RenderFpsChoice Choice, int PresetIndex);
}
