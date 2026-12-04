using System;
using System.Diagnostics;
using Prisc.Interop;
using Prisc.Interop.Testing;
using Xunit;

namespace Prisc.Ui.Tests
{
    /// <summary>
    /// <see cref="MacDisplayStartup"/>, the wait for an active display before Avalonia starts on
    /// macOS (CLOWD-K). The loop is tested against a scripted count; the real probe against the CI
    /// Mac, which runs with a display.
    /// </summary>
    public class MacDisplayStartupTests
    {
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(1);
        private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

        private static InteropException ListFailure() =>
            new(InteropStatus.Os, -1, "prisc_screens_list", "CGGetActiveDisplayList failed");

        [Fact]
        public void A_display_returns_at_once()
        {
            int calls = 0;
            Assert.True(MacDisplayStartup.WaitForActiveDisplay(() => { calls++; return 2; }, Long, Long));
            Assert.Equal(1, calls);
        }

        [Fact]
        public void No_display_and_list_failures_keep_it_waiting_until_one_appears()
        {
            int calls = 0;
            int Count()
            {
                calls++;
                return calls switch
                {
                    1 or 2 => 0,
                    3 or 4 => throw ListFailure(),
                    _ => 1,
                };
            }

            Assert.True(MacDisplayStartup.WaitForActiveDisplay(Count, Long, Poll));
            Assert.Equal(5, calls);
        }

        [Fact]
        public void A_missing_interop_library_does_not_wait()
        {
            int calls = 0;
            Assert.False(MacDisplayStartup.WaitForActiveDisplay(
                () => { calls++; throw new InteropUnavailableException("not built"); }, Long, Poll));
            Assert.Equal(1, calls);
        }

        [Fact]
        public void It_gives_up_after_the_max_wait()
        {
            var clock = Stopwatch.StartNew();
            Assert.False(MacDisplayStartup.WaitForActiveDisplay(() => 0, TimeSpan.FromMilliseconds(50), Poll));
            Assert.False(MacDisplayStartup.WaitForActiveDisplay(() => throw ListFailure(), TimeSpan.FromMilliseconds(50), Poll));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
        }

        [Fact]
        public void The_mac_ci_runner_has_an_active_display()
        {
            Assert.SkipUnless(OperatingSystem.IsMacOS(), "the wait only runs on macOS");
            InteropTestGate.Require();

            var clock = Stopwatch.StartNew();
            Assert.True(MacDisplayStartup.WaitForActiveDisplay());
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), clock.Elapsed.ToString());
        }
    }
}
