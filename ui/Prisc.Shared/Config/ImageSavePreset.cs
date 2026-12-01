using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using Avalonia.Media;

namespace Prisc.Config
{
    /// <summary>The file formats the image editor saves and copies in. Written by name, also by
    /// the session file's source-generated serializer (which has no global enum converter).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<ImageSaveFormat>))]
    public enum ImageSaveFormat
    {
        [Description("PNG")]
        Png,

        [Description("JPEG")]
        Jpeg,

        [Description("WebP")]
        WebP,
    }

    /// <summary>
    /// One way of turning the image editor's canvas into a file: the format and its quality, an
    /// optional downscale, and an optional cap on the file size. Four are built in
    /// (<see cref="BuiltIns"/>: fixed in code, never stored, never edited) and the user's own are
    /// a separate list (<see cref="SettingsEditor.CustomImageSavePresets"/>); the editor's Save menu
    /// lists both, and Copy uses <see cref="SettingsEditor.DefaultCopyPresetId"/>'s. A record, so a
    /// preset is replaced rather than edited in place (the list setting is replaced wholesale to
    /// raise its change) and two presets compare by value. Never mutate one: a built-in is a
    /// shared instance.
    /// </summary>
    public sealed record ImageSavePreset
    {
        /// <summary>Stable identity: the defaults and a session's last save refer to it, so
        /// renaming a preset or changing its format never loses track of it.</summary>
        public Guid Id { get; set; } = Guid.NewGuid();

        public string Name { get; set; } = "";

        /// <summary>One short line on what the preset is for, shown beside its name.</summary>
        public string Description { get; set; } = "";

        public ImageSaveFormat Format { get; set; } = ImageSaveFormat.Png;

        /// <summary>Encoder quality 1-100 for JPEG and lossy WebP. Ignored by PNG and lossless WebP.</summary>
        public int Quality { get; set; } = 90;

        /// <summary>WebP only: encode losslessly (the pixels survive exactly, transparency
        /// included) instead of at <see cref="Quality"/>.</summary>
        public bool Lossless { get; set; }

        /// <summary>Resize to this percentage of the canvas, 1-100. 100 keeps every pixel.</summary>
        public int ScalePercent { get; set; } = 100;

        /// <summary>The widest the saved image may be, in pixels; 0 for no limit. Applied after
        /// <see cref="ScalePercent"/>, keeping the aspect ratio.</summary>
        public int MaxWidth { get; set; }

        /// <summary>The tallest the saved image may be, in pixels; 0 for no limit.</summary>
        public int MaxHeight { get; set; }

        /// <summary>The largest the file may be, in KB (1024 bytes); 0 for no limit. A lossy
        /// format first trades quality down to a floor, then any format trades resolution until
        /// the file fits (see the encoder).</summary>
        public int MaxFileSizeKB { get; set; }

        /// <summary>JPEG has no alpha channel, so transparent pixels are flattened onto this.
        /// "#AARRGGBB" on the property itself, so the session file (whose source-generated
        /// serializer has no global converters) writes it the way the settings file does.</summary>
        [JsonConverter(typeof(ColorJsonConverter))]
        public Color JpegBackground { get; set; } = Colors.White;

        /// <summary>After save: put the saved file on the clipboard (as a file, with its picture
        /// and the editor's layers), like the video editor's "Copy file to clipboard".</summary>
        public bool CopyToClipboard { get; set; }

        /// <summary>After save: show the saved file in its folder. Only when the save went to a
        /// new location; a silent overwrite of the session's own file never does.</summary>
        public bool ShowInFolder { get; set; }

        /// <summary>Whether this preset can store transparent pixels.</summary>
        [JsonIgnore]
        public bool KeepsTransparency => Format != ImageSaveFormat.Jpeg;

        /// <summary>Whether the encoder discards detail: JPEG, and WebP unless lossless.</summary>
        [JsonIgnore]
        public bool IsLossy => Format == ImageSaveFormat.Jpeg || (Format == ImageSaveFormat.WebP && !Lossless);

        /// <summary>Whether the result is the canvas exactly as it is (lossless, full size, no
        /// size cap): what a plain PNG copy would produce anyway.</summary>
        [JsonIgnore]
        public bool IsPixelExact => !IsLossy && ScalePercent >= 100 && MaxWidth <= 0 && MaxHeight <= 0 && MaxFileSizeKB <= 0;

        /// <summary>"Maximum quality (PNG)": what a dropdown lists the preset as.</summary>
        [JsonIgnore]
        public string DisplayName => $"{(String.IsNullOrWhiteSpace(Name) ? "Untitled" : Name)} ({ImageSaveFormats.Label(Format)})";

        /// <summary>Whether this is one of the four built-in presets (by its id).</summary>
        [JsonIgnore]
        public bool IsBuiltIn => IsBuiltInId(Id);

        // ---- the built-ins (priscapp/Prisc#141) -----------------------------------------------

        public static readonly Guid MaximumQualityId = new("3b1f6e2a-6c4d-4f0e-9a7c-1d2e5f8a9b01");
        public static readonly Guid BetterCompressionId = new("3b1f6e2a-6c4d-4f0e-9a7c-1d2e5f8a9b02");
        public static readonly Guid BalancedId = new("3b1f6e2a-6c4d-4f0e-9a7c-1d2e5f8a9b03");
        public static readonly Guid SpaceSaverId = new("3b1f6e2a-6c4d-4f0e-9a7c-1d2e5f8a9b04");

        private static readonly IReadOnlyList<ImageSavePreset> _builtIns = CreateBuiltIns().AsReadOnly();

        /// <summary>The four built-in presets, in menu order. Shared instances: never mutate one
        /// (a <c>with</c> copy is how a custom preset starts from one).</summary>
        public static IReadOnlyList<ImageSavePreset> BuiltIns => _builtIns;

        /// <summary>The first built-in, which Save and Copy fall back to: a full-quality PNG.</summary>
        public static ImageSavePreset MaximumQuality => _builtIns[0];

        /// <summary>Whether <paramref name="id"/> is a built-in preset's.</summary>
        public static bool IsBuiltInId(Guid id) =>
            id == MaximumQualityId || id == BetterCompressionId || id == BalancedId || id == SpaceSaverId;

        /// <summary>The four built-in presets, freshly built (the caller owns them). Their ids were
        /// the seeds of the editable list the settings file of 17f73f7d stored, so a session or a
        /// setting that names one still finds it.</summary>
        public static List<ImageSavePreset> CreateBuiltIns() => new()
        {
            new ImageSavePreset
            {
                Id = MaximumQualityId,
                Name = "Maximum quality",
                Description = "Every pixel kept, transparency too. Opens everywhere.",
                ShowInFolder = true,
                Format = ImageSaveFormat.Png,
            },
            new ImageSavePreset
            {
                Id = BetterCompressionId,
                Name = "Better compression",
                Description = "Every pixel and transparency kept in a smaller file. Some older apps can't open it.",
                ShowInFolder = true,
                Format = ImageSaveFormat.WebP,
                Lossless = true,
            },
            new ImageSavePreset
            {
                Id = BalancedId,
                Name = "Balanced",
                Description = "Looks nearly the same, much smaller. Keeps transparency.",
                ShowInFolder = true,
                Format = ImageSaveFormat.WebP,
                // 80, not 90: on real screenshots 90 was sometimes bigger than lossless WebP
                Quality = 80,
            },
            new ImageSavePreset
            {
                Id = SpaceSaverId,
                Name = "Space saver",
                Description = "Under 1 MB, shrinking it if it has to. Loses transparency.",
                ShowInFolder = true,
                Format = ImageSaveFormat.Jpeg,
                Quality = 85,
                MaxFileSizeKB = 1024,
            },
        };

        /// <summary>What a preset does at a glance: "WebP · quality 80 · 50% · up to 1 MB".</summary>
        public static string Summarize(ImageSavePreset preset)
        {
            if (preset == null)
                return "";

            var parts = new List<string> { ImageSaveFormats.Label(preset.Format) };
            if (preset.Format == ImageSaveFormat.WebP && preset.Lossless)
                parts.Add("lossless");
            else if (preset.IsLossy)
                parts.Add($"quality {preset.Quality}");

            if (preset.ScalePercent < 100)
                parts.Add($"{preset.ScalePercent}%");
            if (preset.MaxWidth > 0 && preset.MaxHeight > 0)
                parts.Add($"fits {preset.MaxWidth}×{preset.MaxHeight}");
            else if (preset.MaxWidth > 0)
                parts.Add($"at most {preset.MaxWidth} px wide");
            else if (preset.MaxHeight > 0)
                parts.Add($"at most {preset.MaxHeight} px tall");

            if (preset.MaxFileSizeKB > 0)
                parts.Add("up to " + (preset.MaxFileSizeKB >= 1024 && preset.MaxFileSizeKB % 1024 == 0
                    ? $"{preset.MaxFileSizeKB / 1024} MB"
                    : $"{preset.MaxFileSizeKB} KB"));

            if (!preset.KeepsTransparency)
                parts.Add("no transparency");
            if (preset.CopyToClipboard)
                parts.Add("copies");
            if (preset.ShowInFolder)
                parts.Add("shows in folder");

            return String.Join(" · ", parts);
        }
    }

    /// <summary>The rules that pick a preset and map formats to file extensions. Platform-free,
    /// so the editor's save flow is tested without a UI.</summary>
    public static class ImageSaveFormats
    {
        /// <summary>The format a file extension (".jpg", "webp") is written in, or null for one
        /// the editor does not save.</summary>
        public static ImageSaveFormat? FromExtension(string extension)
        {
            var ext = (extension ?? "").TrimStart('.').ToLowerInvariant();
            return ext switch
            {
                "png" => ImageSaveFormat.Png,
                "jpg" or "jpeg" or "jpe" or "jfif" => ImageSaveFormat.Jpeg,
                "webp" => ImageSaveFormat.WebP,
                _ => null,
            };
        }

        /// <summary>The format a file at <paramref name="path"/> would be saved in, by its name.</summary>
        public static ImageSaveFormat? FromPath(string path) =>
            String.IsNullOrEmpty(path) ? null : FromExtension(Path.GetExtension(path));

        /// <summary>The extension a new file in <paramref name="format"/> gets, without the dot.</summary>
        public static string Extension(ImageSaveFormat format) => format switch
        {
            ImageSaveFormat.Jpeg => "jpg",
            ImageSaveFormat.WebP => "webp",
            _ => "png",
        };

        /// <summary>Every extension a file in <paramref name="format"/> may carry, without the dot.</summary>
        public static string[] Extensions(ImageSaveFormat format) => format switch
        {
            ImageSaveFormat.Jpeg => new[] { "jpg", "jpeg" },
            ImageSaveFormat.WebP => new[] { "webp" },
            _ => new[] { "png" },
        };

        public static string MimeType(ImageSaveFormat format) => format switch
        {
            ImageSaveFormat.Jpeg => "image/jpeg",
            ImageSaveFormat.WebP => "image/webp",
            _ => "image/png",
        };

        /// <summary>The macOS uniform type identifier, which the save panel filters by.</summary>
        public static string AppleUniformTypeIdentifier(ImageSaveFormat format) => format switch
        {
            ImageSaveFormat.Jpeg => "public.jpeg",
            ImageSaveFormat.WebP => "org.webmproject.webp",
            _ => "public.png",
        };

        public static string Label(ImageSaveFormat format) => format switch
        {
            ImageSaveFormat.Jpeg => "JPEG",
            ImageSaveFormat.WebP => "WebP",
            _ => "PNG",
        };

        /// <summary>
        /// <paramref name="path"/> with the extension <paramref name="format"/> requires: kept when
        /// it already has one of the format's, replaced when it has another image format's
        /// (photo.png saved as JPEG is photo.jpg), and appended otherwise (a name with a dot in it,
        /// or none at all).
        /// </summary>
        public static string WithExtension(string path, ImageSaveFormat format)
        {
            var ext = Path.GetExtension(path).TrimStart('.');
            if (Extensions(format).Contains(ext, StringComparer.OrdinalIgnoreCase))
                return path;

            if (ext.Length > 0 && (FromExtension(ext) != null || IsOtherImageExtension(ext)))
                return Path.ChangeExtension(path, Extension(format));

            return path + "." + Extension(format);
        }

        private static bool IsOtherImageExtension(string ext) =>
            ext.Equals("bmp", StringComparison.OrdinalIgnoreCase) || ext.Equals("gif", StringComparison.OrdinalIgnoreCase);

        /// <summary>The preset <paramref name="id"/> names, or null when none does (it was deleted).</summary>
        public static ImageSavePreset Find(IReadOnlyList<ImageSavePreset> presets, Guid id) =>
            presets?.FirstOrDefault(p => p != null && p.Id == id);

        /// <summary>
        /// The preset Save writes the file at <paramref name="path"/> (the session's destination)
        /// with again:
        /// <list type="number">
        /// <item><paramref name="sessionOptions"/>, the session's own options-dialog values, when
        /// <paramref name="sessionPresetId"/> is <see cref="Guid.Empty"/> (the last save matched no
        /// preset) and they write the file's format;</item>
        /// <item>else the preset the session last saved with, while it still exists and writes
        /// that format;</item>
        /// <item>else the first of <paramref name="all"/> that does;</item>
        /// <item>else plain encoder defaults for the format (id <see cref="Guid.Empty"/>): a file
        /// is never rewritten in a format its name does not say.</item>
        /// </list>
        /// A path whose extension names no format the editor writes takes the session's options,
        /// else the remembered preset, else Maximum quality. Never a global value: two sessions
        /// with different ad-hoc options each resolve their own.
        /// </summary>
        public static ImageSavePreset ResolveForDestination(IReadOnlyList<ImageSavePreset> all, Guid sessionPresetId,
            ImageSavePreset sessionOptions, string path)
        {
            var adHoc = sessionPresetId == Guid.Empty ? sessionOptions : null;
            var remembered = sessionPresetId == Guid.Empty ? null : Find(all, sessionPresetId);
            var format = FromPath(path);
            if (format == null)
                return adHoc ?? remembered ?? ImageSavePreset.MaximumQuality;

            if (adHoc != null && adHoc.Format == format)
                return adHoc;

            if (remembered != null && remembered.Format == format)
                return remembered;

            return all?.FirstOrDefault(p => p != null && p.Format == format)
                   ?? new ImageSavePreset { Id = Guid.Empty, Name = Label(format.Value), Format = format.Value };
        }

        /// <summary>Whether a save to <paramref name="path"/> goes somewhere other than the
        /// session's <paramref name="destination"/> (which is what decides remembering the folder
        /// and revealing the file): every save path computes it this one way.</summary>
        public static bool IsNewLocation(string path, string destination) => !SaveDestinations.PathsEqual(path, destination);

        /// <summary>The save dialog's name for a format's file type: "PNG image".</summary>
        public static string FileTypeLabel(ImageSaveFormat format) => Label(format) + " image";

        /// <summary>
        /// The full path an options dialog's "Save to" box names, or null with the reason in
        /// <paramref name="problem"/>. A bare file name means <paramref name="defaultDirectory"/>.
        /// The name ends up with <paramref name="format"/>'s extension (<see cref="WithExtension"/>):
        /// the dialog switches its format to a typed image extension first, so whatever is still
        /// left over is not one the editor writes.
        /// </summary>
        public static string ResolveImagePath(string text, string defaultDirectory, ImageSaveFormat format, out string problem)
        {
            problem = null;
            text = text?.Trim();
            if (String.IsNullOrEmpty(text))
            {
                problem = "Enter where the image should be saved.";
                return null;
            }

            try
            {
                if (String.IsNullOrEmpty(Path.GetDirectoryName(text)) && !String.IsNullOrEmpty(defaultDirectory))
                    text = Path.Combine(defaultDirectory, text);

                var name = Path.GetFileName(text);
                if (String.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    problem = "This file name can't be used: " + name;
                    return null;
                }

                // ".png" alone is an extension with no name in front of it
                if (String.IsNullOrEmpty(Path.GetFileNameWithoutExtension(name)))
                {
                    problem = "Enter a name for the image file.";
                    return null;
                }

                return WithExtension(Path.GetFullPath(text), format);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // GetFullPath throws on a device name, a colon in the middle, or a path too long
                problem = "This path can't be used: " + ex.Message;
                return null;
            }
        }
    }
}
