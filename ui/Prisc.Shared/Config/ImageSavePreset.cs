using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using Avalonia.Media;

namespace Prisc.Config
{
    /// <summary>The file formats the image editor saves and copies in.</summary>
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
    /// optional downscale, and an optional cap on the file size. The editor's Save and Copy each
    /// use one (<see cref="SettingsEditor.DefaultSavePresetId"/> /
    /// <see cref="SettingsEditor.DefaultCopyPresetId"/>), and the save dialog offers every one as a
    /// file type. A record, so a preset is replaced rather than edited in place (the list setting
    /// is replaced wholesale to raise its change) and two presets compare by value, which is what
    /// the settings group reset tests against the seeds.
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

        /// <summary>JPEG has no alpha channel, so transparent pixels are flattened onto this.</summary>
        public Color JpegBackground { get; set; } = Colors.White;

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

        /// <summary>"Maximum quality (PNG)": what the save dialog lists the preset as.</summary>
        [JsonIgnore]
        public string DisplayName => $"{(String.IsNullOrWhiteSpace(Name) ? "Untitled" : Name)} ({ImageSaveFormats.Label(Format)})";

        // ---- the defaults (priscapp/Prisc#141) ------------------------------------------------

        public static readonly Guid MaximumQualityId = new("3b1f6e2a-6c4d-4f0e-9a7c-1d2e5f8a9b01");
        public static readonly Guid BetterCompressionId = new("3b1f6e2a-6c4d-4f0e-9a7c-1d2e5f8a9b02");
        public static readonly Guid BalancedId = new("3b1f6e2a-6c4d-4f0e-9a7c-1d2e5f8a9b03");
        public static readonly Guid SpaceSaverId = new("3b1f6e2a-6c4d-4f0e-9a7c-1d2e5f8a9b04");

        /// <summary>The four presets a new settings file starts with, freshly built (the caller
        /// owns them). Editable and deletable like any other.</summary>
        public static List<ImageSavePreset> CreateDefaults() => new()
        {
            new ImageSavePreset
            {
                Id = MaximumQualityId,
                Name = "Maximum quality",
                Description = "Every pixel kept, transparency too. Opens everywhere.",
                Format = ImageSaveFormat.Png,
            },
            new ImageSavePreset
            {
                Id = BetterCompressionId,
                Name = "Better compression",
                Description = "Every pixel and transparency kept in a smaller file. Some older apps can't open it.",
                Format = ImageSaveFormat.WebP,
                Lossless = true,
            },
            new ImageSavePreset
            {
                Id = BalancedId,
                Name = "Balanced",
                Description = "Looks nearly the same, much smaller. Keeps transparency.",
                Format = ImageSaveFormat.WebP,
                // 80, not 90: on real screenshots 90 was sometimes bigger than lossless WebP
                Quality = 80,
            },
            new ImageSavePreset
            {
                Id = SpaceSaverId,
                Name = "Space saver",
                Description = "Under 1 MB, shrinking it if it has to. Loses transparency.",
                Format = ImageSaveFormat.Jpeg,
                Quality = 85,
                MaxFileSizeKB = 1024,
            },
        };

        /// <summary>A copy that can be added beside this one: a new identity and a "copy" name.</summary>
        public ImageSavePreset Duplicate() => this with { Id = Guid.NewGuid(), Name = (Name ?? "") + " copy" };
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
        /// The preset a file already saved at <paramref name="path"/> is saved again with: the one
        /// it was last saved with, while it still exists and still writes that file's format; else
        /// the first preset that does; else plain encoder defaults for the format (a file is never
        /// rewritten in a format its name does not say). A path whose extension names no format the
        /// editor writes falls back to the remembered preset, then to <paramref name="fallback"/>.
        /// </summary>
        public static ImageSavePreset ResolveForDestination(IReadOnlyList<ImageSavePreset> presets, Guid lastUsedId,
            string path, ImageSavePreset fallback)
        {
            var remembered = Find(presets, lastUsedId);
            var format = FromPath(path);
            if (format == null)
                return remembered ?? fallback;

            if (remembered != null && remembered.Format == format)
                return remembered;

            return presets?.FirstOrDefault(p => p != null && p.Format == format)
                   ?? new ImageSavePreset { Id = Guid.Empty, Name = Label(format.Value), Format = format.Value };
        }

        /// <summary>
        /// The preset the save dialog opens on for a file named <paramref name="path"/> (the file
        /// being edited, or the last save): <paramref name="preferred"/> when it writes that file's
        /// format, else the first preset that does, else <paramref name="fallback"/> — also when the
        /// path names no format at all.
        /// </summary>
        public static ImageSavePreset ResolveForDialog(IReadOnlyList<ImageSavePreset> presets, string path,
            ImageSavePreset preferred, ImageSavePreset fallback)
        {
            var format = FromPath(path);
            if (format == null)
                return fallback;

            if (preferred != null && preferred.Format == format)
                return preferred;

            return presets?.FirstOrDefault(p => p != null && p.Format == format) ?? fallback;
        }

        /// <summary>
        /// Which preset a save dialog that returned <paramref name="path"/> meant, when the dialog
        /// could not say which file type was picked: <paramref name="offered"/> (the one it opened
        /// on) when it writes the extension the user ended up with, else the first preset that
        /// does, else <paramref name="offered"/> (whose extension then replaces the typed one).
        /// </summary>
        public static ImageSavePreset InferFromSavedPath(IReadOnlyList<ImageSavePreset> presets, string path, ImageSavePreset offered)
        {
            var format = FromPath(path);
            if (format == null || offered?.Format == format)
                return offered;

            return presets?.FirstOrDefault(p => p != null && p.Format == format) ?? offered;
        }
    }
}
