using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Prisc.Config;
using Prisc.Interop.Testing;
using Xunit;

namespace Prisc.Shared.Tests
{
    /// <summary>The image editor's save presets, the two default preset ids and the "Edit with
    /// Prisc" switch, through the real settings file (SettingsRoundTripTests' style).</summary>
    public class ImageSaveSettingsTests : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "PriscSettingsTests", Guid.NewGuid() + ".json");

        private static bool IsDebugBuild =>
#if DEBUG
            true;
#else
            false;
#endif

        // every settings load and save goes through prisc_interop (the hotkey gestures)
        public ImageSaveSettingsTests() => InteropTestGate.Require();

        public void Dispose()
        {
            try
            {
                if (File.Exists(_path))
                    File.Delete(_path);
            }
            catch { }
        }

        [Fact]
        public void Presets_DefaultToTheFourSeeds_WhenAbsentFromFile()
        {
            var loaded = SettingsService.Load(_path);

            var presets = loaded.Editor.ImageSavePresets;
            Assert.Equal(new[] { "Maximum quality", "Better compression", "Balanced", "Space saver" }, presets.Select(p => p.Name));
            Assert.Equal(new[] { ImageSaveFormat.Png, ImageSaveFormat.WebP, ImageSaveFormat.WebP, ImageSaveFormat.Jpeg }, presets.Select(p => p.Format));
            Assert.Equal(ImageSaveFormat.Png, presets[0].Format);
            Assert.True(presets[1].Lossless);
            Assert.False(presets[2].Lossless);
            Assert.Equal(80, presets[2].Quality);
            Assert.Equal(85, presets[3].Quality);
            Assert.Equal(1024, presets[3].MaxFileSizeKB);
            Assert.Equal(Colors.White, presets[3].JpegBackground);

            // the seeds keep fixed ids, so the default ids (and a session's last save) can name them
            Assert.Equal(ImageSavePreset.MaximumQualityId, presets[0].Id);
            Assert.Equal(ImageSavePreset.SpaceSaverId, presets[3].Id);
            Assert.Equal(4, presets.Select(p => p.Id).Distinct().Count());
        }

        [Fact]
        public void DefaultPresetIds_DefaultToMaximumQuality_WhenAbsentFromFile()
        {
            var loaded = SettingsService.Load(_path);

            // today's behaviour: Save and Copy both write a full-quality PNG
            Assert.Equal(ImageSavePreset.MaximumQualityId, loaded.Editor.DefaultSavePresetId);
            Assert.Equal(ImageSavePreset.MaximumQualityId, loaded.Editor.DefaultCopyPresetId);
            Assert.Equal("Maximum quality", loaded.Editor.ResolveSavePreset().Name);
            Assert.Equal("Maximum quality", loaded.Editor.ResolveCopyPreset().Name);
        }

        [Fact]
        public void Presets_RoundTrip_AndReplaceTheSeeds()
        {
            var custom = new ImageSavePreset
            {
                Name = "Tiny",
                Description = "for chat",
                Format = ImageSaveFormat.Jpeg,
                Quality = 70,
                ScalePercent = 50,
                MaxWidth = 1280,
                MaxHeight = 720,
                MaxFileSizeKB = 300,
                JpegBackground = Color.FromRgb(0x20, 0x30, 0x40),
            };
            var lossless = new ImageSavePreset { Name = "Lossless", Format = ImageSaveFormat.WebP, Lossless = true };

            var original = new SettingsRoot();
            original.Editor.ImageSavePresets = new List<ImageSavePreset> { custom, lossless };
            original.Editor.DefaultSavePresetId = lossless.Id;
            original.Editor.DefaultCopyPresetId = custom.Id;

            SettingsService.Save(original, _path);
            var loaded = SettingsService.Load(_path);

            // exactly the file's two: the binder alone would have appended them to the four seeds
            Assert.Equal(new[] { custom, lossless }, loaded.Editor.ImageSavePresets);
            Assert.Equal(lossless.Id, loaded.Editor.DefaultSavePresetId);
            Assert.Equal(custom.Id, loaded.Editor.DefaultCopyPresetId);
            Assert.Same(loaded.Editor.ImageSavePresets[1], loaded.Editor.ResolveSavePreset());
            Assert.Same(loaded.Editor.ImageSavePresets[0], loaded.Editor.ResolveCopyPreset());
        }

        [Fact]
        public void Presets_ComputedMembers_AreNotWritten()
        {
            var original = new SettingsRoot();
            SettingsService.Save(original, _path);

            var json = File.ReadAllText(_path);
            Assert.DoesNotContain("\"DisplayName\"", json);
            Assert.DoesNotContain("\"IsLossy\"", json);
            Assert.DoesNotContain("\"KeepsTransparency\"", json);
            Assert.DoesNotContain("\"IsPixelExact\"", json);
        }

        [Fact]
        public void Presets_NeverEmpty()
        {
            var editor = new SettingsEditor();
            editor.ImageSavePresets = new List<ImageSavePreset>();
            Assert.Equal(4, editor.ImageSavePresets.Count);

            editor.ImageSavePresets = null;
            Assert.Equal(4, editor.ImageSavePresets.Count);
        }

        [Fact]
        public void DeletedDefaultPreset_FallsBackToTheFirst()
        {
            var editor = new SettingsEditor();
            var kept = new ImageSavePreset { Name = "Only", Format = ImageSaveFormat.WebP };
            editor.ImageSavePresets = new List<ImageSavePreset> { kept };

            // both defaults still name a seed that is gone now
            Assert.Same(kept, editor.ResolveSavePreset());
            Assert.Same(kept, editor.ResolveCopyPreset());
        }

        [Fact]
        public void EditVerb_DefaultsToWindowsOnly_AndRoundTrips()
        {
            // the same rule as the upload entry: a Windows registration, never from a debug build
            var expected = SettingsEditor.DefaultRegisterExplorerEditVerb;
            Assert.Equal(OperatingSystem.IsWindows() && !IsDebugBuild, expected);
            Assert.Equal(SettingsGeneral.DefaultRegisterExplorerContextMenu, expected);

            var loaded = SettingsService.Load(_path);
            Assert.Equal(expected, loaded.Editor.RegisterExplorerEditVerb);

            var original = new SettingsRoot();
            original.Editor.RegisterExplorerEditVerb = !expected;

            SettingsService.Save(original, _path);
            loaded = SettingsService.Load(_path);

            Assert.Equal(!expected, loaded.Editor.RegisterExplorerEditVerb);
        }

        [Theory]
        [InlineData(true, UploadsMode.On, true)]
        [InlineData(false, UploadsMode.On, false)]
        [InlineData(true, UploadsMode.Off, false)]
        public void UploadVerb_ShowsOnlyWhileUploadsAreOn(bool upload, UploadsMode uploads, bool expected)
        {
            var settings = new SettingsRoot();
            settings.General.RegisterExplorerContextMenu = upload;
            settings.Uploads.Mode = uploads;

            Assert.Equal(expected, settings.ShouldRegisterExplorerContextMenu);
        }

        [Fact]
        public void SavingGroupReset_SeesEditedPresetsAsChanged()
        {
            var defaults = SettingsReset.CreateDefaults(new SettingsEditor());
            var editor = new SettingsEditor();
            var pd = System.ComponentModel.TypeDescriptor.GetProperties(editor)[nameof(SettingsEditor.ImageSavePresets)];

            // fresh seeds compare equal (records), so an untouched list is "at its default"
            Assert.True(SettingsReset.IsDefault(editor, pd, defaults));

            var list = editor.ImageSavePresets.ToList();
            list[2] = list[2] with { Quality = 70 };
            editor.ImageSavePresets = list;
            Assert.False(SettingsReset.IsDefault(editor, pd, defaults));

            SettingsReset.Reset(editor, pd, defaults);
            Assert.True(SettingsReset.IsDefault(editor, pd, defaults));
        }
    }
}
