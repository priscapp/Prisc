using System;
using System.Collections.Generic;
using System.IO;
using Prisc.Config;
using Prisc.UI.VideoEditor;
using Prisc.VideoSDK.Model;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    /// <summary>
    /// Where a render writes and how it reaches the file the user asked for (see
    /// <see cref="RenderTarget"/>): detecting a render over one of the edit's own inputs, the
    /// temporary name beside the target, the dialog's suggested path, and the replace itself.
    /// Platform-free. The replace tests touch a scratch directory only.
    /// </summary>
    public sealed class RenderTargetTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "prisc-render-target-" + Guid.NewGuid().ToString("N"));

        public RenderTargetTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); }
            catch { /* best effort */ }
        }

        private static Project ProjectReading(params string[] mediaPaths)
        {
            var project = new Project();
            foreach (var path in mediaPaths)
                project.Sources.Add(new Source { Id = Guid.NewGuid(), Path = path });
            return project;
        }

        [Fact]
        public void An_output_over_an_imported_source_is_an_input()
        {
            var clip = TestPath.Native(@"C:\media\clip.mp4");
            var project = ProjectReading(clip, TestPath.Native(@"C:\media\music.mp3"));

            Assert.True(RenderTarget.IsInput(project, clip));
            Assert.False(RenderTarget.IsInput(project, TestPath.Native(@"C:\media\clip-edited.mp4")));
        }

        [Fact]
        public void Input_detection_compares_full_paths()
        {
            var clip = TestPath.Native(@"C:\media\clip.mp4");
            var project = ProjectReading(clip);

            // the same file spelled through a dot segment is still the same file
            Assert.True(RenderTarget.IsInput(project, TestPath.Native(@"C:\media\sub\..\clip.mp4")));
        }

        [Fact]
        public void Input_detection_ignores_case_where_the_file_system_does()
        {
            var project = ProjectReading(TestPath.Native(@"C:\media\clip.mp4"));
            var upper = TestPath.Native(@"C:\MEDIA\CLIP.MP4");

            Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), RenderTarget.IsInput(project, upper));
        }

        [Fact]
        public void Sidecars_and_still_images_count_as_inputs()
        {
            var capture = TestPath.Native(@"C:\session\input.jsonl");
            var windows = TestPath.Native(@"C:\session\windows.jsonl");
            var logo = TestPath.Native(@"C:\media\logo.png");

            var project = new Project();
            project.Sources.Add(new Source
            {
                Id = Guid.NewGuid(),
                Path = TestPath.Native(@"C:\session\recording.mp4"),
                InputCapturePath = capture,
                WindowCapturePath = windows,
            });
            project.Items.Add(new Item { Id = Guid.NewGuid(), Content = new ImageContent { Path = logo } });

            var inputs = RenderTarget.InputPaths(project);
            Assert.Contains(capture, inputs);
            Assert.Contains(windows, inputs);
            Assert.Contains(logo, inputs);
            Assert.True(RenderTarget.IsInput(project, logo));
        }

        [Fact]
        public void Nothing_is_an_input_of_no_project()
        {
            Assert.Empty(RenderTarget.InputPaths(null));
            Assert.False(RenderTarget.IsInput(new Project(), TestPath.Native(@"C:\media\clip.mp4")));
            Assert.False(RenderTarget.IsInput(ProjectReading(TestPath.Native(@"C:\media\clip.mp4")), null));
        }

        [Fact]
        public void The_temp_name_sits_beside_the_target_and_keeps_its_extension()
        {
            var target = TestPath.Native(@"C:\media\clip.mkv");
            var temp = RenderTarget.TempPathFor(target, "1a2b3c4d");

            Assert.Equal(TestPath.Native(@"C:\media\clip.prisc-render-1a2b3c4d.mkv"), temp);
            // the renderer picks its muxer by the extension
            Assert.Equal(VideoContainer.Mkv, RenderOutputPath.ContainerOf(temp));
            Assert.True(RenderTarget.IsTempPath(temp));
            Assert.False(RenderTarget.IsTempPath(target));
        }

        [Fact]
        public void Two_temp_names_for_one_target_differ()
        {
            var target = TestPath.Native(@"C:\media\clip.mp4");
            Assert.NotEqual(RenderTarget.TempPathFor(target), RenderTarget.TempPathFor(target));
        }

        [Fact]
        public void A_new_file_is_rendered_in_place_and_an_existing_or_input_one_via_temp()
        {
            var target = TestPath.Native(@"C:\media\out.mp4");

            Assert.Equal(target, RenderTarget.ChooseRenderPath(target, isInput: false, fileExists: _ => false));

            var overExisting = RenderTarget.ChooseRenderPath(target, isInput: false, fileExists: _ => true);
            Assert.True(RenderTarget.IsTempPath(overExisting));
            Assert.Equal(Path.GetDirectoryName(target), Path.GetDirectoryName(overExisting));

            // an input is always rendered aside, even if a stat says it is not there right now
            Assert.True(RenderTarget.IsTempPath(RenderTarget.ChooseRenderPath(target, isInput: true, fileExists: _ => false)));
        }

        [Fact]
        public void The_dialog_suggests_the_destination_then_the_opened_file_then_the_default()
        {
            var destination = TestPath.Native(@"C:\out\final.mp4");
            var opened = TestPath.Native(@"C:\media\clip.mp4");
            var fallback = TestPath.Native(@"C:\videos\Recording 1.mp4");

            Assert.Equal(destination, RenderTarget.SuggestOutputPath(destination, opened, fallback, VideoContainer.Mp4, _ => true));
            Assert.Equal(opened, RenderTarget.SuggestOutputPath(null, opened, fallback, VideoContainer.Mp4, _ => true));
            Assert.Equal(fallback, RenderTarget.SuggestOutputPath(null, null, fallback, VideoContainer.Mp4, _ => true));
        }

        [Fact]
        public void A_suggestion_whose_folder_is_gone_is_skipped()
        {
            var destination = TestPath.Native(@"C:\gone\final.mp4");
            var opened = TestPath.Native(@"C:\media\clip.mp4");
            var existing = new HashSet<string> { Path.GetDirectoryName(opened) };

            Assert.Equal(opened, RenderTarget.SuggestOutputPath(destination, opened, null, VideoContainer.Mp4, existing.Contains));
            Assert.Null(RenderTarget.SuggestOutputPath(destination, null, null, VideoContainer.Mp4, existing.Contains));
        }

        [Fact]
        public void A_suggestion_takes_the_container_extension()
        {
            var webm = TestPath.Native(@"C:\media\clip.webm");
            Assert.Equal(TestPath.Native(@"C:\media\clip.mp4"),
                RenderTarget.SuggestOutputPath(null, webm, null, VideoContainer.Mp4, _ => true));
            Assert.Equal(TestPath.Native(@"C:\media\clip.mkv"),
                RenderTarget.SuggestOutputPath(TestPath.Native(@"C:\media\clip.mp4"), null, null, VideoContainer.Mkv, _ => true));
        }

        [Fact]
        public void The_dialog_opens_on_the_destination_container()
        {
            Assert.Equal(VideoContainer.Mkv, RenderTarget.ContainerFor("final.mkv", "clip.mp4", VideoContainer.Mp4));
            Assert.Equal(VideoContainer.Mkv, RenderTarget.ContainerFor(null, "clip.mkv", VideoContainer.Mp4));
            // a .webm source names no container the render can write, so the current one stays
            Assert.Equal(VideoContainer.Mp4, RenderTarget.ContainerFor(null, "clip.webm", VideoContainer.Mp4));
            Assert.Equal(VideoContainer.Mkv, RenderTarget.ContainerFor(null, null, VideoContainer.Mkv));
        }

        [Fact]
        public void Replace_moves_the_render_over_the_target()
        {
            var target = Write("clip.mp4", "original");
            var temp = Write(Path.GetFileName(RenderTarget.TempPathFor(target)), "rendered");

            RenderTarget.Replace(temp, target, sleep: _ => { });

            Assert.Equal("rendered", File.ReadAllText(target));
            Assert.False(File.Exists(temp));
        }

        [Fact]
        public void Replace_onto_a_missing_target_just_renames()
        {
            var target = Path.Combine(_dir, "new.mp4");
            var temp = Write("new.prisc-render-x.mp4", "rendered");

            RenderTarget.Replace(temp, target, sleep: _ => { });

            Assert.Equal("rendered", File.ReadAllText(target));
        }

        [Fact]
        public void A_missing_render_fails_at_once_and_leaves_the_target_alone()
        {
            var target = Write("clip.mp4", "original");
            var sleeps = 0;

            var ex = Assert.Throws<RenderReplaceException>(() =>
                RenderTarget.Replace(Path.Combine(_dir, "gone.prisc-render-x.mp4"), target, sleep: _ => sleeps++));

            Assert.Equal(target, ex.Target);
            Assert.Equal(0, sleeps);
            Assert.Equal("original", File.ReadAllText(target));
        }

        [Fact]
        public void A_locked_target_is_retried_then_reported_and_both_files_survive()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows refuses to rename over an open file");

            var target = Write("clip.mp4", "original");
            var temp = Write("clip.prisc-render-x.mp4", "rendered");
            var sleeps = new List<int>();

            RenderReplaceException ex;
            // FFmpeg's own sharing: read and write, but no delete
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                ex = Assert.Throws<RenderReplaceException>(() => RenderTarget.Replace(temp, target, sleep: sleeps.Add));

            Assert.Equal(RenderTarget.ReplaceAttempts - 1, sleeps.Count);
            Assert.Contains("clip.mp4", ex.Message);
            // Windows reports an open target as access denied: still the in-use message
            Assert.Contains("another program has it open", ex.Message);
            Assert.Equal("original", File.ReadAllText(target));
            Assert.Equal("rendered", File.ReadAllText(temp));
        }

        [Fact]
        public void A_read_only_target_is_reported_as_read_only()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows refuses to rename over a read-only file");

            var target = Write("clip.mp4", "original");
            var temp = Write("clip.prisc-render-x.mp4", "rendered");
            File.SetAttributes(target, FileAttributes.ReadOnly);
            try
            {
                var ex = Assert.Throws<RenderReplaceException>(() => RenderTarget.Replace(temp, target, sleep: _ => { }));

                Assert.Contains("read-only", ex.Message);
                Assert.Equal("original", File.ReadAllText(target));
            }
            finally
            {
                File.SetAttributes(target, FileAttributes.Normal);
            }
        }

        [Fact]
        public void A_target_released_during_the_retries_is_replaced()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows refuses to rename over an open file");

            var target = Write("clip.mp4", "original");
            var temp = Write("clip.prisc-render-x.mp4", "rendered");

            var holder = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            // the editor's decoders let go a moment after it closed: here, at the first retry
            RenderTarget.Replace(temp, target, sleep: _ => holder.Dispose());

            Assert.Equal("rendered", File.ReadAllText(target));
        }

        [Fact]
        public void A_render_that_cannot_replace_is_kept_under_a_free_name()
        {
            var target = TestPath.Native(@"C:\media\clip.mp4");
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { TestPath.Native(@"C:\media\clip-edited.mp4") };

            Assert.Equal(TestPath.Native(@"C:\media\clip-edited-2.mp4"), RenderTarget.KeepAsideName(target, taken.Contains));
            Assert.Equal(TestPath.Native(@"C:\media\clip-edited.mp4"), RenderTarget.KeepAsideName(target, _ => false));
        }

        [Theory]
        [InlineData("clip.mp4", true)]
        [InlineData("CLIP.MOV", true)]
        [InlineData("clip.m4v", true)]
        [InlineData("clip.webm", true)]
        [InlineData("clip.mkv", true)]
        [InlineData("clip.avi", true)]
        [InlineData("loop.gif", true)]
        [InlineData("shot.png", false)]
        [InlineData("voice.mp3", false)]
        [InlineData("noextension", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Edit_routes_the_registered_video_types_to_the_video_editor(string name, bool isVideo)
        {
            Assert.Equal(isVideo, VideoEditFiles.IsVideo(name));
        }

        private string Write(string name, string content)
        {
            var path = Path.Combine(_dir, name);
            File.WriteAllText(path, content);
            return path;
        }
    }
}
