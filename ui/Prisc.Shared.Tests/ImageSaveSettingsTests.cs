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
    /// <summary>The image editor's built-in and custom save presets, the Copy and last-used ids
    /// and the "Edit with Prisc" switch, through the real settings file (SettingsRoundTripTests'
    /// style) — including the migration of 17f73f7d's files, which stored the built-ins as
    /// editable seeds.</summary>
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

        private void WriteFile(string editorJson)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            File.WriteAllText(_path, "{ \"Editor\": " + editorJson + " }");
        }

        private static string PresetJson(Guid id, string name, string format, string extra = "") =>
            $"{{ \"Id\": \"{id}\", \"Name\": \"{name}\", \"Description\": \"\", \"Format\": \"{format}\", \"Quality\": 90, " +
            $"\"Lossless\": false, \"ScalePercent\": 100, \"MaxWidth\": 0, \"MaxHeight\": 0, \"MaxFileSizeKB\": 0, " +
            $"\"JpegBackground\": \"#FFFFFFFF\"{extra} }}";

        [Fact]
        public void BuiltIns_AreTheFourFixedPresets()
        {
            var presets = ImageSavePreset.BuiltIns;
            Assert.Equal(new[] { "Maximum quality", "Better compression", "Balanced", "Space saver" }, presets.Select(p => p.Name));
            Assert.Equal(new[] { ImageSaveFormat.Png, ImageSaveFormat.WebP, ImageSaveFormat.WebP, ImageSaveFormat.Jpeg }, presets.Select(p => p.Format));
            Assert.True(presets[1].Lossless);
            Assert.False(presets[2].Lossless);
            Assert.Equal(80, presets[2].Quality);
            Assert.Equal(85, presets[3].Quality);
            Assert.Equal(1024, presets[3].MaxFileSizeKB);
            Assert.Equal(Colors.White, presets[3].JpegBackground);

            // the ids 17f73f7d seeded the editable list with, so what named a seed finds the built-in
            Assert.Equal(
                new[] { ImageSavePreset.MaximumQualityId, ImageSavePreset.BetterCompressionId, ImageSavePreset.BalancedId, ImageSavePreset.SpaceSaverId },
                presets.Select(p => p.Id));
            Assert.All(presets, p => Assert.True(p.IsBuiltIn));
            Assert.Same(presets[0], ImageSavePreset.MaximumQuality);
            Assert.Equal(presets, ImageSavePreset.CreateBuiltIns());
            Assert.False(new ImageSavePreset().IsBuiltIn);
        }

        [Fact]
        public void Defaults_WhenAbsentFromFile()
        {
            var loaded = SettingsService.Load(_path).Editor;

            Assert.Empty(loaded.CustomImageSavePresets);
            Assert.Equal(ImageSavePreset.MaximumQualityId, loaded.DefaultCopyPresetId);
            Assert.Equal(ImageSavePreset.MaximumQualityId, loaded.LastSavePresetId);
            Assert.Null(loaded.LastCustomSaveOptions);
            Assert.Same(ImageSavePreset.MaximumQuality, loaded.ResolveCopyPreset());
            Assert.Equal(ImageSavePreset.BuiltIns, loaded.AllImageSavePresets());
        }

        [Fact]
        public void Load_17f73f7dFile_DropsSeedEntries_KeepsCustom()
        {
            var custom = Guid.NewGuid();
            WriteFile("{ \"ImageSavePresets\": [ " +
                      PresetJson(ImageSavePreset.MaximumQualityId, "Maximum quality", "Png") + ", " +
                      PresetJson(ImageSavePreset.BetterCompressionId, "Better compression", "WebP") + ", " +
                      // a seed the owner renamed is dropped too: the built-in stands in for it
                      PresetJson(ImageSavePreset.BalancedId, "My balanced", "WebP") + ", " +
                      PresetJson(ImageSavePreset.SpaceSaverId, "Space saver", "Jpeg") + ", " +
                      PresetJson(custom, "Tiny", "Jpeg") +
                      " ], " +
                      $"\"DefaultSavePresetId\": \"{ImageSavePreset.BalancedId}\", " +
                      $"\"DefaultCopyPresetId\": \"{custom}\" }}");

            var loaded = SettingsService.Load(_path).Editor;

            var only = Assert.Single(loaded.CustomImageSavePresets);
            Assert.Equal(custom, only.Id);
            Assert.Equal("Tiny", only.Name);
            Assert.Equal(ImageSaveFormat.Jpeg, only.Format);

            Assert.Equal(custom, loaded.DefaultCopyPresetId);
            Assert.Same(only, loaded.ResolveCopyPreset());
            Assert.Equal(new[] { "Maximum quality", "Better compression", "Balanced", "Space saver", "Tiny" },
                loaded.AllImageSavePresets().Select(p => p.Name));
        }

        [Fact]
        public void Load_StaleCopyId_FallsBackToMaximumQuality()
        {
            // 17f73f7d did not clear the Copy default when its preset was deleted
            WriteFile($"{{ \"ImageSavePresets\": [], \"DefaultCopyPresetId\": \"{Guid.NewGuid()}\" }}");

            var loaded = SettingsService.Load(_path).Editor;

            Assert.Equal(ImageSavePreset.MaximumQualityId, loaded.DefaultCopyPresetId);
            var defaults = SettingsReset.CreateDefaults(new SettingsEditor());
            var pd = System.ComponentModel.TypeDescriptor.GetProperties(loaded)[nameof(SettingsEditor.DefaultCopyPresetId)];
            Assert.True(SettingsReset.IsDefault(loaded, pd, defaults));

            // a Copy default that names a built-in or a custom preset is kept
            var custom = Guid.NewGuid();
            WriteFile("{ \"ImageSavePresets\": [ " + PresetJson(custom, "Tiny", "Jpeg") + " ], " +
                      $"\"DefaultCopyPresetId\": \"{custom}\" }}");
            Assert.Equal(custom, SettingsService.Load(_path).Editor.DefaultCopyPresetId);
            WriteFile($"{{ \"DefaultCopyPresetId\": \"{ImageSavePreset.SpaceSaverId}\" }}");
            Assert.Equal(ImageSavePreset.SpaceSaverId, SettingsService.Load(_path).Editor.DefaultCopyPresetId);
        }

        [Fact]
        public void Load_OneCustom_GivesExactlyOne()
        {
            // the binder appends a file's items into the list the property holds; the separate
            // bind replaces it, so a file with one preset never loads two
            var id = Guid.NewGuid();
            WriteFile("{ \"ImageSavePresets\": [ " + PresetJson(id, "Only", "WebP") + " ] }");

            var loaded = SettingsService.Load(_path).Editor;

            Assert.Equal(id, Assert.Single(loaded.CustomImageSavePresets).Id);
        }

        [Fact]
        public void Load_NullAndEmptyEntries_AreDropped()
        {
            // a hand-edited file: the binder reads null and {} as empty sections, which must not
            // turn into an "Untitled" preset with a fresh id
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            WriteFile("{ \"ImageSavePresets\": [ null, " + PresetJson(first, "First", "WebP") + ", {}, " +
                      PresetJson(second, "Second", "Jpeg") + ", null ] }");

            var loaded = SettingsService.Load(_path).Editor;

            Assert.Equal(new[] { first, second }, loaded.CustomImageSavePresets.Select(p => p.Id));
            Assert.Equal(new[] { "First", "Second" }, loaded.CustomImageSavePresets.Select(p => p.Name));
        }

        [Fact]
        public void Save_AfterMigration_OmitsDefaultSavePresetIdAndSeeds()
        {
            var custom = Guid.NewGuid();
            WriteFile("{ \"ImageSavePresets\": [ " +
                      PresetJson(ImageSavePreset.MaximumQualityId, "Maximum quality", "Png") + ", " +
                      PresetJson(custom, "Mine", "WebP") + " ], " +
                      $"\"DefaultSavePresetId\": \"{ImageSavePreset.SpaceSaverId}\" }}");

            var loaded = SettingsService.Load(_path);
            SettingsService.Save(loaded, _path);

            var json = File.ReadAllText(_path);
            Assert.DoesNotContain("DefaultSavePresetId", json);

            // still the file's key (17f73f7d's own build reads the custom presets back), holding
            // the custom preset alone
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var written = doc.RootElement.GetProperty("Editor").GetProperty("ImageSavePresets")
                .EnumerateArray().Select(e => e.GetProperty("Id").GetGuid()).ToList();
            Assert.Equal(new[] { custom }, written);

            var again = SettingsService.Load(_path).Editor;
            Assert.Equal(custom, Assert.Single(again.CustomImageSavePresets).Id);
        }

        [Fact]
        public void CustomPresets_RoundTrip()
        {
            var tiny = new ImageSavePreset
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
            original.Editor.CustomImageSavePresets = new List<ImageSavePreset> { tiny, lossless };
            original.Editor.DefaultCopyPresetId = tiny.Id;
            original.Editor.LastSavePresetId = lossless.Id;

            SettingsService.Save(original, _path);
            var loaded = SettingsService.Load(_path).Editor;

            Assert.Equal(new[] { tiny, lossless }, loaded.CustomImageSavePresets);
            Assert.Equal(tiny.Id, loaded.DefaultCopyPresetId);
            Assert.Equal(lossless.Id, loaded.LastSavePresetId);
            Assert.Same(loaded.CustomImageSavePresets[0], loaded.ResolveCopyPreset());
        }

        [Fact]
        public void LastCustomSaveOptions_RoundTrips_JpegBackground_AndEmptyId()
        {
            var options = new ImageSavePreset
            {
                Id = Guid.Empty,
                Name = "",
                Format = ImageSaveFormat.Jpeg,
                Quality = 64,
                ScalePercent = 75,
                MaxFileSizeKB = 512,
                JpegBackground = Color.FromArgb(0xFF, 0x11, 0x22, 0x33),
            };

            var original = new SettingsRoot();
            original.Editor.LastCustomSaveOptions = options;

            SettingsService.Save(original, _path);
            var loaded = SettingsService.Load(_path).Editor.LastCustomSaveOptions;

            Assert.Equal(options, loaded);
            Assert.Equal(Guid.Empty, loaded.Id);
            Assert.Equal(Color.FromArgb(0xFF, 0x11, 0x22, 0x33), loaded.JpegBackground);
        }

        [Fact]
        public void LastSavePresetId_Empty_RoundTrips()
        {
            // Empty is "More options…", and must be written, not dropped for the default
            var original = new SettingsRoot();
            original.Editor.LastSavePresetId = Guid.Empty;

            SettingsService.Save(original, _path);

            Assert.Contains($"\"LastSavePresetId\": \"{Guid.Empty}\"", File.ReadAllText(_path));
            Assert.Equal(Guid.Empty, SettingsService.Load(_path).Editor.LastSavePresetId);
        }

        [Fact]
        public void CustomPresets_AcceptEmptyAndNull()
        {
            var editor = new SettingsEditor();
            editor.CustomImageSavePresets = new List<ImageSavePreset>();
            Assert.Empty(editor.CustomImageSavePresets);

            editor.CustomImageSavePresets = null;
            Assert.NotNull(editor.CustomImageSavePresets);
            Assert.Empty(editor.CustomImageSavePresets);
        }

        [Fact]
        public void CustomPresets_Setter_FiltersBuiltInIdsAndNulls()
        {
            var editor = new SettingsEditor();
            var mine = new ImageSavePreset { Name = "Mine" };
            editor.CustomImageSavePresets = new List<ImageSavePreset>
            {
                null,
                ImageSavePreset.BuiltIns[2] with { Name = "Edited seed" },
                mine,
                ImageSavePreset.MaximumQuality,
            };

            Assert.Equal(new[] { mine }, editor.CustomImageSavePresets);
        }

        [Fact]
        public void ResolveCopyPreset_FindsBuiltInsAndCustom_AndFallsBackToMaximumQuality()
        {
            var editor = new SettingsEditor();
            var mine = new ImageSavePreset { Name = "Mine", Format = ImageSaveFormat.WebP };
            editor.CustomImageSavePresets = new List<ImageSavePreset> { mine };

            editor.DefaultCopyPresetId = ImageSavePreset.SpaceSaverId;
            Assert.Same(ImageSavePreset.BuiltIns[3], editor.ResolveCopyPreset());

            editor.DefaultCopyPresetId = mine.Id;
            Assert.Same(editor.CustomImageSavePresets[0], editor.ResolveCopyPreset());

            // a deleted preset's id
            editor.DefaultCopyPresetId = Guid.NewGuid();
            Assert.Same(ImageSavePreset.MaximumQuality, editor.ResolveCopyPreset());
        }

        [Fact]
        public void AllImageSavePresets_AreBuiltInsThenCustom()
        {
            var editor = new SettingsEditor();
            var a = new ImageSavePreset { Name = "A" };
            var b = new ImageSavePreset { Name = "B" };
            editor.CustomImageSavePresets = new List<ImageSavePreset> { a, b };

            Assert.Equal(ImageSavePreset.BuiltIns.Concat(new[] { a, b }), editor.AllImageSavePresets());
        }

        [Fact]
        public void Presets_ComputedMembers_AreNotWritten()
        {
            var original = new SettingsRoot();
            original.Editor.CustomImageSavePresets = new List<ImageSavePreset> { new() { Name = "Mine" } };
            SettingsService.Save(original, _path);

            var json = File.ReadAllText(_path);
            Assert.DoesNotContain("\"DisplayName\"", json);
            Assert.DoesNotContain("\"IsLossy\"", json);
            Assert.DoesNotContain("\"KeepsTransparency\"", json);
            Assert.DoesNotContain("\"IsPixelExact\"", json);
            Assert.DoesNotContain("\"IsBuiltIn\"", json);
            Assert.DoesNotContain("\"CustomImageSavePresets\"", json);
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
        public void SavingGroupReset_SeesCustomPresetsAsChanged()
        {
            var defaults = SettingsReset.CreateDefaults(new SettingsEditor());
            var editor = new SettingsEditor();
            var pd = System.ComponentModel.TypeDescriptor.GetProperties(editor)[nameof(SettingsEditor.CustomImageSavePresets)];

            // no custom presets is the default
            Assert.True(SettingsReset.IsDefault(editor, pd, defaults));

            editor.CustomImageSavePresets = new List<ImageSavePreset> { new() { Name = "Mine" } };
            Assert.False(SettingsReset.IsDefault(editor, pd, defaults));

            SettingsReset.Reset(editor, pd, defaults);
            Assert.True(SettingsReset.IsDefault(editor, pd, defaults));
            Assert.Empty(editor.CustomImageSavePresets);
        }
    }
}
