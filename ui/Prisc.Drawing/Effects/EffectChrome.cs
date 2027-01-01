using System;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Prisc.Drawing.Graphics;
using Prisc.Drawing.Rendering;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// What the canvas draws around the effects of the selected image: a quiet outline on each one
    /// that covers a region, a strong one on the selected effect, and handles on that one if it can
    /// be resized. Also where those handles are, for the pointer. Every line is a light one over a
    /// darker one, so it reads on any pixels. Sizes are on screen, whatever the zoom.
    /// </summary>
    internal static class EffectChrome
    {
        private const double OutlineHaloWidth = 3.5;
        private const double OutlineWidth = 1.5;
        private static readonly Color OutlineHaloColor = Color.FromArgb(115, 0, 0, 0);
        private static readonly Color OutlineColor = Color.FromArgb(230, 255, 255, 255);

        private const double SelectedHaloWidth = 4;
        private const double SelectedWidth = 2;
        private static readonly Color SelectedHaloColor = Color.FromArgb(230, 255, 255, 255);

        // a side shorter than this has no room for a handle between its corners
        private const double MinSideForMiddleHandle = 36;

        public static void Draw(DrawingContext ctx, GraphicImage image, DpiScale uiscale)
        {
            var scale = uiscale.DpiScaleX;
            var selected = image.SelectedEffect;

            // an effect can reach outside what the crop shows, and only that part is worth marking,
            // except on one whose handles have to stay within reach
            using (ctx.PushGeometryClip(GetVisibleArea(image, SelectedHaloWidth / 2 * scale)))
            {
                // a locked image offers nothing to pick on the canvas
                if (!image.Locked)
                    foreach (var effect in image.Effects)
                        if (!ReferenceEquals(effect, selected))
                            DrawOutline(ctx, image, effect, OutlineHaloColor, OutlineHaloWidth * scale, OutlineColor, OutlineWidth * scale);

                if (selected is not IQuadEffect)
                    DrawSelected(ctx, image, selected, scale);
            }

            if (selected is not IQuadEffect)
                return;

            DrawSelected(ctx, image, selected, scale);
            if (!TryGetHandleQuad(image, out var quad))
                return;
            for (int i = 1; i <= EffectQuad.HandleCount; i++)
                if (HasHandle(image, quad, i, uiscale))
                    GraphicBase.DrawHandle(ctx, GetHandleRect(image, quad, i, uiscale), uiscale);
        }

        private static void DrawSelected(DrawingContext ctx, GraphicImage image, ImageEffect effect, double scale) =>
            DrawOutline(ctx, image, effect, SelectedHaloColor, SelectedHaloWidth * scale, GraphicBase.HandleColor, SelectedWidth * scale);

        private static void DrawOutline(DrawingContext ctx, GraphicImage image, ImageEffect effect, Color halo, double haloWidth,
                                        Color color, double width)
        {
            if (effect == null || !effect.IsVisible(image) || image.GetEffectOutline(effect) is not { } outline)
                return;

            ctx.DrawGeometry(null, RenderResources.GetPen(halo, haloWidth, lineJoin: PenLineJoin.Round), outline);
            ctx.DrawGeometry(null, RenderResources.GetPen(color, width, lineJoin: PenLineJoin.Round), outline);
        }

        private static Geometry GetVisibleArea(GraphicImage image, double margin)
        {
            var r = image.UnrotatedBounds.Inflate(margin);
            return new PolylineGeometry(new[]
            {
                image.ApplyRotation(r.TopLeft), image.ApplyRotation(r.TopRight),
                image.ApplyRotation(r.BottomRight), image.ApplyRotation(r.BottomLeft),
            }, true);
        }

        // ---- handles -------------------------------------------------------------------------

        // false when the selected effect has no handles right now
        private static bool TryGetHandleQuad(GraphicImage image, out EffectQuad quad)
        {
            var effect = image.SelectedEffect;
            quad = (effect as IQuadEffect)?.Quad ?? default;
            return effect is IQuadEffect && !image.Locked && !image.Hidden && !image.Editing && effect.IsVisible(image)
                   && quad.TryGetUV(quad.P0, out _, out _);
        }

        private static bool HasHandle(GraphicImage image, EffectQuad quad, int handle, DpiScale uiscale)
        {
            if (handle % 2 == 1)
                return true;

            var along = handle is 2 or 6 ? image.ImageToCanvas(quad.P1) : image.ImageToCanvas(quad.P3);
            return Point.Distance(image.ImageToCanvas(quad.P0), along) >= MinSideForMiddleHandle * uiscale.DpiScaleX;
        }

        private static Rect GetHandleRect(GraphicImage image, EffectQuad quad, int handle, DpiScale uiscale)
        {
            var size = GraphicBase.UnscaledControlSize * uiscale.DpiScaleX;
            return new Rect(image.ImageToCanvas(quad.GetHandle(handle)) - new Point(size / 2, size / 2), new Size(size, size));
        }

        /// <summary>The handle of the image's selected effect at a canvas point, or 0.</summary>
        public static int HitTestHandle(GraphicImage image, Point point, DpiScale uiscale)
        {
            if (TryGetHandleQuad(image, out var quad))
                for (int i = 1; i <= EffectQuad.HandleCount; i++)
                    if (HasHandle(image, quad, i, uiscale) && GetHandleRect(image, quad, i, uiscale).Contains(point))
                        return i;
            return 0;
        }

        /// <summary>The resize cursor for a handle, turned the way its edge or corner faces on the
        /// canvas.</summary>
        public static Cursor GetHandleCursor(GraphicImage image, EffectQuad quad, int handle)
        {
            Vector Unit(Point to)
            {
                Vector v = image.ImageToCanvas(to) - image.ImageToCanvas(quad.P0);
                return v.Length > 0 ? v / v.Length : default;
            }

            var outward = Unit(quad.P1) * (handle is 3 or 4 or 5 ? 1 : handle is 1 or 7 or 8 ? -1 : 0)
                          + Unit(quad.P3) * (handle is 5 or 6 or 7 ? 1 : handle is 1 or 2 or 3 ? -1 : 0);

            // the cursors go clockwise from straight up in steps of 5 degrees
            var degrees = Math.Atan2(outward.Y, outward.X) * 180 / Math.PI + 90;
            return CursorResources.GetResizeCursor((int)Math.Round((degrees + 360) / 5) % 36);
        }
    }
}
