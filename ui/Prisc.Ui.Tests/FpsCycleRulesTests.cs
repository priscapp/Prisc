using System;
using System.Linq;
using Prisc.UI;
using Xunit;

namespace Prisc.Ui.Tests
{
    /// <summary>
    /// The FPS tile's cycle, pinned per monitor. The list is easy to get subtly wrong in exactly the
    /// ways that only show on hardware nobody on the team has (a 59 Hz laptop panel, a 144 Hz
    /// gaming monitor), so every shape the user described is a case here.
    /// </summary>
    public class FpsCycleRulesTests
    {
        [Theory]
        [InlineData(60, new[] { 30, 60 })]
        [InlineData(59, new[] { 30, 59 })]
        [InlineData(61, new[] { 30, 61 })]
        [InlineData(80, new[] { 30, 60, 80 })]
        [InlineData(75, new[] { 30, 60, 75 })]
        [InlineData(120, new[] { 30, 60, 120 })]
        [InlineData(119, new[] { 30, 60, 119 })]
        [InlineData(144, new[] { 30, 60, 120, 144 })]
        [InlineData(240, new[] { 30, 60, 120, 240 })]
        [InlineData(30, new[] { 30 })]
        [InlineData(24, new[] { 24 })]
        public void Options_follow_the_native_rate(double nativeHz, int[] expected)
        {
            Assert.Equal(expected, FpsCycleRules.Options(nativeHz).ToArray());
        }

        [Fact]
        public void A_fractional_native_rate_rounds_before_it_is_compared()
        {
            Assert.Equal(new[] { 30, 60 }, FpsCycleRules.Options(59.94).ToArray());
            Assert.Equal(new[] { 30, 60, 120, 144 }, FpsCycleRules.Options(143.98).ToArray());
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(Double.NaN)]
        [InlineData(Double.PositiveInfinity)]
        public void An_unknown_native_rate_offers_the_bare_presets(double nativeHz)
        {
            Assert.Equal(FpsCycleRules.Presets, FpsCycleRules.Options(nativeHz));
        }

        [Fact]
        public void The_list_never_carries_a_duplicate()
        {
            foreach (var hz in Enumerable.Range(1, 300))
            {
                var options = FpsCycleRules.Options(hz);
                Assert.Equal(options.Count, options.Distinct().Count());
                Assert.Equal(options, options.OrderBy(o => o));
                Assert.Equal(hz, options[options.Count - 1]);
            }
        }

        [Theory]
        [InlineData(30, 60)]
        [InlineData(60, 120)]
        [InlineData(120, 144)]
        [InlineData(144, 30)]
        public void Next_walks_up_and_wraps(int current, int expected)
        {
            Assert.Equal(expected, FpsCycleRules.Next(current, new[] { 30, 60, 120, 144 }));
        }

        [Theory]
        [InlineData(25, 30)]   // typed on the settings page: below the first stop
        [InlineData(90, 120)]  // between two stops
        [InlineData(200, 30)]  // above the last stop: wraps
        public void Next_from_a_value_that_is_not_a_stop_lands_on_one(int current, int expected)
        {
            Assert.Equal(expected, FpsCycleRules.Next(current, new[] { 30, 60, 120, 144 }));
        }

        [Fact]
        public void Configured_presets_replace_the_built_in_ones()
        {
            // issue #101: 48 fps is reachable from the tile once it is one of the user's presets.
            Assert.Equal(new[] { 24, 48, 60 }, FpsCycleRules.Options(60, new[] { 24, 48, 60 }).ToArray());
            Assert.Equal(new[] { 24, 48, 144 }, FpsCycleRules.Options(144, new[] { 24, 48, 200 }).ToArray());
        }

        [Fact]
        public void Configured_presets_are_sorted_and_deduplicated()
        {
            Assert.Equal(new[] { 24, 48, 90 }, FpsCycleRules.Options(90, new[] { 48, 24, 48 }).ToArray());
        }

        [Fact]
        public void No_configured_presets_falls_back_to_the_built_in_ones()
        {
            Assert.Equal(FpsCycleRules.Presets, FpsCycleRules.Options(0, null));
            Assert.Equal(FpsCycleRules.Presets, FpsCycleRules.Options(0, Array.Empty<int>()));
        }

        [Fact]
        public void Presets_setting_clamps_and_orders_what_the_cycle_reads()
        {
            var presets = new Prisc.Config.FpsPresets { First = 60, Second = -5, Third = 9999 };

            Assert.Equal(0, presets.Second);
            Assert.Equal(999, presets.Third);
            Assert.Equal(new[] { 0, 60, 999 }, presets.Values.ToArray());
        }

        [Fact]
        public void Presets_above_the_cycle_ceiling_are_dropped()
        {
            var presets = new Prisc.Config.FpsPresets { First = 60, Second = 360, Third = 500 };

            Assert.Equal(500, presets.Third);
            Assert.Equal(new[] { 60, 360 }, FpsCycleRules.Options(0, presets.Values).ToArray());
            Assert.Equal(new[] { 60, 360 }, FpsCycleRules.Options(360, presets.Values).ToArray());
        }

        [Fact]
        public void A_cleared_preset_box_shortens_the_cycle()
        {
            var presets = new Prisc.Config.FpsPresets { First = 30, Second = 60, Third = 0 };

            Assert.Equal(new[] { 30, 60, 144 }, FpsCycleRules.Options(144, presets.Values).ToArray());
        }

        [Fact]
        public void Clearing_every_preset_leaves_the_native_rate_as_the_only_stop()
        {
            var presets = new Prisc.Config.FpsPresets { First = 0, Second = 0, Third = 0 };

            Assert.Equal(new[] { 144 }, FpsCycleRules.Options(144, presets.Values).ToArray());

            // ...but a tile with no native rate either still needs somewhere to cycle to.
            Assert.Equal(FpsCycleRules.Presets, FpsCycleRules.Options(0, presets.Values));
        }

        [Fact]
        public void Presets_setting_defaults_to_the_built_in_cycle()
        {
            Assert.Equal(FpsCycleRules.Presets, new Prisc.Config.FpsPresets().Values);
        }

        [Fact]
        public void Duplicate_presets_shorten_the_cycle_rather_than_breaking_it()
        {
            var presets = new Prisc.Config.FpsPresets { First = 60, Second = 60, Third = 60 };
            Assert.Equal(new[] { 60 }, presets.Values.ToArray());
            Assert.Equal(60, FpsCycleRules.Next(60, FpsCycleRules.Options(60, presets.Values)));
        }

        [Fact]
        public void Next_with_a_single_option_stays_there()
        {
            Assert.Equal(24, FpsCycleRules.Next(24, new[] { 24 }));
        }

        [Theory]
        [InlineData(29.9, "30")]
        [InlineData(18.4, "18")]
        [InlineData(0, "0")]
        [InlineData(Double.NaN, "0")]
        [InlineData(-3, "0")]
        [InlineData(119.6, "120")]
        public void A_measured_rate_prints_as_a_whole_number(double fps, string expected)
        {
            Assert.Equal(expected, FpsCycleRules.FormatFps(fps));
        }
    }
}
