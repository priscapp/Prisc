using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Input;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;

namespace Prisc.Drawing.Tools
{
    /// <summary>
    /// Fills the area of an image around the click, as an effect on that image. Only images can be
    /// filled: shapes above one are ignored rather than in the way, because the inside of an
    /// outlined shape counts as part of it, and a click off every image does nothing and keeps the
    /// tool.
    /// </summary>
    internal sealed class ToolBucketFill : ToolBase
    {
        public ToolBucketFill() : base(() => new Cursor(StandardCursorType.Cross))
        { }

        public override void OnMouseUp(DrawingCanvas canvas, PointerState s)
        {
            if (canvas.IsMouseCaptured && FindTarget(canvas, LastMouseDownPt) == null)
            {
                canvas.ReleaseMouseCapture();
                return;
            }

            base.OnMouseUp(canvas, s);
        }

        protected override void OnMouseUpImpl(DrawingCanvas canvas)
        {
            var image = FindTarget(canvas, LastMouseDownPt);

            FillEffect fill;
            try
            {
                fill = image.AddFill(LastMouseDownPt, canvas.ObjectColor, canvas.FillTolerance, canvas.FillContiguous);
            }
            catch (Exception e)
            {
                // most likely the mask could not be written: no disk space, or the folder is gone
                Debug.WriteLine("Bucket fill failed: " + e);
                canvas.OnFillFailed();
                return;
            }

            if (fill == null)
                return;

            canvas.AddCommandToHistory(false);
            canvas.SelectEffect(image, fill.Id);
        }

        private static GraphicImage FindTarget(DrawingCanvas canvas, Point point)
        {
            for (int i = canvas.Count - 1; i >= 0; i--)
                if (canvas[i] is GraphicImage { Hidden: false } image && image.Contains(point))
                    return image;
            return null;
        }
    }
}
