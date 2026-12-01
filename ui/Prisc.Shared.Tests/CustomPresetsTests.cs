using System;
using System.Collections.Generic;
using System.Linq;
using Prisc.Config;
using Prisc.Config.Presets;
using Xunit;

namespace Prisc.Shared.Tests
{
    /// <summary>The shared preset rules (<see cref="CustomPresets"/>) over a minimal fake kind, and
    /// the image editor's kind over a real <see cref="SettingsEditor"/>.</summary>
    public class CustomPresetsTests
    {
        public sealed record FakePreset(string Id, string Name, int Value);

        /// <summary>Two built-ins ("b1" Alpha/1, "b2" Beta/2) and a mutable custom list.</summary>
        public sealed class FakeKind : IPresetKind<FakePreset>
        {
            private int _next;

            public List<FakePreset> CustomList = new();
            public List<string> Removed = new();
            public int SetCustomCalls;

            public IReadOnlyList<FakePreset> BuiltIns { get; } = new[] { new FakePreset("b1", "Alpha", 1), new FakePreset("b2", "Beta", 2) };
            public IReadOnlyList<FakePreset> Custom => CustomList.Where(p => p != null).ToList();

            public void SetCustom(List<FakePreset> presets)
            {
                SetCustomCalls++;
                CustomList = presets;
            }

            public string IdOf(FakePreset preset) => preset.Id;
            public string NameOf(FakePreset preset) => preset.Name ?? "";
            public string NewId() => "n" + (++_next);
            public FakePreset WithIdentity(FakePreset preset, string id, string name) => preset with { Id = id, Name = name };
            public FakePreset CreateNew() => new("", "New", 0);
            public string Summarize(FakePreset preset) => "value " + preset.Value;
            public bool ValuesEqual(FakePreset a, FakePreset b) => a.Value == b.Value;
            public string LastUsedKey { get; set; }
            public void OnRemoved(string id) => Removed.Add(id);
        }

        private static FakeKind KindWith(params FakePreset[] custom) => new() { CustomList = custom.ToList() };

        [Fact]
        public void All_ListsBuiltInsThenCustom_SkippingKeyCollisions()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("b1", "Impostor", 9), new FakePreset("c1", "Twin", 4));

            Assert.Equal(new[] { "b1", "b2", "c1" }, CustomPresets.All(kind).Select(p => p.Id));
            Assert.Equal("Mine", CustomPresets.All(kind)[2].Name);
        }

        [Fact]
        public void Find_PrefersBuiltIns_AndReturnsNullForUnknownOrMore()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("b1", "Impostor", 9));

            Assert.Equal("Alpha", CustomPresets.Find(kind, "b1").Name);
            Assert.Equal("Mine", CustomPresets.Find(kind, "c1").Name);
            Assert.Null(CustomPresets.Find(kind, "gone"));
            Assert.Null(CustomPresets.Find(kind, CustomPresets.MoreKey));
            Assert.Null(CustomPresets.Find(kind, null));

            Assert.True(CustomPresets.IsBuiltIn(kind, "b2"));
            Assert.False(CustomPresets.IsBuiltIn(kind, "c1"));
            Assert.False(CustomPresets.IsBuiltIn(kind, null));
        }

        [Fact]
        public void Upsert_AppendsANewPreset_Trimmed()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3));

            var list = CustomPresets.Upsert(kind, new FakePreset("ignored", "x", 7), "  Fresh  ", out var saved);

            Assert.Equal(new[] { "c1", "n1" }, list.Select(p => p.Id));
            Assert.Equal(new FakePreset("n1", "Fresh", 7), saved);
            Assert.Same(saved, list[1]);
            // returns a new list; writing it is the caller's
            Assert.Single(kind.CustomList);
            Assert.Equal(0, kind.SetCustomCalls);
        }

        [Fact]
        public void Upsert_ReplacesACustomPresetOfTheSameName_InPlace_KeepingItsId()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("c2", "Other", 4));

            var list = CustomPresets.Upsert(kind, new FakePreset("ignored", "x", 8), "mine", out var saved);

            Assert.Equal(new[] { "c1", "c2" }, list.Select(p => p.Id));
            Assert.Equal(new FakePreset("c1", "mine", 8), list[0]);
            Assert.Same(saved, list[0]);
        }

        [Fact]
        public void CheckName_FindsBuiltInAndCustomClashes()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("c2", "", 4));

            Assert.Equal(CustomPresets.NameClash.BuiltIn, CustomPresets.CheckName(kind, " alpha ", null, out var clash));
            Assert.Equal("b1", clash.Id);

            Assert.Equal(CustomPresets.NameClash.Custom, CustomPresets.CheckName(kind, "MINE", null, out clash));
            Assert.Equal("c1", clash.Id);

            // renaming a preset to its own name is no clash
            Assert.Equal(CustomPresets.NameClash.None, CustomPresets.CheckName(kind, "Mine", "c1", out clash));
            Assert.Null(clash);

            // a built-in clash is one even for the preset being renamed
            Assert.Equal(CustomPresets.NameClash.BuiltIn, CustomPresets.CheckName(kind, "Beta", "c1", out _));

            Assert.Equal(CustomPresets.NameClash.None, CustomPresets.CheckName(kind, "Gamma", null, out _));
            // empty names clash with nothing, not even each other
            Assert.Equal(CustomPresets.NameClash.None, CustomPresets.CheckName(kind, "  ", null, out _));
        }

        [Fact]
        public void Delete_RemovesTheCustomPreset_AndCallsOnRemovedOnce()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("c2", "Other", 4));

            CustomPresets.Delete(kind, "c1");

            Assert.Equal(new[] { "c2" }, kind.CustomList.Select(p => p.Id));
            Assert.Equal(new[] { "c1" }, kind.Removed);
            Assert.Equal(1, kind.SetCustomCalls);
        }

        [Fact]
        public void Delete_IgnoresBuiltInsAndUnknownKeys()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3));

            CustomPresets.Delete(kind, "b1");
            CustomPresets.Delete(kind, "gone");
            CustomPresets.Delete(kind, null);

            Assert.Single(kind.CustomList);
            Assert.Empty(kind.Removed);
            Assert.Equal(0, kind.SetCustomCalls);
        }

        [Fact]
        public void MatchValues_FindsBuiltInsFirst_ThenCustom_IgnoringIdentity()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("c2", "Two again", 2));

            Assert.Equal("b2", CustomPresets.MatchValues(kind, new FakePreset("", "whatever", 2)).Id);
            Assert.Equal("c1", CustomPresets.MatchValues(kind, new FakePreset("zz", "", 3)).Id);
            Assert.Null(CustomPresets.MatchValues(kind, new FakePreset("", "", 42)));
            Assert.Null(CustomPresets.MatchValues<FakePreset>(kind, null));
        }

        [Fact]
        public void Duplicate_InsertsAfterACustomSource_AndAppendsABuiltIn()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("c2", "Other", 4));

            var list = CustomPresets.Duplicate(kind, "c1", out var copy);
            Assert.Equal(new[] { "c1", "n1", "c2" }, list.Select(p => p.Id));
            Assert.Equal(new FakePreset("n1", "Mine copy", 3), copy);

            kind.SetCustom(list);
            list = CustomPresets.Duplicate(kind, "b1", out copy);
            Assert.Equal(new[] { "c1", "n1", "c2", "n2" }, list.Select(p => p.Id));
            Assert.Equal(new FakePreset("n2", "Alpha copy", 1), copy);

            var unchanged = CustomPresets.Duplicate(kind, "gone", out copy);
            Assert.Null(copy);
            Assert.Equal(kind.CustomList, unchanged);
        }

        [Fact]
        public void CopyName_PicksTheFirstFreeName()
        {
            Assert.Equal("X copy", CustomPresets.CopyName(new[] { "X" }, "X"));
            Assert.Equal("X copy 2", CustomPresets.CopyName(new[] { "X", "x COPY" }, "X"));
            Assert.Equal("X copy 3", CustomPresets.CopyName(new[] { "X", "X copy", " X copy 2 " }, " X "));
            Assert.Equal("Untitled copy", CustomPresets.CopyName(new[] { "" }, ""));
            Assert.Equal("A copy", CustomPresets.CopyName(null, "A"));
        }

        [Fact]
        public void Move_ShiftsWithinTheCustomList_Clamped()
        {
            var kind = KindWith(new FakePreset("c1", "A", 1), new FakePreset("c2", "B", 2), new FakePreset("c3", "C", 3));

            Assert.Equal(new[] { "c2", "c1", "c3" }, CustomPresets.Move(kind, "c2", -1).Select(p => p.Id));
            Assert.Equal(new[] { "c2", "c3", "c1" }, CustomPresets.Move(kind, "c1", 5).Select(p => p.Id));
            Assert.Equal(new[] { "c1", "c2", "c3" }, CustomPresets.Move(kind, "b1", 1).Select(p => p.Id));
        }

        [Fact]
        public void Names_CleanAndDisplay()
        {
            Assert.Null(CustomPresets.CleanName("   "));
            Assert.Null(CustomPresets.CleanName(null));
            Assert.Equal("A b", CustomPresets.CleanName("  A b "));

            Assert.Equal("Untitled", CustomPresets.DisplayName(""));
            Assert.Equal("Untitled", CustomPresets.DisplayName(null));
            Assert.Equal("Mine", CustomPresets.DisplayName(" Mine "));
        }

        [Fact]
        public void NumberedName_KeepsAFreeName_ElseNumbersIt()
        {
            Assert.Equal("New", CustomPresets.NumberedName(new[] { "Alpha" }, " New "));
            Assert.Equal("New 2", CustomPresets.NumberedName(new[] { "new" }, "New"));
            Assert.Equal("New 3", CustomPresets.NumberedName(new[] { "New", "NEW 2" }, "New"));
            Assert.Equal("Untitled", CustomPresets.NumberedName(null, ""));
        }

        // ---- the settings list's operations ----------------------------------------------------

        [Fact]
        public void AddNew_AppendsCreateNew_UnderANewKeyAndAFreeName()
        {
            var kind = KindWith(new FakePreset("c1", "New", 3));

            var list = CustomPresets.AddNew(kind, out var added);

            Assert.Equal(new FakePreset("n1", "New 2", 0), added);
            Assert.Equal(new[] { "c1", "n1" }, list.Select(p => p.Id));
            Assert.Same(added, list[1]);
            Assert.Equal(0, kind.SetCustomCalls);
        }

        [Fact]
        public void Rename_AppliesAFreeName_Trimmed()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("c2", "Other", 4));

            var list = CustomPresets.Rename(kind, "c2", "  Fresh ", out var applied);

            Assert.Equal("Fresh", applied);
            Assert.Equal(new[] { new FakePreset("c1", "Mine", 3), new FakePreset("c2", "Fresh", 4) }, list);
            Assert.Equal(0, kind.SetCustomCalls);
        }

        [Fact]
        public void Rename_ToATakenName_BecomesAFreeCopyName()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("c2", "Other", 4), new FakePreset("c3", "Mine copy", 5));

            // a custom preset's name...
            CustomPresets.Rename(kind, "c2", "mine", out var applied);
            Assert.Equal("mine copy 2", applied);

            // ...and a built-in's
            var list = CustomPresets.Rename(kind, "c2", "Alpha", out applied);
            Assert.Equal("Alpha copy", applied);
            Assert.Equal("Alpha copy", list[1].Name);

            // its own name (in any case) is no clash
            CustomPresets.Rename(kind, "c1", "MINE", out applied);
            Assert.Equal("MINE", applied);
        }

        [Fact]
        public void Rename_AllowsAnEmptyName_AndIgnoresUnknownKeys()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("c2", "", 4));

            var list = CustomPresets.Rename(kind, "c1", "   ", out var applied);
            Assert.Equal("", applied);
            Assert.Equal("", list[0].Name);

            list = CustomPresets.Rename(kind, "b1", "Gamma", out applied);
            Assert.Null(applied);
            Assert.Equal(kind.CustomList, list);
        }

        [Fact]
        public void Clear_EmptiesTheList_AndCallsOnRemovedForEach()
        {
            var kind = KindWith(new FakePreset("c1", "Mine", 3), new FakePreset("c2", "Other", 4));

            CustomPresets.Clear(kind);

            Assert.Empty(kind.CustomList);
            Assert.Equal(1, kind.SetCustomCalls);
            Assert.Equal(new[] { "c1", "c2" }, kind.Removed);
        }

        [Fact]
        public void ImageKind_Clear_ResetsCopyAndLastSaveIds()
        {
            var editor = new SettingsEditor();
            var mine = new ImageSavePreset { Name = "Mine", Format = ImageSaveFormat.WebP };
            editor.CustomImageSavePresets = new List<ImageSavePreset> { mine };
            editor.DefaultCopyPresetId = mine.Id;
            editor.LastSavePresetId = mine.Id;

            CustomPresets.Clear(new ImagePresetKind(editor));

            Assert.Empty(editor.CustomImageSavePresets);
            Assert.Equal(ImageSavePreset.MaximumQualityId, editor.DefaultCopyPresetId);
            Assert.Equal(ImageSavePreset.MaximumQualityId, editor.LastSavePresetId);
        }

        // ---- the image editor's kind -----------------------------------------------------------

        [Fact]
        public void ImageKind_KeysAreGuidsInNFormat()
        {
            var id = Guid.NewGuid();
            Assert.Equal(id.ToString("N"), ImagePresetKind.KeyOf(id));
            Assert.Equal(id, ImagePresetKind.IdOfKey(ImagePresetKind.KeyOf(id)));
            Assert.Equal(Guid.Empty, ImagePresetKind.IdOfKey(CustomPresets.MoreKey));
            Assert.Equal(Guid.Empty, ImagePresetKind.IdOfKey(null));

            var kind = new ImagePresetKind(new SettingsEditor());
            Assert.Equal(ImagePresetKind.KeyOf(ImageSavePreset.BalancedId), kind.IdOf(ImageSavePreset.BuiltIns[2]));
            Assert.True(CustomPresets.IsBuiltIn(kind, ImagePresetKind.KeyOf(ImageSavePreset.SpaceSaverId)));
            Assert.NotEqual(kind.NewId(), kind.NewId());
        }

        [Fact]
        public void ImageKind_LastUsedKey_MapsEmptyToMore()
        {
            var editor = new SettingsEditor();
            var kind = new ImagePresetKind(editor);

            Assert.Equal(ImagePresetKind.KeyOf(ImageSavePreset.MaximumQualityId), kind.LastUsedKey);

            kind.LastUsedKey = CustomPresets.MoreKey;
            Assert.Equal(Guid.Empty, editor.LastSavePresetId);
            Assert.Equal(CustomPresets.MoreKey, kind.LastUsedKey);

            kind.LastUsedKey = ImagePresetKind.KeyOf(ImageSavePreset.BalancedId);
            Assert.Equal(ImageSavePreset.BalancedId, editor.LastSavePresetId);

            kind.LastUsedKey = null;
            Assert.Equal(ImageSavePreset.MaximumQualityId, editor.LastSavePresetId);
        }

        [Fact]
        public void ImageKind_Delete_ResetsCopyAndLastSaveIds()
        {
            var editor = new SettingsEditor();
            var mine = new ImageSavePreset { Name = "Mine", Format = ImageSaveFormat.WebP };
            var other = new ImageSavePreset { Name = "Other" };
            editor.CustomImageSavePresets = new List<ImageSavePreset> { mine, other };
            editor.DefaultCopyPresetId = mine.Id;
            editor.LastSavePresetId = mine.Id;
            var kind = new ImagePresetKind(editor);

            CustomPresets.Delete(kind, kind.IdOf(mine));

            Assert.Equal(new[] { other }, editor.CustomImageSavePresets);
            Assert.Equal(ImageSavePreset.MaximumQualityId, editor.DefaultCopyPresetId);
            Assert.Equal(ImageSavePreset.MaximumQualityId, editor.LastSavePresetId);

            // ids naming something else are left alone
            editor.DefaultCopyPresetId = ImageSavePreset.BalancedId;
            editor.LastSavePresetId = Guid.Empty;
            CustomPresets.Delete(kind, kind.IdOf(other));
            Assert.Equal(ImageSavePreset.BalancedId, editor.DefaultCopyPresetId);
            Assert.Equal(Guid.Empty, editor.LastSavePresetId);
        }

        [Fact]
        public void ImageKind_ValuesEqual_IgnoresIdentityAndFieldsTheFormatIgnores()
        {
            var kind = new ImagePresetKind(new SettingsEditor());
            var max = ImageSavePreset.MaximumQuality;

            Assert.True(kind.ValuesEqual(max, max with { Id = Guid.NewGuid(), Name = "x", Description = "y" }));
            // a PNG keeps every pixel whatever its leftover quality or JPEG background says
            Assert.True(kind.ValuesEqual(max, max with { Quality = 40, JpegBackground = Avalonia.Media.Colors.Black, Lossless = true }));
            Assert.False(kind.ValuesEqual(max, max with { ScalePercent = 50 }));

            var balanced = ImageSavePreset.BuiltIns[2];
            Assert.False(kind.ValuesEqual(balanced, balanced with { Quality = 81 }));
            Assert.False(kind.ValuesEqual(balanced, balanced with { Lossless = true }));

            var saver = ImageSavePreset.BuiltIns[3];
            Assert.False(kind.ValuesEqual(saver, saver with { JpegBackground = Avalonia.Media.Colors.Black }));
            Assert.False(kind.ValuesEqual(max, null));
        }

        [Fact]
        public void ImageKind_MatchValues_FindsTheBuiltInADialogRunAmountsTo()
        {
            var editor = new SettingsEditor();
            var mine = new ImageSavePreset { Name = "Mine", Format = ImageSaveFormat.Jpeg, Quality = 61 };
            editor.CustomImageSavePresets = new List<ImageSavePreset> { mine };
            var kind = new ImagePresetKind(editor);

            var dialog = new ImageSavePreset { Id = Guid.Empty, Format = ImageSaveFormat.WebP, Quality = 80, ShowInFolder = true };
            Assert.Same(ImageSavePreset.BuiltIns[2], CustomPresets.MatchValues(kind, dialog));
            // the after-save actions are part of what a preset does
            Assert.Null(CustomPresets.MatchValues(kind, dialog with { ShowInFolder = false }));
            Assert.Null(CustomPresets.MatchValues(kind, dialog with { CopyToClipboard = true }));

            Assert.Same(editor.CustomImageSavePresets[0], CustomPresets.MatchValues(kind, mine with { Id = Guid.Empty, Name = "" }));
            Assert.Null(CustomPresets.MatchValues(kind, dialog with { Quality = 79 }));
        }

        [Fact]
        public void ImageKind_UpsertAndDuplicate_KeepBuiltInsOutOfTheCustomList()
        {
            var editor = new SettingsEditor();
            var kind = new ImagePresetKind(editor);

            var list = CustomPresets.Duplicate(kind, kind.IdOf(ImageSavePreset.BuiltIns[1]), out var copy);
            kind.SetCustom(list);
            Assert.Equal("Better compression copy", copy.Name);
            Assert.False(copy.IsBuiltIn);
            // only a built-in says what it is for; a custom preset is described by its values
            Assert.False(String.IsNullOrEmpty(ImageSavePreset.BuiltIns[1].Description));
            Assert.Equal("", copy.Description);
            Assert.Equal(ImageSaveFormat.WebP, Assert.Single(editor.CustomImageSavePresets).Format);

            kind.SetCustom(CustomPresets.Upsert(kind, kind.CreateNew(), "Chat", out var saved));
            Assert.Equal(new[] { "Better compression copy", "Chat" }, editor.CustomImageSavePresets.Select(p => p.Name));
            Assert.Equal(saved.Id, editor.CustomImageSavePresets[1].Id);
            Assert.NotEqual(Guid.Empty, saved.Id);
        }

        [Fact]
        public void ImageKind_Summarize_IsTheSharedSummary()
        {
            var kind = new ImagePresetKind(new SettingsEditor());
            Assert.Equal("JPEG · quality 85 · up to 1 MB · no transparency · shows in folder", kind.Summarize(ImageSavePreset.BuiltIns[3]));
            Assert.Equal("WebP · lossless · shows in folder", kind.Summarize(ImageSavePreset.BuiltIns[1]));
        }
    }
}
