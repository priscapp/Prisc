using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Prisc.UI.VideoEditor;
using Prisc.VideoSDK.Model;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    /// <summary>
    /// The project "Edit with Prisc" opens a video as (see <see cref="SingleFileProject"/>): the
    /// file imported at time zero, referenced where it is, and written as a loadable
    /// <c>videoedit.json</c>.
    /// </summary>
    public sealed class SingleFileProjectTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "prisc-single-file-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); }
            catch { /* best effort */ }
        }

        [Fact]
        public async Task An_animated_gif_is_imported_at_zero_from_where_it_is()
        {
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);
            var gif = TestGif.Write(Path.Combine(_dir, "loop.gif"), frames: 3);

            var (project, problem) = await SingleFileProject.BuildAsync(gif);

            Assert.Null(problem);
            var source = Assert.Single(project.Sources);
            Assert.Equal(gif, source.Path);
            Assert.NotEmpty(project.Items);
            Assert.All(project.Items, item => Assert.Equal(0, item.TimelineStartTicks));
            Assert.All(project.Items, item => Assert.IsType<MediaContent>(item.Content));
        }

        [Fact]
        public async Task A_single_frame_gif_becomes_an_image_item()
        {
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);
            var gif = TestGif.Write(Path.Combine(_dir, "still.gif"), frames: 1);

            var (project, problem) = await SingleFileProject.BuildAsync(gif);

            Assert.Null(problem);
            var item = Assert.Single(project.Items);
            Assert.Equal(gif, Assert.IsType<ImageContent>(item.Content).Path);
            Assert.Equal(0, item.TimelineStartTicks);

            // the picture defines the canvas (1x1, clamped to the smallest even size) and fills
            // it, as an animated GIF's first frame would, instead of sitting at half the default
            Assert.Equal(Prisc.VideoSDK.Editing.EditorSession.ClampOutputDimension(1), project.Output.WidthPx);
            Assert.Equal(Prisc.VideoSDK.Editing.EditorSession.ClampOutputDimension(1), project.Output.HeightPx);
            Assert.Equal(1.0, item.Transform.Scale);
            Assert.Null(item.Transform.ScaleY);
        }

        [Fact]
        public async Task An_unreadable_file_says_why_and_builds_nothing()
        {
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);
            Directory.CreateDirectory(_dir);
            var junk = Path.Combine(_dir, "junk.mp4");
            File.WriteAllText(junk, "not a video");

            var (project, problem) = await SingleFileProject.BuildAsync(junk);

            Assert.Null(project);
            Assert.False(String.IsNullOrEmpty(problem));
        }

        [Fact]
        public async Task The_written_document_reopens_as_the_same_project()
        {
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);
            var gif = TestGif.Write(Path.Combine(_dir, "loop.gif"), frames: 3);
            var (project, _) = await SingleFileProject.BuildAsync(gif);

            var doc = Path.Combine(_dir, "videoedit.json");
            SingleFileProject.Write(doc, project);
            var reopened = VideoEditPersistence.LoadOrCreateBlank(doc);

            Assert.False(File.Exists(doc + ".tmp"));
            Assert.Equal(gif, Assert.Single(reopened.Sources).Path);
            Assert.Equal(project.Items.Select(i => i.Id), reopened.Items.Select(i => i.Id));
            Assert.Equal(project.Output.WidthPx, reopened.Output.WidthPx);
        }
    }
}
