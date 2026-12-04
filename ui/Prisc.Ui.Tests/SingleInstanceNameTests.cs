using System;
using System.Diagnostics;
using Xunit;

namespace Prisc.Ui.Tests
{
    /// <summary>The single-instance mutex and pipe names (CLOWD-2A/3G): one user's, in one session,
    /// and short enough for the unix socket path .NET backs a pipe with.</summary>
    public class SingleInstanceNameTests
    {
        [Fact]
        public void Names_are_scoped_alike_and_stable()
        {
            var pipeScope = Constants.PriscNamedPipe.Substring("Prisc.02c1544e.".Length);
            Assert.StartsWith("Prisc.02c1544e.", Constants.PriscNamedPipe);
            Assert.EndsWith("." + pipeScope, Constants.PriscMutex);
            Assert.NotEqual("u", pipeScope); // the fallback for an unreadable identity

            if (OperatingSystem.IsWindows())
                Assert.StartsWith(Process.GetCurrentProcess().SessionId + ".", pipeScope);
        }

        [Fact]
        public void The_pipe_name_fits_a_macOS_socket_path()
        {
            // $TMPDIR/CoreFxPipe_<name> under macOS's 104-char sun_path, against a TMPDIR like
            // /var/folders/xx/yyyyyyyyyyyyyyyyyyyyyyyyyyyy/T/ (~49 chars)
            Assert.True(49 + "CoreFxPipe_".Length + Constants.PriscNamedPipe.Length < 104, Constants.PriscNamedPipe);
        }
    }
}
