using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Xunit;

namespace Prisc.Ui.Tests
{
    /// <summary>What is read back after the image editor copied its canvas.</summary>
    [Collection(HeadlessApp.Collection)]
    public class CanvasClipboardTests
    {
        [AvaloniaFact]
        public async Task The_image_is_read_alongside_the_canvas_data()
        {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows goes through the real clipboard.");

            var window = new Window();
            window.Show();
            try
            {
                using var image = new RenderTargetBitmap(new PixelSize(12, 8));
                // not written with SetClipboardCanvasData: that puts a native PNG there, which the
                // OS clipboard offers as a bitmap and the headless one does not
                var item = new DataTransferItem();
                item.Set(DataFormat.CreateBytesPlatformFormat("com.prisc.canvas-graphics"), new byte[] { 1, 2, 3 });
                item.Set(DataFormat.Bitmap, image);
                var data = new DataTransfer();
                data.Add(item);
                await window.Clipboard.SetDataAsync(data);

                var (bitmap, canvasData) = await ClipboardImpl.GetClipboardCanvasData(window.Clipboard);

                Assert.Equal(new byte[] { 1, 2, 3 }, canvasData);
                Assert.NotNull(bitmap);
                Assert.Equal(new PixelSize(12, 8), bitmap.PixelSize);
            }
            finally
            {
                window.Close();
            }
        }
    }
}
