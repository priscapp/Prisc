using System;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Prisc.Config;
using Prisc.UI.Helpers;

namespace Prisc.UI.Controls.Presets
{
    /// <summary>
    /// An image save preset's fields (<see cref="ImageSavePreset"/>), the same in the save options
    /// dialog and the settings list: the format as a segmented bar, its quality (lossless for WebP,
    /// a slider for the lossy formats), the scale and size caps, the file-size cap, and JPEG's
    /// background. A field the format ignores is hidden while it does (PNG has no quality, only
    /// JPEG flattens onto a background).
    /// </summary>
    public sealed class ImagePresetFields : IPresetFieldEditor<ImageSavePreset>
    {
        public static ImagePresetFields Instance { get; } = new();

        public Control Build(Func<ImageSavePreset> current, Action<Func<ImageSavePreset, ImageSavePreset>> edit, PresetFieldOptions options)
        {
            ArgumentNullException.ThrowIfNull(current);
            ArgumentNullException.ThrowIfNull(edit);
            options ??= new PresetFieldOptions();

            var preset = current() ?? ImageSavePreset.MaximumQuality;
            var form = new PresetFieldsForm<ImageSavePreset>(current, edit, options);

            var format = new SegmentBar<ImageSaveFormat>(
                new[]
                {
                    (ImageSaveFormat.Png, ImageSaveFormats.Label(ImageSaveFormat.Png), "Every pixel kept, transparency too. Opens everywhere."),
                    (ImageSaveFormat.Jpeg, ImageSaveFormats.Label(ImageSaveFormat.Jpeg), "Smallest for photos. Loses transparency."),
                    (ImageSaveFormat.WebP, ImageSaveFormats.Label(ImageSaveFormat.WebP), "Smaller than PNG, lossless or not. Some older apps can't open it."),
                },
                f => form.Edit(p => p with { Format = f }));
            format.Select(preset.Format);
            form.AddRow("Format", format.Root);

            // Quality: WebP's lossless switch and the lossy formats' slider, side by side on one
            // line (lossless WebP shows only the switch, JPEG only the slider)
            var lossless = new CheckBox
            {
                Content = "Lossless",
                IsChecked = preset.Lossless,
                Margin = new Thickness(0, 0, 14, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(lossless, "Keeps every pixel exactly, transparency included, in a larger file");
            lossless.IsCheckedChanged += (_, _) => form.Edit(p => p with { Lossless = lossless.IsChecked == true });

            var quality = new Slider
            {
                Minimum = 1,
                Maximum = 100,
                Width = 200,
                IsSnapToTickEnabled = true,
                TickFrequency = 1,
                Value = Math.Clamp(preset.Quality, 1, 100),
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(quality, "Quality");
            var qualityText = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 28,
                Margin = new Thickness(10, 0, 0, 0),
                Text = Math.Clamp(preset.Quality, 1, 100).ToString(CultureInfo.InvariantCulture),
            };
            quality.ValueChanged += (_, _) =>
            {
                var q = (int)Math.Round(quality.Value);
                qualityText.Text = q.ToString(CultureInfo.InvariantCulture);
                form.Edit(p => p with { Quality = q });
            };
            var slider = new StackPanel { Orientation = Orientation.Horizontal, Children = { quality, qualityText } };

            form.AddRule(() =>
            {
                var p = form.Current;
                lossless.IsVisible = p?.Format == ImageSaveFormat.WebP;
                slider.IsVisible = p?.IsLossy == true;
            });
            form.AddRow("Quality", new StackPanel { Orientation = Orientation.Horizontal, Children = { lossless, slider } },
                p => p.Format != ImageSaveFormat.Png);

            form.AddRow("Scale", Spinner(form, preset.ScalePercent, 1, 100, "%", v => p => p with { ScalePercent = v }));
            form.AddRow("Max width", PresetFieldsForm<ImageSavePreset>.WithHint(
                Spinner(form, preset.MaxWidth, 0, 100_000, "px", v => p => p with { MaxWidth = v }), "0 for no limit"));
            form.AddRow("Max height", PresetFieldsForm<ImageSavePreset>.WithHint(
                Spinner(form, preset.MaxHeight, 0, 100_000, "px", v => p => p with { MaxHeight = v }), "0 for no limit"));
            form.AddRow("Max file size", PresetFieldsForm<ImageSavePreset>.WithHint(
                Spinner(form, preset.MaxFileSizeKB, 0, 1_000_000, "KB", v => p => p with { MaxFileSizeKB = v }, step: 64),
                "0 for no limit. Over it, quality drops first, then the size."));

            form.AddRow("Background", BackgroundSwatch(current, form.Edit), p => p.Format == ImageSaveFormat.Jpeg);

            // the render dialog's "After render" minus Delete session: an image's session is
            // what the saved file was made from, and stays to be edited again
            var copy = new CheckBox { Content = "Copy file to clipboard", IsChecked = preset.CopyToClipboard };
            copy.IsCheckedChanged += (_, _) => form.Edit(p => p with { CopyToClipboard = copy.IsChecked == true });
            var reveal = new CheckBox { Content = "Show in folder", IsChecked = preset.ShowInFolder };
            reveal.IsCheckedChanged += (_, _) => form.Edit(p => p with { ShowInFolder = reveal.IsChecked == true });
            form.AddRow("After save", new StackPanel { Spacing = 6, Children = { copy, reveal } }, labelTop: 5);

            return form.Finish();
        }

        private static Control Spinner(PresetFieldsForm<ImageSavePreset> form, int value, int min, int max, string unit,
            Func<int, Func<ImageSavePreset, ImageSavePreset>> change, double step = 1) =>
            PresetFieldsForm<ImageSavePreset>.Spinner(value, min, max, unit, v => form.Edit(change(v)), step);

        private static Control BackgroundSwatch(Func<ImageSavePreset> current, Action<Func<ImageSavePreset, ImageSavePreset>> edit)
        {
            var swatch = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(current()?.JpegBackground ?? Colors.White),
                Cursor = new Cursor(StandardCursorType.Hand),
                Focusable = true,
            };
            swatch.Bind(Border.BorderBrushProperty, swatch.GetResourceObservable("SemiColorBorder"));

            async void PickBackground()
            {
                if (current() is not { } preset)
                    return;
                var color = await NiceDialog.ShowColorPromptAsync(swatch, preset.JpegBackground);
                swatch.Background = new SolidColorBrush(color);
                edit(p => p with { JpegBackground = color });
            }

            swatch.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(swatch).Properties.IsLeftButtonPressed)
                    PickBackground();
            };
            swatch.KeyDown += (_, e) =>
            {
                if (e.Key is Key.Enter or Key.Space)
                {
                    e.Handled = true;
                    PickBackground();
                }
            };
            ToolTip.SetTip(swatch, "JPEG cannot store transparency; transparent pixels become this color");
            return swatch;
        }
    }
}
