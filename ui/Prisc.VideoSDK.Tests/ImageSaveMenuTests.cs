using System;
using System.Collections.Generic;
using System.IO;
using Prisc.Config;
using Prisc.Config.Presets;
using Prisc.UI;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    /// <summary>
    /// The image editor's Save rules (<see cref="ImageSaveMenu"/>) over a real settings object and
    /// session: the preset Save writes with, the menu row that carries the check (always the same
    /// answer), Save's tip, what the options dialog opens on, and what a save records.
    /// </summary>
    public sealed class ImageSaveMenuTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "PriscImageSaveMenuTests", Guid.NewGuid().ToString("N"));
        private readonly List<SessionInfo> _sessions = new();

        public ImageSaveMenuTests()
        {
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            foreach (var session in _sessions)
                session.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private SessionInfo NewSession()
        {
            var folder = Path.Combine(_dir, "s" + _sessions.Count);
            Directory.CreateDirectory(folder);
            var session = new SessionInfo(Path.Combine(folder, "session.json"));
            _sessions.Add(session);
            return session;
        }

        private string FileIn(string name) => Path.Combine(_dir, name);

        private static string Key(Guid id) => ImagePresetKind.KeyOf(id);

        [Fact]
        public void NoDestination_CheckFollowsTheLastSave_AndEmptyIsMore()
        {
            var editor = new SettingsEditor { LastSavePresetId = ImageSavePreset.BalancedId };
            var session = NewSession();

            Assert.False(ImageSaveMenu.HasUsableDestination(session));
            Assert.Equal(Key(ImageSavePreset.BalancedId), ImageSaveMenu.CheckedKey(editor, session));

            editor.LastSavePresetId = Guid.Empty;
            Assert.Equal(CustomPresets.MoreKey, ImageSaveMenu.CheckedKey(editor, session));

            Assert.StartsWith("Save As (Ctrl+S)", ImageSaveMenu.SaveTip(editor, session, "Ctrl+S", "Ctrl+Shift+S"));
        }

        [Fact]
        public void Destination_ChecksAndSavesWithTheSessionsPreset()
        {
            var editor = new SettingsEditor { LastSavePresetId = ImageSavePreset.SpaceSaverId };
            var session = NewSession();
            session.SaveDestination = FileIn("shot.webp");
            session.SavePresetId = ImageSavePreset.BalancedId;

            Assert.True(ImageSaveMenu.HasUsableDestination(session));
            Assert.Same(ImageSavePreset.BuiltIns[2], ImageSaveMenu.ResolveSave(editor, session));
            Assert.Equal(Key(ImageSavePreset.BalancedId), ImageSaveMenu.CheckedKey(editor, session));
            Assert.Contains("Save to shot.webp with Balanced (Ctrl+S)", ImageSaveMenu.SaveTip(editor, session, "Ctrl+S", "Ctrl+Shift+S"));
        }

        [Fact]
        public void DeletedCustomSessionPreset_ChecksWhatSaveFallsBackTo()
        {
            var mine = new ImageSavePreset { Name = "Mine", Format = ImageSaveFormat.Jpeg, Quality = 40 };
            var editor = new SettingsEditor { CustomImageSavePresets = new List<ImageSavePreset> { mine } };
            var session = NewSession();
            session.SaveDestination = FileIn("shot.jpg");
            session.SavePresetId = mine.Id;
            Assert.Equal(Key(mine.Id), ImageSaveMenu.CheckedKey(editor, session));

            CustomPresets.Delete(new ImagePresetKind(editor), Key(mine.Id));

            var save = ImageSaveMenu.ResolveSave(editor, session);
            Assert.Equal(ImageSavePreset.SpaceSaverId, save.Id); // the first JPEG preset
            Assert.Equal(Key(save.Id), ImageSaveMenu.CheckedKey(editor, session));
        }

        [Fact]
        public void AdHocOptions_CheckMore_AndTheTipSaysCustomSettings()
        {
            var editor = new SettingsEditor();
            var session = NewSession();
            var options = new ImageSavePreset { Id = Guid.Empty, Name = "", Format = ImageSaveFormat.Jpeg, Quality = 64 };
            session.SaveDestination = FileIn("shot.jpg");
            session.SavePresetId = Guid.Empty;
            session.SaveOptions = options;

            Assert.Equal(options, ImageSaveMenu.ResolveSave(editor, session));
            Assert.Equal(CustomPresets.MoreKey, ImageSaveMenu.CheckedKey(editor, session));
            Assert.Contains("with your custom settings", ImageSaveMenu.SaveTip(editor, session, "Ctrl+S", "Ctrl+Shift+S"));
            Assert.Equal(options, ImageSaveMenu.DialogPrefill(editor, session));
        }

        [Fact]
        public void TwoSessions_WithDifferentAdHocOptions_EachResolveTheirOwn()
        {
            var editor = new SettingsEditor();
            var a = NewSession();
            var b = NewSession();
            var aOptions = new ImageSavePreset { Id = Guid.Empty, Format = ImageSaveFormat.WebP, Quality = 30 };
            var bOptions = new ImageSavePreset { Id = Guid.Empty, Format = ImageSaveFormat.WebP, Quality = 70 };
            a.SaveDestination = FileIn("a.webp");
            b.SaveDestination = FileIn("b.webp");
            ImageSaveMenu.RecordSaved(editor, a, aOptions);
            ImageSaveMenu.RecordSaved(editor, b, bOptions);

            Assert.Equal(30, ImageSaveMenu.ResolveSave(editor, a).Quality);
            Assert.Equal(70, ImageSaveMenu.ResolveSave(editor, b).Quality);
        }

        [Fact]
        public void DialogRunEqualToABuiltIn_RecordsTheBuiltIn_AndClearsTheSessionOptions()
        {
            var editor = new SettingsEditor();
            var session = NewSession();
            session.SaveDestination = FileIn("shot.png");
            session.SavePresetId = Guid.Empty;
            session.SaveOptions = new ImageSavePreset { Id = Guid.Empty, Format = ImageSaveFormat.Png, ScalePercent = 50 };

            // a PNG run with a leftover quality writes the same file as Maximum quality
            var values = ImageSaveMenu.AsAdHoc(ImageSavePreset.MaximumQuality with { Quality = 33 });
            var preset = ImageSaveMenu.PresetForDialogRun(editor, values, savedPresetKey: null);
            Assert.Same(ImageSavePreset.MaximumQuality, preset);

            ImageSaveMenu.RecordSaved(editor, session, preset);

            Assert.Equal(ImageSavePreset.MaximumQualityId, session.SavePresetId);
            Assert.Null(session.SaveOptions);
            Assert.Equal(ImageSavePreset.MaximumQualityId, editor.LastSavePresetId);
            Assert.Equal(Key(ImageSavePreset.MaximumQualityId), ImageSaveMenu.CheckedKey(editor, session));
        }

        [Fact]
        public void DialogRunMatchingNothing_IsAdHoc_AndRemembersMore()
        {
            var editor = new SettingsEditor();
            var session = NewSession();
            session.SaveDestination = FileIn("shot.webp");
            var values = new ImageSavePreset { Name = "ignored", Format = ImageSaveFormat.WebP, Quality = 55, MaxWidth = 800 };

            var preset = ImageSaveMenu.PresetForDialogRun(editor, values, savedPresetKey: null);
            Assert.Equal(Guid.Empty, preset.Id);
            Assert.Equal("", preset.Name);
            Assert.Equal(55, preset.Quality);

            ImageSaveMenu.RecordSaved(editor, session, preset);

            Assert.Equal(Guid.Empty, session.SavePresetId);
            Assert.Equal(preset, session.SaveOptions);
            Assert.Equal(Guid.Empty, editor.LastSavePresetId);
            Assert.Equal(CustomPresets.MoreKey, new ImagePresetKind(editor).LastUsedKey);
            Assert.Equal(CustomPresets.MoreKey, ImageSaveMenu.CheckedKey(editor, session));
        }

        [Fact]
        public void DialogRunSavedAsAPreset_RecordsThatPreset()
        {
            var editor = new SettingsEditor();
            var kind = new ImagePresetKind(editor);
            var values = ImageSaveMenu.AsAdHoc(new ImageSavePreset { Format = ImageSaveFormat.WebP, Quality = 55 });
            kind.SetCustom(CustomPresets.Upsert(kind, values, "  Web  ", out var saved));

            var preset = ImageSaveMenu.PresetForDialogRun(editor, values, kind.IdOf(saved));

            Assert.Equal(saved, preset);
            Assert.Equal("Web", preset.Name);
            Assert.NotEqual(Guid.Empty, preset.Id);
        }

        [Fact]
        public void SessionNamingAMigratedSeed_ResolvesToTheBuiltIn()
        {
            // 17f73f7d stored the four built-ins as editable seeds; the setter drops them
            var editor = new SettingsEditor
            {
                CustomImageSavePresets = new List<ImageSavePreset>(ImageSavePreset.CreateBuiltIns()) { new() { Name = "Mine" } },
            };
            Assert.Single(editor.CustomImageSavePresets);

            var session = NewSession();
            session.SaveDestination = FileIn("shot.webp");
            session.SavePresetId = ImageSavePreset.BetterCompressionId;

            Assert.Same(ImageSavePreset.BuiltIns[1], ImageSaveMenu.ResolveSave(editor, session));
            Assert.Equal(Key(ImageSavePreset.BetterCompressionId), ImageSaveMenu.CheckedKey(editor, session));
        }

        [Fact]
        public void DestinationWhoseFolderIsGone_IsNotUsable()
        {
            var editor = new SettingsEditor { LastSavePresetId = ImageSavePreset.SpaceSaverId };
            var session = NewSession();
            session.SaveDestination = Path.Combine(_dir, "gone", "shot.png");
            session.SavePresetId = ImageSavePreset.MaximumQualityId;

            Assert.False(ImageSaveMenu.HasUsableDestination(session));
            Assert.Contains("no longer exists", ImageSaveMenu.SaveTip(editor, session, "Ctrl+S", "Ctrl+Shift+S"));
            // the menu then checks what a new save would, as without a destination
            Assert.Equal(Key(ImageSavePreset.SpaceSaverId), ImageSaveMenu.CheckedKey(editor, session));
        }

        [Fact]
        public void DialogPrefill_WithoutADestination_PrefersTheLastDialogValues()
        {
            var last = new ImageSavePreset { Id = Guid.Empty, Format = ImageSaveFormat.WebP, Quality = 42 };
            var editor = new SettingsEditor { LastSavePresetId = ImageSavePreset.SpaceSaverId, LastCustomSaveOptions = last };
            var session = NewSession();

            Assert.Equal(last, ImageSaveMenu.DialogPrefill(editor, session));

            editor.LastCustomSaveOptions = null;
            Assert.Same(ImageSavePreset.BuiltIns[3], ImageSaveMenu.DialogPrefill(editor, session));

            editor.LastSavePresetId = Guid.Empty;
            Assert.Same(ImageSavePreset.MaximumQuality, ImageSaveMenu.DialogPrefill(editor, session));
        }

        [Fact]
        public void DialogPrefill_WithADestination_IsWhatSaveWouldWrite()
        {
            var editor = new SettingsEditor { LastCustomSaveOptions = new ImageSavePreset { Id = Guid.Empty, Format = ImageSaveFormat.WebP } };
            var session = NewSession();
            session.SaveDestination = FileIn("shot.jpg");
            session.SavePresetId = ImageSavePreset.SpaceSaverId;

            Assert.Same(ImageSavePreset.BuiltIns[3], ImageSaveMenu.DialogPrefill(editor, session));
        }

        [Fact]
        public void Captions_SummarizeEveryPreset_LikeTheSettingsList()
        {
            Assert.Equal(ImageSavePreset.Summarize(ImageSavePreset.MaximumQuality), ImageSaveMenu.Caption(ImageSavePreset.MaximumQuality));

            var mine = new ImageSavePreset { Name = "Mine", Format = ImageSaveFormat.WebP, Quality = 70, ScalePercent = 50 };
            Assert.Equal(ImageSavePreset.Summarize(mine), ImageSaveMenu.Caption(mine));
            Assert.StartsWith("WebP · quality 70", ImageSaveMenu.Caption(mine));

            Assert.Equal("your custom settings", ImageSaveMenu.NameOf(ImageSaveMenu.AsAdHoc(mine)));
            Assert.Equal("Untitled", ImageSaveMenu.NameOf(mine with { Name = " " }));
        }
    }
}
