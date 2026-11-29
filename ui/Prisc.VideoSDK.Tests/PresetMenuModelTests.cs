using System;
using System.Collections.Generic;
using System.Linq;
using Prisc.Config;
using Prisc.Config.Presets;
using Prisc.UI.Controls.Presets;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    /// <summary>
    /// The shared preset menu's model (<see cref="PresetMenuSource{T}"/>) over a real preset kind,
    /// and its keyboard focus arithmetic (<see cref="PresetMenuNavigation"/>). Framework-free: the
    /// menu control itself only draws what these return.
    /// </summary>
    public class PresetMenuSourceTests
    {
        private static ImageSavePreset Custom(string name, int quality = 50) =>
            new() { Name = name, Format = ImageSaveFormat.Jpeg, Quality = quality };

        private sealed class Calls
        {
            public readonly List<ImageSavePreset> Picked = new();
            public int More;
            public int Changed;
        }

        private static (SettingsEditor Editor, ImagePresetKind Kind, Calls Calls, PresetMenuSource<ImageSavePreset> Source) Create(
            Func<string> checkedKey = null, bool recordPick = true, params ImageSavePreset[] custom)
        {
            var editor = new SettingsEditor { CustomImageSavePresets = custom.ToList() };
            var kind = new ImagePresetKind(editor);
            var calls = new Calls();
            var source = new PresetMenuSource<ImageSavePreset>(kind, p => "caption " + kind.NameOf(p), checkedKey,
                calls.Picked.Add, () => calls.More++, () => calls.Changed++, recordPick);
            return (editor, kind, calls, source);
        }

        [Fact]
        public void Items_BuiltInsFirst_ThenCustom_WithCaptionsAndUntitled()
        {
            var mine = Custom("");
            var (_, kind, _, source) = Create(custom: mine);

            var items = source.GetItems();

            Assert.Equal(5, items.Count);
            Assert.Equal(ImageSavePreset.BuiltIns.Select(p => p.Name), items.Take(4).Select(i => i.Title));
            Assert.All(items.Take(4), i => Assert.True(i.IsBuiltIn));
            Assert.Equal(new PresetMenuItem(kind.IdOf(mine), CustomPresets.UntitledName, "caption ", false), items[4]);
            Assert.Equal("caption Maximum quality", items[0].Caption);
        }

        [Fact]
        public void Check_FollowsTheKey_MoreKey_AndADeletedKeyChecksNothing()
        {
            var key = ImagePresetKind.KeyOf(ImageSavePreset.BalancedId);
            var (_, _, _, source) = Create(() => key);
            Assert.Equal(key, source.CheckedId);
            Assert.False(source.CheckMore);

            key = CustomPresets.MoreKey;
            Assert.Null(source.CheckedId);
            Assert.True(source.CheckMore);

            key = ImagePresetKind.KeyOf(Guid.NewGuid()); // a preset deleted meanwhile
            Assert.Null(source.CheckedId);
            Assert.False(source.CheckMore);

            key = null;
            Assert.Null(source.CheckedId);
            Assert.False(source.CheckMore);
        }

        [Fact]
        public void Check_DefaultsToTheKindsLastUsedKey()
        {
            var (editor, _, _, source) = Create();
            editor.LastSavePresetId = ImageSavePreset.SpaceSaverId;
            Assert.Equal(ImagePresetKind.KeyOf(ImageSavePreset.SpaceSaverId), source.CheckedId);

            editor.LastSavePresetId = Guid.Empty;
            Assert.True(source.CheckMore);
        }

        [Fact]
        public void CheckMore_IsNeverSet_WithoutAMoreRow()
        {
            var editor = new SettingsEditor { LastSavePresetId = Guid.Empty };
            var source = new PresetMenuSource<ImageSavePreset>(new ImagePresetKind(editor), null, null, null, null, null) { ShowMore = false };

            Assert.False(((IPresetMenuSource)source).ShowMore);
            Assert.False(source.CheckMore);
        }

        [Fact]
        public void Pick_RecordsTheLastUsedKey_AndRuns()
        {
            var (editor, kind, calls, source) = Create();

            source.Pick(ImagePresetKind.KeyOf(ImageSavePreset.BalancedId));

            Assert.Equal(ImageSavePreset.BalancedId, editor.LastSavePresetId);
            Assert.Equal(1, calls.Changed);
            Assert.Same(ImageSavePreset.BuiltIns[2], Assert.Single(calls.Picked));
            Assert.Equal(ImagePresetKind.KeyOf(ImageSavePreset.BalancedId), kind.LastUsedKey);
        }

        [Fact]
        public void Pick_WithoutRecording_LeavesTheLastUsedKey()
        {
            var (editor, _, calls, source) = Create(recordPick: false);
            editor.LastSavePresetId = ImageSavePreset.SpaceSaverId;

            source.Pick(ImagePresetKind.KeyOf(ImageSavePreset.BalancedId));

            Assert.Equal(ImageSavePreset.SpaceSaverId, editor.LastSavePresetId);
            Assert.Equal(0, calls.Changed);
            Assert.Single(calls.Picked);
        }

        [Fact]
        public void Pick_OfAKeyNoPresetHas_DoesNothing()
        {
            var (editor, _, calls, source) = Create();
            editor.LastSavePresetId = ImageSavePreset.SpaceSaverId;

            source.Pick(ImagePresetKind.KeyOf(Guid.NewGuid()));

            Assert.Empty(calls.Picked);
            Assert.Equal(0, calls.Changed);
            Assert.Equal(ImageSavePreset.SpaceSaverId, editor.LastSavePresetId);
        }

        [Fact]
        public void More_RunsTheDialogAction()
        {
            var (_, _, calls, source) = Create();
            source.More();
            Assert.Equal(1, calls.More);
        }

        [Fact]
        public void Delete_GoesThroughTheSharedRemoval_AndSaves()
        {
            var mine = Custom("Mine");
            var other = Custom("Other", 60);
            var (editor, kind, calls, source) = Create(custom: new[] { mine, other });
            editor.DefaultCopyPresetId = mine.Id;
            editor.LastSavePresetId = mine.Id;

            source.Delete(kind.IdOf(mine));

            Assert.Equal(new[] { other }, editor.CustomImageSavePresets);
            Assert.Equal(ImageSavePreset.MaximumQualityId, editor.DefaultCopyPresetId);
            Assert.Equal(ImageSavePreset.MaximumQualityId, editor.LastSavePresetId);
            Assert.Equal(1, calls.Changed);
            Assert.Equal(5, source.GetItems().Count);
        }

        [Fact]
        public void Delete_OfABuiltIn_ChangesNothing()
        {
            var (editor, _, _, source) = Create();
            source.Delete(ImagePresetKind.KeyOf(ImageSavePreset.MaximumQualityId));
            Assert.Empty(editor.CustomImageSavePresets);
            Assert.Equal(4, source.GetItems().Count);
        }
    }

    public class PresetMenuNavigationTests
    {
        [Theory]
        [InlineData(-1, 1, 5, 0)] // from no row, Down lands on the first
        [InlineData(-1, -1, 5, 4)] // and Up on the last
        [InlineData(0, 1, 5, 1)]
        [InlineData(4, 1, 5, 0)] // wraps at the end
        [InlineData(0, -1, 5, 4)] // and at the start
        [InlineData(9, 1, 5, 0)] // a stale index counts as none
        [InlineData(2, 1, 0, -1)] // nothing to focus
        public void Move_Wraps(int current, int delta, int count, int expected) =>
            Assert.Equal(expected, PresetMenuNavigation.Move(current, delta, count));

        [Fact]
        public void InitialFocus_IsTheCheckedRow_ElseTheFirst()
        {
            var ids = new[] { "a", "b", "c", CustomPresets.MoreKey };

            Assert.Equal(1, PresetMenuNavigation.InitialFocus(ids, "B", checkMore: false));
            Assert.Equal(3, PresetMenuNavigation.InitialFocus(ids, "b", checkMore: true));
            Assert.Equal(0, PresetMenuNavigation.InitialFocus(ids, null, checkMore: false));
            Assert.Equal(0, PresetMenuNavigation.InitialFocus(ids, "gone", checkMore: false));
            Assert.Equal(-1, PresetMenuNavigation.InitialFocus(Array.Empty<string>(), "a", checkMore: false));
        }

        [Theory]
        [InlineData(4, 0, 2, 4)] // the next custom row takes the deleted one's place
        [InlineData(4, 1, 2, 5)]
        [InlineData(4, 2, 2, 5)] // the last one deleted: the one before it
        [InlineData(4, 0, 0, 0)] // none left: the first row
        public void FocusAfterDelete_StaysAmongTheCustomRows(int builtIns, int deleted, int after, int expected) =>
            Assert.Equal(expected, PresetMenuNavigation.FocusAfterDelete(builtIns, deleted, after));
    }
}
