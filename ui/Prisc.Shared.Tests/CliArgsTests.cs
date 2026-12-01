using System;
using Xunit;

namespace Prisc.Shared.Tests
{
    public class CliArgsTests
    {
        [Fact]
        public void UploadCommand_IsStripped()
        {
            var paths = CliArgs.ExtractUploadPaths(new[] { "upload", @"C:\a.txt", @"C:\b.txt" });
            Assert.Equal(new[] { @"C:\a.txt", @"C:\b.txt" }, paths);
        }

        [Fact]
        public void UploadCommand_IsCaseInsensitive()
        {
            var paths = CliArgs.ExtractUploadPaths(new[] { "Upload", @"C:\a.txt" });
            Assert.Equal(new[] { @"C:\a.txt" }, paths);
        }

        [Fact]
        public void UploadCommand_Alone_YieldsNothing()
        {
            Assert.Empty(CliArgs.ExtractUploadPaths(new[] { "upload" }));
        }

        [Fact]
        public void LegacyBarePaths_PassThrough()
        {
            // files dragged onto the exe and pre-command shortcuts send raw paths
            var args = new[] { @"C:\a.txt", @"C:\b.txt" };
            Assert.Equal(args, CliArgs.ExtractUploadPaths(args));
        }

        [Fact]
        public void PathNamedUpload_IsNotMistakenForTheCommand()
        {
            // real paths are always fully qualified, so only a bare token is the command
            var args = new[] { @"C:\files\upload" };
            Assert.Equal(args, CliArgs.ExtractUploadPaths(args));
        }

        [Fact]
        public void NullOrEmpty_YieldsNothing()
        {
            Assert.Empty(CliArgs.ExtractUploadPaths(null));
            Assert.Empty(CliArgs.ExtractUploadPaths(Array.Empty<string>()));
        }

        [Fact]
        public void UploadVerbCommand_YieldsTheQuotedExecutable()
        {
            // the shape earlier builds registered; profile paths routinely contain spaces
            var exe = @"C:\Users\Some One\AppData\Local\Prisc\current\Prisc.Ui.exe";
            Assert.Equal(exe, CliArgs.ParseUploadVerbExecutable("\"" + exe + "\" upload \"%1\""));
        }

        [Fact]
        public void UploadVerbCommand_AcceptsAnUnquotedPath()
        {
            Assert.Equal(@"C:\Prisc\Prisc.Ui.exe", CliArgs.ParseUploadVerbExecutable(@"C:\Prisc\Prisc.Ui.exe upload ""%1"""));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("\"C:\\Prisc\\Prisc.Ui.exe\"")]
        [InlineData("\"C:\\Prisc\\Prisc.Ui.exe\" \"%1\"")]
        [InlineData("\"C:\\Prisc\\Prisc.Ui.exe\" upload \"%1\" --other")]
        [InlineData("\"C:\\Prisc\\Prisc.Ui.exe upload \"%1\"")]
        [InlineData("\"\" upload \"%1\"")]
        public void UploadVerbCommand_RejectsOtherCommands(string command)
        {
            Assert.Null(CliArgs.ParseUploadVerbExecutable(command));
        }

        [Fact]
        public void EditCommand_ParsesAsEdit_WithItsPaths()
        {
            var command = CliArgs.Parse(new[] { "edit", @"C:\a.png", @"C:\b.jpg" });
            Assert.Equal(CliCommandKind.Edit, command.Kind);
            Assert.Equal(new[] { @"C:\a.png", @"C:\b.jpg" }, command.Paths);
            Assert.True(command.HasWork);
        }

        [Fact]
        public void EditCommand_IsCaseInsensitive()
        {
            Assert.Equal(CliCommandKind.Edit, CliArgs.Parse(new[] { "EDIT", @"C:\a.png" }).Kind);
        }

        [Fact]
        public void EditCommand_IsNeverAnUpload()
        {
            // the forwarder batches uploads; an edit request must never land in that batch
            Assert.Empty(CliArgs.ExtractUploadPaths(new[] { "edit", @"C:\a.png" }));
            Assert.Equal(new[] { @"C:\a.png" }, CliArgs.ExtractEditPaths(new[] { "edit", @"C:\a.png" }));
        }

        [Fact]
        public void UploadCommand_IsNeverAnEdit()
        {
            Assert.Empty(CliArgs.ExtractEditPaths(new[] { "upload", @"C:\a.png" }));
            Assert.Empty(CliArgs.ExtractEditPaths(new[] { @"C:\a.png" }));
        }

        [Fact]
        public void BarePaths_ParseAsAnUpload()
        {
            var command = CliArgs.Parse(new[] { @"C:\a.txt" });
            Assert.Equal(CliCommandKind.Upload, command.Kind);
            Assert.Equal(new[] { @"C:\a.txt" }, command.Paths);
        }

        [Fact]
        public void PathNamedEdit_IsNotMistakenForTheCommand()
        {
            var command = CliArgs.Parse(new[] { @"C:\files\edit" });
            Assert.Equal(CliCommandKind.Upload, command.Kind);
            Assert.Equal(new[] { @"C:\files\edit" }, command.Paths);
        }

        [Theory]
        [InlineData("edit")]
        [InlineData("upload")]
        public void CommandWord_Alone_IsNothingToDo(string word)
        {
            var command = CliArgs.Parse(new[] { word });
            Assert.Equal(CliCommandKind.None, command.Kind);
            Assert.False(command.HasWork);
            Assert.Empty(command.Paths);
        }

        [Fact]
        public void NullOrEmpty_ParsesAsNothing()
        {
            Assert.False(CliArgs.Parse(null).HasWork);
            Assert.False(CliArgs.Parse(Array.Empty<string>()).HasWork);
            Assert.Equal(CliCommandKind.None, CliArgs.Parse(null).Kind);
        }
    }
}
