using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Prisc.Config;
using Prisc.UI.Services;
using Prisc.VideoSDK.Editing;
using Prisc.VideoSDK.Render;

namespace Prisc.UI.Controls.Presets
{
    /// <summary>The project the render dialog's fields are about: what lets them disable a cap
    /// that cannot shrink it, start the Custom boxes on its own size and rate, caption the size and
    /// rate the file will actually have, and offer "Delete session" only when there is one.</summary>
    /// <param name="WidthPx">The output canvas width (0: unknown, no size caption).</param>
    /// <param name="HeightPx">The output canvas height (0: unknown).</param>
    /// <param name="FpsCeiling">The fastest clip's rate, what "Actual" renders at and the most a
    /// cap can be.</param>
    /// <param name="CanDeleteSession">Whether there is a Recents session to delete.</param>
    public sealed record RenderFieldsProject(int WidthPx, int HeightPx, (int Num, int Den) FpsCeiling, bool CanDeleteSession);

    /// <summary>
    /// A render preset's fields (<see cref="RenderUserPreset"/>), the one set of them for both
    /// places a render preset is edited: the render options dialog and the settings list. Quality
    /// segments over the CRF slider, the Size and Frame rate caps with their Custom boxes, the
    /// encoder, the container, and the after-render actions. The segments map to values through
    /// the <see cref="RenderPresets"/> helpers, so a preset reads the same in both.
    ///
    /// <see cref="Instance"/> has no project (the settings list): there is nothing to disable, and
    /// a cap that cannot lower a given project simply renders it at its own size or rate. The
    /// dialog builds its fields with a <see cref="RenderFieldsProject"/>
    /// (<see cref="ForProject"/>): caps that cannot shrink the project are disabled, a remembered
    /// cap it cannot use shows as Actual (the value itself is kept until a cell is picked, so the
    /// menu can still tell it was Share), and the Size and Frame rate rows caption what the file
    /// will actually be.
    /// </summary>
    public sealed class RenderPresetFields : IPresetFieldEditor<RenderUserPreset>
    {
        public const string CustomHeightName = "Custom height";
        public const string CustomFpsName = "Custom frame rate";

        private readonly RenderFieldsProject _project;

        private RenderPresetFields(RenderFieldsProject project)
        {
            _project = project;
        }

        /// <summary>The fields with no project: the settings list's.</summary>
        public static RenderPresetFields Instance { get; } = new(null);

        /// <summary>The fields for rendering <paramref name="project"/>: the render dialog's.</summary>
        public static RenderPresetFields ForProject(RenderFieldsProject project) =>
            new(project ?? throw new ArgumentNullException(nameof(project)));

        public Control Build(Func<RenderUserPreset> current, Action<Func<RenderUserPreset, RenderUserPreset>> edit, PresetFieldOptions options)
        {
            ArgumentNullException.ThrowIfNull(current);
            ArgumentNullException.ThrowIfNull(edit);

            var preset = current() ?? new RenderUserPreset();
            var form = new PresetFieldsForm<RenderUserPreset>(current, edit, options);

            // the preset is a class, and the list is replaced wholesale: every edit is a clone
            void Set(Action<RenderUserPreset> change) => form.Edit(p =>
            {
                var copy = p.Clone();
                change(copy);
                return copy;
            });

            // +6: level with the text inside the segment bar beside it
            form.AddRow("Quality", QualityField(preset, Set), labelTop: 6);
            form.AddRow("Size", SizeField(form, preset, Set), labelTop: 6);
            form.AddRow("Frame rate", FpsField(form, preset, Set), labelTop: 6);

            var hardware = new CheckBox { Content = "Use hardware encoder", IsChecked = preset.HardwareEncoder };
            hardware.IsCheckedChanged += (_, _) => Set(p => p.HardwareEncoder = hardware.IsChecked == true);
            form.AddRow("Encoder", new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    hardware,
                    WithIndent(PresetFieldsForm<RenderUserPreset>.Hint(
                        "Encodes on the GPU when one is available. Lower quality and a larger file at the same setting; mainly useful on laptops.", 360)),
                },
            }, labelTop: 5);

            // the renderer muxes by the output's extension: the dialog renames its "Save to" file
            // when this changes, and checks the container a typed or picked path's extension names
            var container = new SegmentBar<VideoContainer>(
                new[]
                {
                    (VideoContainer.Mp4, "MP4", "Plays everywhere"),
                    (VideoContainer.Mkv, "MKV", "Matroska: fewer players and sites accept it"),
                },
                c => Set(p => p.Container = c));
            container.Select(preset.Container);
            form.AddRow("Container", container.Root);

            form.AddRow("After render", AfterRenderField(preset, Set), labelTop: 5);

            return form.Finish();
        }

        /// <summary>The three quality presets as shortcuts onto the CRF slider (the real control),
        /// lit whenever the slider sits on one of their values.</summary>
        private static Control QualityField(RenderUserPreset preset, Action<Action<RenderUserPreset>> set)
        {
            var crf = RenderPresets.ClampCrf(preset.Crf);
            var slider = new Slider
            {
                Minimum = RenderPresets.MinCrf,
                Maximum = RenderPresets.MaxCrf,
                IsSnapToTickEnabled = true,
                TickFrequency = 1,
                Width = 240,
                Value = crf,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(slider, "CRF");
            var value = new TextBlock
            {
                MinWidth = 52,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.65,
                Text = CrfText(crf),
            };

            var segments = new SegmentBar<RenderQualitySegment>(
                new[]
                {
                    (RenderQualitySegment.Low, "Low", SegmentTip(RenderQualitySegment.Low)),
                    (RenderQualitySegment.Medium, "Medium", SegmentTip(RenderQualitySegment.Medium)),
                    (RenderQualitySegment.High, "High", SegmentTip(RenderQualitySegment.High)),
                },
                segment =>
                {
                    if (RenderPresets.CrfOfSegment(segment) is { } v)
                        slider.Value = v;
                });
            segments.Select(RenderPresets.QualitySegmentOf(crf));

            slider.ValueChanged += (_, _) =>
            {
                var v = RenderPresets.ClampCrf((int)Math.Round(slider.Value));
                value.Text = CrfText(v);
                segments.Select(RenderPresets.QualitySegmentOf(v));
                set(p => p.Crf = v);
            };

            return new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    segments.Root,
                    new StackPanel { Orientation = Orientation.Horizontal, Children = { slider, value } },
                    PresetFieldsForm<RenderUserPreset>.Hint("Lower is better quality and a bigger file. 18–28 is the useful range.", 360),
                },
            };

            static string CrfText(int v) => "CRF " + v.ToString(CultureInfo.InvariantCulture);
            static string SegmentTip(RenderQualitySegment segment) => CrfText(RenderPresets.CrfOfSegment(segment) ?? 0);
        }

        /// <summary>An encode-time cap on the height, never a change to the project canvas:
        /// Actual, a fixed cap, or a height of the user's own in the Custom box (still a cap, never
        /// an upscale).</summary>
        private Control SizeField(PresetFieldsForm<RenderUserPreset> form, RenderUserPreset preset, Action<Action<RenderUserPreset>> set)
        {
            var projectHeight = _project is { HeightPx: > 0 } p ? p.HeightPx : (int?)null;
            SegmentBar<RenderSizeChoice> segments = null;

            // the Custom box starts on a remembered custom height, else on the project's own (the
            // most any cap can be), or 1440 with no project
            var height = PresetFieldsForm<RenderUserPreset>.Spinner(
                RenderPresets.SizeChoiceOf(preset.MaxHeight) == RenderSizeChoice.Custom ? preset.MaxHeight
                    : projectHeight is { } h ? Math.Max(2, h) : 1440,
                2, EditorSession.MaxOutputDimension, "px",
                v =>
                {
                    if (segments.TryGetSelected(out var c) && c == RenderSizeChoice.Custom)
                        set(x => x.MaxHeight = v);
                }, step: 2);
            AutomationProperties.SetName(height, CustomHeightName);

            segments = new SegmentBar<RenderSizeChoice>(
                new[]
                {
                    (RenderSizeChoice.Actual, "Actual", "The project's own size"),
                    (RenderSizeChoice.P1080, "1080p", null),
                    (RenderSizeChoice.P720, "720p", null),
                    (RenderSizeChoice.P480, "480p", null),
                    (RenderSizeChoice.Custom, "Custom", "A height of your own, still a cap: never an upscale"),
                },
                choice =>
                {
                    height.IsVisible = choice == RenderSizeChoice.Custom;
                    var custom = height.Value is { } v ? (int)Math.Round(v) : 0;
                    set(x => x.MaxHeight = RenderPresets.HeightOfSizeChoice(choice, custom));
                });

            // a cap that cannot shrink this project would be a lie: 720p on a 640x360 canvas
            // would have to upscale, which a render never does
            if (projectHeight is { } ph)
            {
                segments.SetEnabled(RenderSizeChoice.P1080, ph > 1080);
                segments.SetEnabled(RenderSizeChoice.P720, ph > 720);
                segments.SetEnabled(RenderSizeChoice.P480, ph > 480);
            }

            var initial = RenderPresets.SizeChoiceOf(preset.MaxHeight, projectHeight);
            segments.Select(initial);
            height.IsVisible = initial == RenderSizeChoice.Custom;

            if (_project is not { WidthPx: > 0, HeightPx: > 0 } project)
            {
                return new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        segments.Root,
                        height,
                        PresetFieldsForm<RenderUserPreset>.Hint("A cap: a smaller project renders at its own size.", 360),
                    },
                };
            }

            // the size the encoder will actually be opened at, straight from the SDK's own
            // rounding (even dimensions, aspect preserved), whichever cell is on
            var caption = PresetFieldsForm<RenderUserPreset>.Hint("");
            form.AddRule(() =>
            {
                var (w, hh) = RenderJob.CapSize(project.WidthPx, project.HeightPx, form.Current?.MaxHeight ?? 0);
                caption.Text = String.Format(CultureInfo.InvariantCulture, "{0}×{1}", w, hh);
            });

            return new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    segments.Root,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { height, caption } },
                },
            };
        }

        /// <summary>A frame-rate cap, like Size: Actual (the fastest clip's rate), one of the
        /// recording frame-rate presets (settings, Recording > Video > Frame rate presets), or a
        /// whole-number rate of the user's own in the Custom box.</summary>
        private Control FpsField(PresetFieldsForm<RenderUserPreset> form, RenderUserPreset preset, Action<Action<RenderUserPreset>> set)
        {
            // the recording presets, ascending, emptied boxes left out
            var rates = (SettingsRoot.Current?.Recording?.FpsPresets?.Values ?? Array.Empty<int>())
                .Where(f => f > 0).Take(3).ToList();
            var ceiling = _project?.FpsCeiling;
            Func<int, bool> canLower = ceiling is { } c ? r => RenderFrameRate.IsBelow(r, c) : null;

            // a cap is whole frames per second, and the ceiling rounded up is the most one can be
            // (30 on 29.97 material, which then renders at the material's own rate)
            var max = ceiling is { } cc ? Math.Max(1, (int)Math.Ceiling(cc.Num / (double)cc.Den)) : FpsPresets.MaxFps;
            SegmentBar<RenderFpsSelection> segments = null;

            var fps = PresetFieldsForm<RenderUserPreset>.Spinner(
                RenderPresets.FpsChoiceOf(preset.MaxFps, rates).Choice == RenderFpsChoice.Custom
                    ? Math.Min(RenderPresets.ClampFps(preset.MaxFps), max)
                    : ceiling != null ? max : 30,
                1, max, "fps",
                v =>
                {
                    if (segments.TryGetSelected(out var s) && s.Choice == RenderFpsChoice.Custom)
                        set(p => p.MaxFps = RenderPresets.ClampFps(v));
                });
            AutomationProperties.SetName(fps, CustomFpsName);

            var cells = new List<(RenderFpsSelection, string, string)>
            {
                (new RenderFpsSelection(RenderFpsChoice.Actual, -1), "Actual", "The fastest clip's own rate"),
            };
            for (var i = 0; i < rates.Count; i++)
                cells.Add((new RenderFpsSelection(RenderFpsChoice.Preset, i), rates[i].ToString(CultureInfo.InvariantCulture) + " fps", null));
            cells.Add((new RenderFpsSelection(RenderFpsChoice.Custom, -1), "Custom", "A rate of your own, still a cap: never above the fastest clip"));

            segments = new SegmentBar<RenderFpsSelection>(cells, selection =>
            {
                fps.IsVisible = selection.Choice == RenderFpsChoice.Custom;
                var custom = fps.Value is { } v ? (int)Math.Round(v) : 0;
                set(p => p.MaxFps = RenderPresets.FpsOfChoice(selection, rates, custom));
            });

            // like the size cells, a preset at or above the fastest clip could not lower anything,
            // so it is shown but disabled
            if (canLower != null)
            {
                for (var i = 0; i < rates.Count; i++)
                    segments.SetEnabled(new RenderFpsSelection(RenderFpsChoice.Preset, i), canLower(rates[i]));
            }

            var initial = RenderPresets.FpsChoiceOf(preset.MaxFps, rates, canLower);
            segments.Select(initial);
            fps.IsVisible = initial.Choice == RenderFpsChoice.Custom;

            if (ceiling is not { } rate)
                return new StackPanel { Spacing = 8, Children = { segments.Root, fps } };

            // the rate the file will actually be encoded at, through the same rule the render
            // applies: a cap at or above the fastest clip reads as the clip's own rate
            var caption = PresetFieldsForm<RenderUserPreset>.Hint("");
            form.AddRule(() => caption.Text = RenderFrameRate.Describe(RenderFrameRate.Resolve(rate, form.Current?.MaxFps ?? 0)));

            return new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    segments.Root,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { fps, caption } },
                },
            };
        }

        private Control AfterRenderField(RenderUserPreset preset, Action<Action<RenderUserPreset>> set)
        {
            var copy = new CheckBox { Content = "Copy file to clipboard", IsChecked = preset.CopyToClipboard };
            copy.IsCheckedChanged += (_, _) => set(p => p.CopyToClipboard = copy.IsChecked == true);

            var reveal = new CheckBox { Content = "Show in folder", IsChecked = preset.ShowInFolder };
            reveal.IsCheckedChanged += (_, _) => set(p => p.ShowInFolder = reveal.IsChecked == true);

            // closes the editor as the render starts; the entry goes only once the file is written,
            // so a failed or canceled render loses nothing. Offered only where there is a Recents
            // session to delete.
            var canDelete = _project?.CanDeleteSession ?? true;
            var delete = new CheckBox { Content = "Delete session", IsChecked = preset.DeleteSession && canDelete, IsVisible = canDelete };
            ToolTip.SetTip(delete, "Closes the editor and deletes the session from Recents once the video has rendered successfully");
            // the one row here that destroys something
            var warningText = PresetFieldsForm<RenderUserPreset>.Hint(
                "Rendering closes the editor. Once the video is written, the source recording and all its metadata are deleted.", 360);
            warningText.Bind(TextBlock.ForegroundProperty, warningText.GetResourceObservable("SemiColorWarning"));
            var warning = WithIndent(warningText);
            warning.IsVisible = delete.IsChecked == true;
            delete.IsCheckedChanged += (_, _) =>
            {
                warning.IsVisible = delete.IsChecked == true;
                set(p => p.DeleteSession = delete.IsChecked == true);
            };

            return new StackPanel { Spacing = 6, Children = { copy, reveal, delete, warning } };
        }

        /// <summary>A hint under a check box, level with the box's text.</summary>
        private static Control WithIndent(Control hint)
        {
            hint.Margin = new Thickness(24, 0, 0, 0);
            hint.HorizontalAlignment = HorizontalAlignment.Left;
            return hint;
        }
    }
}
