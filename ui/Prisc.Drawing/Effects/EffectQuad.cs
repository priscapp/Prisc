using System;
using Avalonia;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// A parallelogram in image pixels, the shape a canvas rectangle takes on a rotated, flipped or
    /// stretched image. P0 to P1 is its first (u) edge and P0 to P3 its second (v) edge; editing
    /// works in that (u, v) frame, so none of the image's transforms need special cases.
    /// Handles are numbered like a rectangle's: 1 at P0, then clockwise, corners odd.
    /// </summary>
    internal readonly record struct EffectQuad(Point P0, Point P1, Point P3)
    {
        public const int HandleCount = 8;

        // shortest side a resize can leave, in image pixels
        private const double MinSide = 1;

        public Point P2 => new Point(P1.X + P3.X - P0.X, P1.Y + P3.Y - P0.Y);

        public Point[] ToPoints() => new[] { P0, P1, P2, P3 };

        public Point At(double u, double v) =>
            new Point(P0.X + u * (P1.X - P0.X) + v * (P3.X - P0.X), P0.Y + u * (P1.Y - P0.Y) + v * (P3.Y - P0.Y));

        /// <summary>The inverse of <see cref="At"/>; false for a quad with no area.</summary>
        public bool TryGetUV(Point p, out double u, out double v)
        {
            double ax = P1.X - P0.X, ay = P1.Y - P0.Y, bx = P3.X - P0.X, by = P3.Y - P0.Y;
            double px = p.X - P0.X, py = p.Y - P0.Y;
            var det = ax * by - ay * bx;
            u = (px * by - py * bx) / det;
            v = (ax * py - ay * px) / det;
            return Math.Abs(det) > 1e-9 && double.IsFinite(u) && double.IsFinite(v);
        }

        public Point GetHandle(int handle)
        {
            var (u, v) = HandleUV(handle);
            return At(u, v);
        }

        private static (double U, double V) HandleUV(int handle) => handle switch
        {
            1 => (0, 0),
            2 => (0.5, 0),
            3 => (1, 0),
            4 => (1, 0.5),
            5 => (1, 1),
            6 => (0.5, 1),
            7 => (0, 1),
            8 => (0, 0.5),
            _ => throw new ArgumentOutOfRangeException(nameof(handle)),
        };

        public EffectQuad Offset(double dx, double dy) =>
            new EffectQuad(new Point(P0.X + dx, P0.Y + dy), new Point(P1.X + dx, P1.Y + dy), new Point(P3.X + dx, P3.Y + dy));

        /// <summary>
        /// This quad with <paramref name="handle"/> dragged to <paramref name="p"/>. Call it on the
        /// quad as it was when the drag began, so an edge can cross to the other side and back.
        /// <paramref name="lockAspect"/> applies to corners only.
        /// </summary>
        public EffectQuad Resize(int handle, Point p, bool lockAspect)
        {
            var (hu, hv) = HandleUV(handle);
            if (!TryGetUV(p, out var u, out var v))
                return this;

            var movesU = hu != 0.5;
            var movesV = hv != 0.5;
            if (lockAspect && movesU && movesV)
            {
                // signed distances from the opposite corner, in units of the original sides
                var du = (u - (1 - hu)) * (hu == 1 ? 1 : -1);
                var dv = (v - (1 - hv)) * (hv == 1 ? 1 : -1);
                var size = Math.Max(Math.Abs(du), Math.Abs(dv));
                u = 1 - hu + (hu == 1 ? 1 : -1) * (du < 0 ? -size : size);
                v = 1 - hv + (hv == 1 ? 1 : -1) * (dv < 0 ? -size : size);
            }

            var (u0, u1) = movesU ? Span(1 - hu, u, Distance(P0, P1)) : (0, 1);
            var (v0, v1) = movesV ? Span(1 - hv, v, Distance(P0, P3)) : (0, 1);
            return new EffectQuad(At(u0, v0), At(u1, v0), At(u0, v1));
        }

        // the interval between the fixed and the dragged edge, sorted and kept at least MinSide long
        private static (double From, double To) Span(double fixedEdge, double dragged, double side)
        {
            var min = MinSide / side;
            if (Math.Abs(dragged - fixedEdge) < min)
                dragged = fixedEdge + (dragged < fixedEdge || (dragged == fixedEdge && fixedEdge == 1) ? -min : min);
            return dragged < fixedEdge ? (dragged, fixedEdge) : (fixedEdge, dragged);
        }

        private static double Distance(Point a, Point b) =>
            Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        // ---- polygon helpers -----------------------------------------------------------------

        internal static bool PolygonContains(Point[] polygon, Point p)
        {
            var inside = false;
            for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
            {
                var a = polygon[i];
                var b = polygon[j];
                if (a.Y > p.Y != b.Y > p.Y && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
                    inside = !inside;
            }

            return inside;
        }

        /// <summary>Whether two convex polygons share any area (touching edges do not count).</summary>
        internal static bool PolygonsIntersect(Point[] a, Point[] b) => !HasSeparatingEdge(a, b) && !HasSeparatingEdge(b, a);

        private static bool HasSeparatingEdge(Point[] a, Point[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                var from = a[i];
                var to = a[(i + 1) % a.Length];
                double nx = to.Y - from.Y, ny = from.X - to.X;
                if (nx == 0 && ny == 0)
                    continue;

                double aMin = double.MaxValue, aMax = double.MinValue, bMin = double.MaxValue, bMax = double.MinValue;
                foreach (var p in a)
                {
                    var d = p.X * nx + p.Y * ny;
                    aMin = Math.Min(aMin, d);
                    aMax = Math.Max(aMax, d);
                }

                foreach (var p in b)
                {
                    var d = p.X * nx + p.Y * ny;
                    bMin = Math.Min(bMin, d);
                    bMax = Math.Max(bMax, d);
                }

                if (aMax <= bMin || bMax <= aMin)
                    return true;
            }

            return false;
        }
    }
}
