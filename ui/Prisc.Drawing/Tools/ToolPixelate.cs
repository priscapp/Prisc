using System.Linq;
using Avalonia;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;

namespace Prisc.Drawing.Tools
{
    internal class ToolPixelate : ToolSelection
    {
        public ToolPixelate() : base(() => CursorResources.Obscure)
        {
        }

        protected override void MakeSelection(DrawingCanvas canvas, Rect selectedArea)
        {
            // a click, not a drag
            if (selectedArea.Width < 1 || selectedArea.Height < 1)
                return;

            GraphicImage topmost = null;
            ObscureEffect added = null;
            foreach (var g in canvas.GraphicsList.OfType<GraphicImage>())
            {
                if (g.AddObscuredArea(selectedArea, canvas.BlurRadius, canvas.ObscureMode) is { } effect && !g.Hidden)
                    (topmost, added) = (g, effect);
            }

            canvas.AddCommandToHistory(false);
            if (topmost != null)
                canvas.SelectEffect(topmost, added.Id);
        }
    }
}
