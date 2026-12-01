using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Prisc.Config;
using Prisc.Config.Presets;
using Prisc.UI.Services;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    /// <summary>
    /// The video editor's render presets as the shared preset code sees them
    /// (<see cref="RenderPresetKind"/>, the built-in keys, the last-used key, the summaries and the
    /// value↔choice mappings the dialog and the settings list share), and the image session's
    /// ad-hoc save options surviving the session file. Framework-free.
    /// </summary>
    public class RenderPresetKindTests
    {
        private static RenderUserPreset User(string id, string name, int crf = 23) =>
            new() { Id = id, Name = name, Crf = crf, MaxHeight = 1080, MaxFps = 60, CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

        [Fact]
        public void BuiltInKeys_RoundTrip_AndAreNeverGuids()
        {
            foreach (var preset in RenderPresets.BuiltInOrder)
            {
                var key = RenderPresets.KeyOf(preset);
                Assert.True(RenderPresets.TryParseKey(key, out var parsed));
                Assert.Equal(preset, parsed);
                Assert.False(Guid.TryParse(key, out _));
            }

            Assert.Equal(new[] { RenderPreset.Share, RenderPreset.BestQuality, RenderPreset.SmallFile }, RenderPresets.BuiltInOrder);
            Assert.Null(RenderPresets.KeyOf(RenderPreset.Custom));
            Assert.Null(RenderPresets.KeyOf(RenderPreset.User));
            Assert.False(RenderPresets.TryParseKey(Guid.NewGuid().ToString("N"), out _));
            Assert.False(RenderPresets.TryParseKey(CustomPresets.MoreKey, out _));
            Assert.False(RenderPresets.TryParseKey(null, out _));
        }

        [Fact]
        public void BuiltInAsUserPreset_HasItsOwnCaps_AndTheStandingChoices()
        {
            var settings = new SettingsVideoEditor
            {
                HardwareEncodeRender = true,
                RenderContainer = VideoContainer.Mkv,
                CopyToClipboardAfterRender = true,
                ShowInFolderAfterRender = true,
                CustomRenderCrf = 40, // the dialog's own values never leak into a built-in
            };

            var small = RenderPresets.BuiltInAsUserPreset(RenderPreset.SmallFile, settings);

            Assert.Equal((RenderPresets.SmallFileKey, "Small file", 29, 720, 30), (small.Id, small.Name, small.Crf, small.MaxHeight, small.MaxFps));
            Assert.True(small.HardwareEncoder && small.CopyToClipboard && small.ShowInFolder);
            Assert.Equal(VideoContainer.Mkv, small.Container);
            Assert.False(small.DeleteSession);

            // exactly what the menu row renders
            var request = RenderPresets.Create(RenderPreset.SmallFile, settings);
            Assert.Equal(request, RenderPresets.Create(small) with { DeleteSession = request.DeleteSession });
        }

        [Fact]
        public void Kind_ListsBuiltInsThenCustom_KeepingEmptyNames()
        {
            var settings = new SettingsVideoEditor { RenderUserPresets = new() { User("a", "Discord"), null, User("b", "") } };
            var kind = new RenderPresetKind(settings);

            Assert.Equal(new[] { RenderPresets.ShareKey, RenderPresets.BestQualityKey, RenderPresets.SmallFileKey, "a", "b" },
                CustomPresets.All(kind).Select(kind.IdOf));
            Assert.Equal(new[] { "Share", "Best quality", "Small file" }, kind.BuiltIns.Select(kind.NameOf));
        }

        [Fact]
        public void Load_RenamesCustomPresetsCalledLikeABuiltIn()
        {
            // the render dialog before the shared presets kept a name unique among the user's own
            // only, so a settings file can hold a custom "Share"
            var path = Path.Combine(Path.GetTempPath(), "prisc-render-names-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(path, """
                    { "VideoEditor": {
                        "RenderUserPresets": [
                          { "Id": "a1", "Name": "Share", "Crf": 30, "MaxHeight": 720 },
                          { "Id": "b2", "Name": "share copy", "Crf": 20 },
                          { "Id": "c3", "Name": " best QUALITY ", "Crf": 18 },
                          { "Id": "d4", "Name": "Mine", "Crf": 25 }
                        ],
                        "LastRenderPreset": "User",
                        "LastUserRenderPresetId": "a1" } }
                    """);
                var settings = SettingsService.Load(path).VideoEditor;

                var kind = new RenderPresetKind(settings);

                Assert.Equal(new[] { "Share copy 2", "share copy", "best QUALITY copy", "Mine" }, kind.Custom.Select(kind.NameOf));
                Assert.Equal(new[] { "a1", "b2", "c3", "d4" }, kind.Custom.Select(kind.IdOf));
                Assert.Equal(30, kind.Custom[0].Crf);
                Assert.Equal("a1", kind.LastUsedKey);
                Assert.Equal(CustomPresets.All(kind).Count, CustomPresets.All(kind).Select(kind.NameOf).Distinct(StringComparer.OrdinalIgnoreCase).Count());

                // the dialog can now replace the renamed preset by its name, and a second read changes nothing
                Assert.Equal(CustomPresets.NameClash.Custom, CustomPresets.CheckName(kind, "share copy 2", null, out _));
                var list = settings.RenderUserPresets;
                _ = new RenderPresetKind(settings);
                Assert.Same(list, settings.RenderUserPresets);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void Custom_KeepsEmptyName()
        {
            var settings = new SettingsVideoEditor { RenderUserPresets = new() { User("a", null), User("b", "  ") } };
            var kind = new RenderPresetKind(settings);

            Assert.Equal(2, kind.Custom.Count);
            Assert.Equal("", kind.NameOf(kind.Custom[0]));
            Assert.Equal("Untitled", CustomPresets.DisplayName(kind.NameOf(kind.Custom[1])));
        }

        [Fact]
        public void LastUsedKey_ReadsEveryState()
        {
            var settings = new SettingsVideoEditor { RenderUserPresets = new() { User("a", "Mine") } };
            var kind = new RenderPresetKind(settings);

            Assert.Equal(RenderPresets.ShareKey, kind.LastUsedKey); // a fresh settings file

            settings.LastRenderPreset = RenderPreset.BestQuality;
            Assert.Equal(RenderPresets.BestQualityKey, kind.LastUsedKey);

            settings.LastRenderPreset = RenderPreset.Custom;
            Assert.Equal(CustomPresets.MoreKey, kind.LastUsedKey);

            settings.LastRenderPreset = RenderPreset.User;
            settings.LastUserRenderPresetId = "a";
            Assert.Equal("a", kind.LastUsedKey);

            // a user preset that is gone reads as Share, as the old flyout fell back
            settings.LastUserRenderPresetId = "gone";
            Assert.Equal(RenderPresets.ShareKey, kind.LastUsedKey);
            settings.LastUserRenderPresetId = null;
            Assert.Equal(RenderPresets.ShareKey, kind.LastUsedKey);
        }

        [Fact]
        public void LastUsedKey_WritesEveryState()
        {
            var settings = new SettingsVideoEditor();
            var kind = new RenderPresetKind(settings);

            kind.LastUsedKey = RenderPresets.SmallFileKey;
            Assert.Equal(RenderPreset.SmallFile, settings.LastRenderPreset);

            kind.LastUsedKey = CustomPresets.MoreKey;
            Assert.Equal(RenderPreset.Custom, settings.LastRenderPreset);

            kind.LastUsedKey = "abc";
            Assert.Equal(RenderPreset.User, settings.LastRenderPreset);
            Assert.Equal("abc", settings.LastUserRenderPresetId);

            kind.LastUsedKey = null;
            Assert.Equal(RenderPreset.Share, settings.LastRenderPreset);
            Assert.Null(settings.LastUserRenderPresetId);
        }

        [Fact]
        public void Delete_OnRemoved_FallsBackToShare_OnlyForTheLastUsedPreset()
        {
            var settings = new SettingsVideoEditor
            {
                RenderUserPresets = new() { User("a", "A"), User("b", "B") },
                LastRenderPreset = RenderPreset.User,
                LastUserRenderPresetId = "a",
            };
            var kind = new RenderPresetKind(settings);

            CustomPresets.Delete(kind, "b");
            Assert.Equal(RenderPreset.User, settings.LastRenderPreset);
            Assert.Equal("a", settings.LastUserRenderPresetId);

            CustomPresets.Delete(kind, "a");
            Assert.Empty(settings.RenderUserPresets);
            Assert.Equal(RenderPreset.Share, settings.LastRenderPreset);
            Assert.Null(settings.LastUserRenderPresetId);

            // a built-in is never deleted
            CustomPresets.Delete(kind, RenderPresets.ShareKey);
            Assert.Equal(3, CustomPresets.All(kind).Count);
        }

        [Fact]
        public void ValuesEqual_ComparesEveryRenderField_ButIdentity()
        {
            var kind = new RenderPresetKind(new SettingsVideoEditor());
            var a = User("a", "A");

            Assert.True(kind.ValuesEqual(a, User("b", "Other")));
            Assert.True(kind.ValuesEqual(a, new RenderUserPreset { Crf = 23, MaxHeight = 1080, MaxFps = 60, CreatedUtc = DateTime.UtcNow }));

            foreach (var changed in new Action<RenderUserPreset>[]
                     {
                         p => p.Crf = 24, p => p.MaxHeight = 720, p => p.MaxFps = 30, p => p.HardwareEncoder = true,
                         p => p.Container = VideoContainer.Mkv, p => p.CopyToClipboard = true, p => p.ShowInFolder = true,
                         p => p.DeleteSession = true,
                     })
            {
                var b = a.Clone();
                changed(b);
                Assert.False(kind.ValuesEqual(a, b));
            }

            Assert.False(kind.ValuesEqual(a, null));
        }

        [Fact]
        public void MatchValues_AfterADialogRun_FindsTheBuiltInOrCustomPresetItAmountsTo()
        {
            // the dialog wrote its encoder/after-render choices to the standing settings already
            var settings = new SettingsVideoEditor { RenderContainer = VideoContainer.Mkv, ShowInFolderAfterRender = true };
            var mine = new RenderUserPreset { Id = "m", Name = "Mine", Crf = 27, MaxHeight = 0, MaxFps = 0, Container = VideoContainer.Mkv, ShowInFolder = true };
            settings.RenderUserPresets = new() { mine };
            var kind = new RenderPresetKind(settings);

            var share = new RenderRequest { Crf = 23, MaxHeight = 1080, MaxFps = 60, Container = VideoContainer.Mkv, ShowInFolder = true };
            Assert.Equal(RenderPresets.ShareKey, kind.IdOf(CustomPresets.MatchValues(kind, RenderPresets.ToUserPreset(share))));

            var custom = share with { Crf = 27, MaxHeight = 0, MaxFps = 0 };
            Assert.Equal("m", kind.IdOf(CustomPresets.MatchValues(kind, RenderPresets.ToUserPreset(custom))));

            // "Delete session" ticked: no built-in deletes anything, so it matches none
            Assert.Null(CustomPresets.MatchValues(kind, RenderPresets.ToUserPreset(share with { DeleteSession = true })));
        }

        [Fact]
        public void RequestFor_RendersABuiltInWithTheStandingChoices_AndAUserPresetAsSaved()
        {
            var settings = new SettingsVideoEditor { HardwareEncodeRender = true, CopyToClipboardAfterRender = true };
            var mine = User("m", "Mine", crf: 30);
            mine.DeleteSession = true;
            settings.RenderUserPresets = new() { mine };
            var kind = new RenderPresetKind(settings);

            Assert.Equal(RenderPresets.Create(RenderPreset.SmallFile, settings),
                kind.RequestFor(CustomPresets.Find(kind, RenderPresets.SmallFileKey)));
            Assert.Equal(RenderPresets.Create(mine), kind.RequestFor(mine));
            Assert.True(kind.RequestFor(mine).DeleteSession);
            Assert.Null(kind.RequestFor(mine).OutputPath);
        }

        [Fact]
        public void LastUsedRequest_OpensTheDialogOnTheLastRun()
        {
            var settings = new SettingsVideoEditor
            {
                CustomRenderCrf = 33, CustomRenderMaxHeight = 540, CustomRenderMaxFps = 25,
                RenderUserPresets = new() { User("m", "Mine", crf: 30) },
            };
            var kind = new RenderPresetKind(settings);

            // never rendered: Share
            Assert.Equal(RenderPresets.Create(RenderPreset.Share, settings), kind.LastUsedRequest());

            kind.LastUsedKey = RenderPresets.BestQualityKey;
            Assert.Equal(RenderPresets.Create(RenderPreset.BestQuality, settings), kind.LastUsedRequest());

            kind.LastUsedKey = "m";
            Assert.Equal(30, kind.LastUsedRequest().Crf);

            // the last run came from the dialog: its remembered values
            kind.LastUsedKey = CustomPresets.MoreKey;
            Assert.Equal((33, 540, 25), (kind.LastUsedRequest().Crf, kind.LastUsedRequest().MaxHeight, kind.LastUsedRequest().MaxFps));

            // a deleted last-used preset falls back to Share
            kind.LastUsedKey = "m";
            CustomPresets.Delete(kind, "m");
            Assert.Equal(RenderPresets.Create(RenderPreset.Share, settings), kind.LastUsedRequest());
        }

        [Fact]
        public void RecordDialogRender_WritesTheStandingChoices_AndChecksWhatTheRunAmountsTo()
        {
            var settings = new SettingsVideoEditor();
            var kind = new RenderPresetKind(settings);

            // Share's caps in MKV with "Show in folder": the standing choices follow the dialog,
            // so Share (which renders with them) is what the run amounts to
            var share = new RenderRequest { Crf = 23, MaxHeight = 1080, MaxFps = 60, Container = VideoContainer.Mkv, ShowInFolder = true, OutputPath = @"C:\v.mkv" };
            Assert.Equal(RenderPresets.ShareKey, kind.IdOf(kind.RecordDialogRender(share)));
            Assert.Equal(RenderPreset.Share, settings.LastRenderPreset);
            Assert.Equal(VideoContainer.Mkv, settings.RenderContainer);
            Assert.True(settings.ShowInFolderAfterRender);
            Assert.Equal((23, 1080, 60), (settings.CustomRenderCrf, settings.CustomRenderMaxHeight, settings.CustomRenderMaxFps));

            // values of no preset: "More options…", with the values remembered for the next dialog
            Assert.Null(kind.RecordDialogRender(share with { Crf = 31 }));
            Assert.Equal(RenderPreset.Custom, settings.LastRenderPreset);
            Assert.Equal(31, settings.CustomRenderCrf);

            // a named run is saved as a custom preset and becomes the last used
            var saved = kind.RecordDialogRender(share with { Crf = 31, SaveAsPresetName = " Mine " });
            Assert.Equal("Mine", saved.Name);
            Assert.Same(saved, Assert.Single(settings.RenderUserPresets));
            Assert.Equal((RenderPreset.User, saved.Id), (settings.LastRenderPreset, settings.LastUserRenderPresetId));

            // the same name again replaces it in place (the dialog confirmed), keeping its key
            var replaced = kind.RecordDialogRender(share with { Crf = 20, SaveAsPresetName = "mine" });
            Assert.Equal(saved.Id, replaced.Id);
            Assert.Equal(20, Assert.Single(settings.RenderUserPresets).Crf);

            // and a later unnamed run with those values checks that custom preset
            Assert.Equal(saved.Id, kind.IdOf(kind.RecordDialogRender(share with { Crf = 20 })));
            Assert.Equal(RenderPreset.User, settings.LastRenderPreset);
        }

        [Fact]
        public void ToUserPreset_CopiesTheRequestsFields()
        {
            var request = new RenderRequest
            {
                Crf = 20, MaxHeight = 480, MaxFps = 24, HardwareEncoder = true, Container = VideoContainer.Mkv,
                CopyToClipboard = true, ShowInFolder = true, DeleteSession = true, SaveAsPresetName = "Mine",
                OutputPath = @"C:\x.mkv",
            };

            var preset = RenderPresets.ToUserPreset(request);

            Assert.Equal((20, 480, 24), (preset.Crf, preset.MaxHeight, preset.MaxFps));
            Assert.True(preset.HardwareEncoder && preset.CopyToClipboard && preset.ShowInFolder && preset.DeleteSession);
            Assert.Equal(VideoContainer.Mkv, preset.Container);
            Assert.Equal("Mine", preset.Name);
            Assert.NotEqual(default, preset.CreatedUtc);
            // and rendering the preset asks for the same render, wherever the dialog put the file
            Assert.Equal(request with { OutputPath = null, SaveAsPresetName = null }, RenderPresets.Create(preset));
        }

        [Fact]
        public void Upsert_ReplacesByName_AndStampsANewPreset()
        {
            var settings = new SettingsVideoEditor { RenderUserPresets = new() { User("a", "Mine", crf: 30) } };
            var kind = new RenderPresetKind(settings);
            var before = settings.RenderUserPresets[0].CreatedUtc;

            kind.SetCustom(CustomPresets.Upsert(kind, RenderPresets.ToUserPreset(new RenderRequest { Crf = 18 }), " mine ", out var saved));

            var only = Assert.Single(settings.RenderUserPresets);
            Assert.Equal(("a", "mine", 18), (only.Id, only.Name, only.Crf));
            Assert.Equal(saved.Id, only.Id);
            Assert.True(only.CreatedUtc > before);

            // a rename keeps the creation time
            var renamed = kind.WithIdentity(only, only.Id, "Renamed");
            Assert.Equal(only.CreatedUtc, renamed.CreatedUtc);
            Assert.Equal("mine", only.Name); // never mutated
        }

        [Fact]
        public void Duplicate_OfABuiltIn_IsAnEditableCopyWithTheStandingChoices()
        {
            var settings = new SettingsVideoEditor { HardwareEncodeRender = true };
            var kind = new RenderPresetKind(settings);

            kind.SetCustom(CustomPresets.Duplicate(kind, RenderPresets.BestQualityKey, out var copy));

            Assert.Equal("Best quality copy", copy.Name);
            Assert.False(CustomPresets.IsBuiltIn(kind, copy.Id));
            Assert.True(Guid.TryParse(copy.Id, out _));
            Assert.Equal((18, 0, 0, true), (copy.Crf, copy.MaxHeight, copy.MaxFps, copy.HardwareEncoder));
            Assert.Same(copy, Assert.Single(settings.RenderUserPresets));
        }

        [Fact]
        public void SettingsListOperations_AddRenameClear()
        {
            var settings = new SettingsVideoEditor { RenderUserPresets = new() { User("a", "New preset") } };
            var kind = new RenderPresetKind(settings);

            // Add: Share's caps in MP4, under a fresh id and a free name
            kind.SetCustom(CustomPresets.AddNew(kind, out var added));
            Assert.Equal("New preset 2", added.Name);
            Assert.Equal((23, 1080, 60, VideoContainer.Mp4), (added.Crf, added.MaxHeight, added.MaxFps, added.Container));
            Assert.True(Guid.TryParse(added.Id, out _));

            // Rename onto a built-in's name: a free copy name, same id and creation time
            var created = added.CreatedUtc;
            kind.SetCustom(CustomPresets.Rename(kind, added.Id, "share", out var applied));
            Assert.Equal("share copy", applied);
            var renamed = settings.RenderUserPresets[1];
            Assert.Equal((added.Id, "share copy", created), (renamed.Id, renamed.Name, renamed.CreatedUtc));
            Assert.Equal("New preset 2", added.Name); // never mutated

            // Clear (the group Reset): the last render falls back to Share when it was one of them
            kind.LastUsedKey = added.Id;
            CustomPresets.Clear(kind);
            Assert.Empty(settings.RenderUserPresets);
            Assert.Equal(RenderPreset.Share, settings.LastRenderPreset);
            Assert.Null(settings.LastUserRenderPresetId);
        }

        [Fact]
        public void Summaries_SayWhatAPresetDoes()
        {
            var preset = new RenderUserPreset
            {
                Crf = 23, MaxHeight = 1080, MaxFps = 60, Container = VideoContainer.Mp4,
                HardwareEncoder = true, CopyToClipboard = true, ShowInFolder = true, DeleteSession = true,
            };
            Assert.Equal("CRF 23 · max 1080p · max 60 fps · MP4 · GPU · copies · shows in folder · deletes session", RenderPresets.Summarize(preset));
            Assert.Equal("CRF 18 · MKV", RenderPresets.Summarize(new RenderUserPreset { Crf = 18, Container = VideoContainer.Mkv }));
            // the Render menu's caption: the cap is left out, the actual rate is appended there
            Assert.Equal("CRF 23 · max 1080p · MP4 · GPU · copies · shows in folder · deletes session",
                RenderPresets.Summarize(preset, includeFpsCap: false));
            Assert.Equal("CRF 18 · MKV", new RenderPresetKind(new SettingsVideoEditor()).Summarize(new RenderUserPreset { Crf = 18, Container = VideoContainer.Mkv }));

            Assert.Equal("Plays everywhere, sensible size · max 1080p", RenderPresets.TaglineOf(RenderPreset.Share));
            Assert.Equal("Best quality", RenderPresets.TitleOf(RenderPreset.BestQuality));
        }

        // ---- value <-> choice mappings ------------------------------------------------------

        [Theory]
        [InlineData(29, RenderQualitySegment.Low)]
        [InlineData(23, RenderQualitySegment.Medium)]
        [InlineData(18, RenderQualitySegment.High)]
        [InlineData(20, RenderQualitySegment.Custom)]
        [InlineData(99, RenderQualitySegment.Custom)]
        public void QualitySegmentOf_MapsTheThreeCrfs(int crf, RenderQualitySegment expected)
        {
            Assert.Equal(expected, RenderPresets.QualitySegmentOf(crf));
            if (expected != RenderQualitySegment.Custom)
                Assert.Equal(crf, RenderPresets.CrfOfSegment(expected));
        }

        [Fact]
        public void CrfOfSegment_HasNoneForCustom() => Assert.Null(RenderPresets.CrfOfSegment(RenderQualitySegment.Custom));

        [Theory]
        [InlineData(0, null, RenderSizeChoice.Actual)]
        [InlineData(1080, null, RenderSizeChoice.P1080)]
        [InlineData(720, null, RenderSizeChoice.P720)]
        [InlineData(480, null, RenderSizeChoice.P480)]
        [InlineData(1440, null, RenderSizeChoice.Custom)]
        [InlineData(1080, 2160, RenderSizeChoice.P1080)]
        [InlineData(1080, 1080, RenderSizeChoice.Actual)] // cannot shrink a 1080p canvas
        [InlineData(720, 720, RenderSizeChoice.Actual)]
        [InlineData(900, 720, RenderSizeChoice.Custom)]  // a custom height stays custom
        public void SizeChoiceOf_MapsHeights(int maxHeight, int? projectHeight, RenderSizeChoice expected)
        {
            Assert.Equal(expected, RenderPresets.SizeChoiceOf(maxHeight, projectHeight));
        }

        [Fact]
        public void HeightOfSizeChoice_IsTheInverse()
        {
            foreach (var height in new[] { 0, 1080, 720, 480 })
                Assert.Equal(height, RenderPresets.HeightOfSizeChoice(RenderPresets.SizeChoiceOf(height)));
            Assert.Equal(1440, RenderPresets.HeightOfSizeChoice(RenderSizeChoice.Custom, 1440));
            Assert.Equal(0, RenderPresets.HeightOfSizeChoice(RenderSizeChoice.Custom, -5));
        }

        [Fact]
        public void FpsChoiceOf_UsesTheRecordingPresets()
        {
            var rates = new[] { 15, 30, 60 };

            Assert.Equal(new RenderFpsSelection(RenderFpsChoice.Actual, -1), RenderPresets.FpsChoiceOf(0, rates));
            Assert.Equal(new RenderFpsSelection(RenderFpsChoice.Preset, 2), RenderPresets.FpsChoiceOf(60, rates));
            Assert.Equal(new RenderFpsSelection(RenderFpsChoice.Preset, 1), RenderPresets.FpsChoiceOf(30, rates));
            Assert.Equal(new RenderFpsSelection(RenderFpsChoice.Custom, -1), RenderPresets.FpsChoiceOf(24, rates));
            // an emptied preset box is no cell
            Assert.Equal(new RenderFpsSelection(RenderFpsChoice.Custom, -1), RenderPresets.FpsChoiceOf(60, new[] { 30, 0 }));
            // a cap that cannot lower the project renders as Actual
            Assert.Equal(new RenderFpsSelection(RenderFpsChoice.Actual, -1), RenderPresets.FpsChoiceOf(60, rates, fps => fps < 30));
            Assert.Equal(new RenderFpsSelection(RenderFpsChoice.Preset, 0), RenderPresets.FpsChoiceOf(15, rates, fps => fps < 30));
        }

        [Fact]
        public void FpsOfChoice_IsTheInverse()
        {
            var rates = new[] { 15, 30, 60 };
            foreach (var fps in new[] { 0, 15, 30, 60 })
                Assert.Equal(fps, RenderPresets.FpsOfChoice(RenderPresets.FpsChoiceOf(fps, rates), rates));
            Assert.Equal(24, RenderPresets.FpsOfChoice(new RenderFpsSelection(RenderFpsChoice.Custom, -1), rates, 24));
            Assert.Equal(0, RenderPresets.FpsOfChoice(new RenderFpsSelection(RenderFpsChoice.Preset, 7), rates));
        }

        // ---- the image session's ad-hoc save options ----------------------------------------

        [Fact]
        public void SessionSaveOptions_SurviveTheSessionFile()
        {
            var dir = Path.Combine(Path.GetTempPath(), "PriscSessionTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "session.json");
            var options = new ImageSavePreset
            {
                Id = Guid.Empty,
                Name = "",
                Format = ImageSaveFormat.Jpeg,
                Quality = 64,
                ScalePercent = 50,
                MaxFileSizeKB = 700,
                JpegBackground = Color.FromArgb(0xFF, 0x12, 0x34, 0x56),
            };

            try
            {
                using (var session = new SessionInfo(file))
                {
                    session.SavePresetId = Guid.Empty;
                    session.SaveOptions = options;
                }

                var json = File.ReadAllText(file);
                Assert.Contains("#FF123456", json);
                Assert.Contains("\"Jpeg\"", json);

                using (var session = new SessionInfo(file))
                {
                    Assert.Equal(options, session.SaveOptions);
                    Assert.Equal(Guid.Empty, session.SavePresetId);

                    session.SaveOptions = null;
                }

                using (var session = new SessionInfo(file))
                    Assert.Null(session.SaveOptions);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }
}
