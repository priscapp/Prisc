using System;
using System.IO;
using Avalonia.Media;
using Prisc.Config;
using Prisc.Interop.Testing;
using Xunit;

namespace Prisc.Shared.Tests
{
    /// <summary>The saved half of the tool lock (<see cref="SavedToolSettings.Locked"/>) and the
    /// colours a locked tool's tab is drawn in.</summary>
    public class ToolLockSettingsTests : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "PriscSettingsTests", Guid.NewGuid() + ".json");

        public void Dispose()
        {
            try { File.Delete(_path); }
            catch { }
        }

        [Fact]
        public void No_tool_is_locked_by_default()
        {
            foreach (var tool in Enum.GetValues<ToolType>())
                Assert.False(new SettingsEditor().GetToolSettings(tool).Locked);
        }

        [Fact]
        public void Lock_round_trips_per_tool()
        {
            InteropTestGate.Require();
            var original = new SettingsRoot();
            original.Editor.GetToolSettings(ToolType.Arrow).Locked = true;
            original.Editor.GetToolSettings(ToolType.Line).LineWidth = 9;

            SettingsService.Save(original, _path);
            var loaded = SettingsService.Load(_path);

            Assert.True(loaded.Editor.GetToolSettings(ToolType.Arrow).Locked);
            Assert.False(loaded.Editor.GetToolSettings(ToolType.Line).Locked);
        }

        [Fact]
        public void A_file_from_before_the_lock_loads_unlocked_with_its_styles()
        {
            InteropTestGate.Require();
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            File.WriteAllText(_path, @"{ ""Editor"": { ""ToolsV2"": { ""Arrow"": { ""LineWidth"": 7.5 } } } }");

            var arrow = SettingsService.Load(_path).Editor.GetToolSettings(ToolType.Arrow);

            Assert.False(arrow.Locked);
            Assert.Equal(7.5, arrow.LineWidth);
        }

        [Fact]
        public void Reset_unlocks_in_place_and_clone_keeps_the_lock()
        {
            var settings = new SavedToolSettings { Locked = true };
            Assert.True(settings.Clone().Locked);

            var raised = 0;
            settings.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(SavedToolSettings.Locked) ? 1 : 0;
            settings.ResetToDefault(ToolType.Arrow);

            Assert.False(settings.Locked);
            Assert.Equal(1, raised);
        }

        [Theory]
        [InlineData("#2F7CAE")] // the default accent
        [InlineData("#C2185B")]
        [InlineData("#1B1B1B")]
        [InlineData("#757575")]
        [InlineData("#2E7D32")]
        [InlineData("#A9D8F5")] // pale: only possible with the contrast correction off
        [InlineData("#FFEB3B")]
        public void Lock_colours_read_on_each_other_and_stand_apart_from_the_accent(string accent)
        {
            InteropTestGate.Require();
            var color = Color.Parse(accent);
            var (fill, ink) = AccentColors.LockColors(color);

            Assert.True(Contrast(fill, ink) >= 4.5, $"{fill} / {ink}: {Contrast(fill, ink):0.00}");
            Assert.True(Contrast(fill, color) >= 2, $"{fill} / {color}: {Contrast(fill, color):0.00}");
        }

        private static double Contrast(Color a, Color b)
        {
            double la = AccentColors.RelativeLuminance(a) + 0.05, lb = AccentColors.RelativeLuminance(b) + 0.05;
            return Math.Max(la, lb) / Math.Min(la, lb);
        }
    }
}
