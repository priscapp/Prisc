using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// Works out what a bucket fill covers: every pixel close enough to the clicked one, plus the
    /// soft edge around them. Text and shapes on a screenshot are antialiased, so the pixels next to
    /// the filled area are a mix of its color and another, and count for the share that is its own.
    /// </summary>
    internal static class FloodFill
    {
        // how far past the matched pixels a soft edge can reach
        private const int EdgeReach = 2;

        // how far away the full color of subpixel text is looked for
        private const int TextReach = 5;

        // how far a fill follows a gap between two letters, too narrow to hold a pixel that matches
        private const int GapReach = 12;

        // how far off the line between the two colors a pixel may be, relative to their distance,
        // and still be a plain mix of them
        private const double OnLineLimit = 0.1;

        // the most the share of a color changes from one subpixel to the next in subpixel text
        private const double SubpixelStep = 0.6;

        // the same for the step out of the background, which the contrast boost of a text renderer
        // stretches more than any other
        private const double FirstSubpixelStep = 0.75;

        /// <param name="pixels">Premultiplied BGRA, <paramref name="width"/> pixels per row.</param>
        /// <param name="bounds">The part of the image that may be filled.</param>
        /// <param name="tolerance">Largest difference in any channel, in percent.</param>
        /// <param name="contiguous">Only pixels connected to the seed, rather than all that match.</param>
        /// <returns>The covered rectangle and its coverage, or null when the seed is outside
        /// <paramref name="bounds"/>.</returns>
        public static FillMask Compute(byte[] pixels, int width, int height, PixelRect bounds, int seedX, int seedY,
                                       double tolerance, bool contiguous)
        {
            bounds = EffectSurface.Intersect(bounds, new PixelRect(0, 0, width, height));
            if (seedX < bounds.X || seedY < bounds.Y || seedX >= bounds.Right || seedY >= bounds.Bottom)
                return null;

            int w = bounds.Width, h = bounds.Height;
            var area = new Area(pixels, width * 4, bounds, (seedY * width + seedX) * 4);

            // 0 = no match, 1 = matches, 2 = filled
            var state = new byte[w * h];
            var limit = (int)Math.Round(Math.Clamp(tolerance, 0, 100) * 255 / 100);
            var match = (byte)(contiguous ? 1 : 2);
            Parallel.For(0, h, y =>
            {
                var i = y * w;
                var p = area.Offset(0, y);
                for (int x = 0; x < w; x++, i++, p += 4)
                    if (area.DistanceFromSeed(p) <= limit)
                        state[i] = match;
            });

            if (contiguous)
                FloodRegion(state, w, h, seedX - bounds.X, seedY - bounds.Y);

            var coverage = new byte[w * h];
            Parallel.For(0, h, y =>
            {
                for (int i = y * w, end = i + w; i < end; i++)
                    if (state[i] == 2)
                        coverage[i] = 255;
            });

            // the edge grows outward one ring at a time and never gets stronger, so it stops at a
            // solid line instead of reappearing on the far side of it
            var edge = new List<int>();
            for (int ring = 1; ring <= EdgeReach; ring++)
                GrowEdge(area, state, coverage, w, h, edge);
            FollowGaps(area, state, coverage, w, h, edge);

            return Trim(coverage, bounds);
        }

        private readonly struct Area
        {
            private readonly byte[] _pixels;
            private readonly int _stride;
            private readonly PixelRect _bounds;
            private readonly int _b, _g, _r, _a;

            public Area(byte[] pixels, int stride, PixelRect bounds, int seed)
            {
                _pixels = pixels;
                _stride = stride;
                _bounds = bounds;
                _b = pixels[seed];
                _g = pixels[seed + 1];
                _r = pixels[seed + 2];
                _a = pixels[seed + 3];
            }

            public int Offset(int x, int y) => (_bounds.Y + y) * _stride + (_bounds.X + x) * 4;

            public int DistanceFromSeed(int p)
            {
                var px = _pixels;
                return Math.Max(Math.Max(Math.Abs(px[p] - _b), Math.Abs(px[p + 1] - _g)),
                                Math.Max(Math.Abs(px[p + 2] - _r), Math.Abs(px[p + 3] - _a)));
            }

            private (int B, int G, int R, int A) FromSeed(int p) =>
                (_pixels[p] - _b, _pixels[p + 1] - _g, _pixels[p + 2] - _r, _pixels[p + 3] - _a);

            /// <summary>The share of the seed's color in a pixel, taking the farthest color nearby
            /// for the other one it is mixed with.</summary>
            public byte EdgeCoverage(int x, int y)
            {
                var p = FromSeed(Offset(x, y));
                var t = Farthest(x, y, EdgeReach);
                double tt = Dot(t, t);
                if (tt == 0)
                    return 255;

                var along = Dot(p, t) / tt;
                var offLine = Dot(p, p) - Dot(p, t) * along; // squared distance from the line
                if (offLine <= OnLineLimit * OnLineLimit * tt && along < 1)
                    return Share(along);

                // not a plain mix of the two: subpixel text, where each channel has a share of its
                // own, or something else with a color of its own, such as a thin border. Small text
                // reaches its full color in few places, so look further for it.
                return SubpixelCoverage(x, y);
            }

            /// <summary>The same for a pixel of subpixel text only; 0 for any other.</summary>
            public byte SubpixelCoverage(int x, int y)
            {
                var p = FromSeed(Offset(x, y));
                var t = Farthest(x, y, TextReach);
                if (IsSubpixelEdge(x, y, p, t, out var least))
                    return Share(least);

                // the thin strokes of small text are tinted throughout: take the color they would
                // have without the tint, but leave the strokes themselves alone
                var strongest = Math.Max(Math.Abs(t.R), Math.Max(Math.Abs(t.G), Math.Abs(t.B)));
                var weakest = Math.Min(Math.Abs(t.R), Math.Min(Math.Abs(t.G), Math.Abs(t.B)));
                if (weakest < 0.4 * strongest || Dot(p, t) > 0.8 * Dot(t, t))
                    return 0;
                t = (Math.Sign(t.B) * strongest, Math.Sign(t.G) * strongest, Math.Sign(t.R) * strongest, t.A);
                return IsSubpixelEdge(x, y, p, t, out least) ? Share(least) : (byte)0;
            }

            private (int B, int G, int R, int A) Farthest(int x, int y, int reach)
            {
                (int B, int G, int R, int A) far = default;
                double farDistance = 0;
                for (int ny = Math.Max(0, y - reach), endY = Math.Min(_bounds.Height - 1, y + reach); ny <= endY; ny++)
                {
                    for (int nx = Math.Max(0, x - reach), endX = Math.Min(_bounds.Width - 1, x + reach); nx <= endX; nx++)
                    {
                        // by length, not by channel: a subpixel text edge can be black in one
                        // channel and still light in another
                        var d = FromSeed(Offset(nx, ny));
                        var distance = Dot(d, d);
                        if (distance > farDistance)
                            (far, farDistance) = (d, distance);
                    }
                }

                return far;
            }

            private static double Dot((int B, int G, int R, int A) u, (int B, int G, int R, int A) v) =>
                u.B * v.B + u.G * v.G + u.R * v.R + u.A * v.A;

            private static byte Share(double other) => (byte)Math.Round(255 * (1 - Math.Clamp(other, 0, 1)));

            /// <summary>Whether a pixel is the edge of text drawn with subpixel antialiasing: each
            /// channel has a share of its own of the text's color <paramref name="t"/>, and as the
            /// text is blurred along the row of subpixels, the shares change gradually from one to the
            /// next, where a colored border jumps. Tried in both subpixel orders.</summary>
            /// <param name="least">The smallest share in any channel. A mask has one value per pixel,
            /// so some channel is always off: the smallest leaves no light fringe around the text, at
            /// the price of a little of its edge.</param>
            private bool IsSubpixelEdge(int x, int y, (int B, int G, int R, int A) p, (int B, int G, int R, int A) t, out double least)
            {
                least = 1;
                // a channel in which the two colors are alike says nothing about the shares
                if (Math.Min(Math.Abs(t.R), Math.Min(Math.Abs(t.G), Math.Abs(t.B))) < 24)
                    return false;

                (double R, double G, double B) Shares((int B, int G, int R, int A) c) =>
                    ((double)c.R / t.R, (double)c.G / t.G, (double)c.B / t.B);

                var own = Shares(p);
                least = Math.Min(own.R, Math.Min(own.G, own.B));
                // the same in every channel is a plain gray of its own, such as a border near the text
                if (Math.Max(own.R, Math.Max(own.G, own.B)) - least < 0.04 || least < -0.1)
                    return false;

                static bool Gradual(double u, double v) => Math.Abs(u - v) <= (Math.Min(u, v) < 0.05 ? FirstSubpixelStep : SubpixelStep);
                if (!Gradual(own.R, own.G) || !Gradual(own.G, own.B))
                    return false;

                var before = Shares(FromSeed(Offset(Math.Max(0, x - 1), y)));
                var after = Shares(FromSeed(Offset(Math.Min(_bounds.Width - 1, x + 1), y)));
                return Gradual(before.B, own.R) && Gradual(own.B, after.R)
                    || Gradual(before.R, own.B) && Gradual(own.R, after.B);
            }
        }

        private static void GrowEdge(Area area, byte[] state, byte[] coverage, int w, int h, List<int> edge)
        {
            var found = new List<(int Index, byte Coverage)>[h];
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    var i = y * w + x;
                    // a match that was not reached is a separate area of the same color
                    if (state[i] != 0)
                        continue;

                    var strongest = 0;
                    for (int ny = Math.Max(0, y - 1), endY = Math.Min(h - 1, y + 1); ny <= endY; ny++)
                        for (int nx = Math.Max(0, x - 1), endX = Math.Min(w - 1, x + 1); nx <= endX; nx++)
                            strongest = Math.Max(strongest, coverage[ny * w + nx]);
                    if (strongest == 0)
                        continue;

                    var own = Math.Min(area.EdgeCoverage(x, y), (byte)strongest);
                    (found[y] ??= new List<(int, byte)>()).Add((i, own));
                }
            });

            foreach (var row in found)
            {
                if (row == null) continue;
                foreach (var (i, c) in row)
                {
                    coverage[i] = c;
                    state[i] = 3; // measured, in case the next ring looks at it again
                    edge.Add(i);
                }
            }
        }

        /// <summary>Carries the fill on along gaps in subpixel text, such as the one in "ll", where
        /// every pixel is tinted by a letter and so none matches. Only pixels that are the seed's
        /// color in some channel are passed through, which no soft line or gradient is.</summary>
        private static void FollowGaps(Area area, byte[] state, byte[] coverage, int w, int h, List<int> edge)
        {
            const int open = 215;
            for (int step = 0; step < GapReach && edge.Count > 0; step++)
            {
                var next = new List<int>();
                foreach (var i in edge)
                {
                    if (coverage[i] < open)
                        continue;

                    int x = i % w, y = i / w;
                    for (int ny = Math.Max(0, y - 1), endY = Math.Min(h - 1, y + 1); ny <= endY; ny++)
                    {
                        for (int nx = Math.Max(0, x - 1), endX = Math.Min(w - 1, x + 1); nx <= endX; nx++)
                        {
                            var n = ny * w + nx;
                            if (state[n] != 0)
                                continue;

                            state[n] = 3;
                            coverage[n] = Math.Min(area.SubpixelCoverage(nx, ny), coverage[i]);
                            next.Add(n);
                        }
                    }
                }

                edge = next;
            }
        }

        /// <summary>Turns the 1s connected to a point (by their sides) into 2s; returns how many.</summary>
        internal static int FloodRegion(byte[] state, int w, int h, int x, int y)
        {
            var count = 0;
            var pending = new Stack<(int X, int Y)>();
            pending.Push((x, y));
            while (pending.Count > 0)
            {
                (x, y) = pending.Pop();
                var row = y * w;
                if (state[row + x] != 1)
                    continue;

                int left = x, right = x;
                while (left > 0 && state[row + left - 1] == 1) left--;
                while (right < w - 1 && state[row + right + 1] == 1) right++;
                state.AsSpan(row + left, right - left + 1).Fill(2);
                count += right - left + 1;

                if (y > 0) PushRuns(y - 1);
                if (y < h - 1) PushRuns(y + 1);

                void PushRuns(int ny)
                {
                    var next = state.AsSpan(ny * w, w);
                    for (int nx = left; nx <= right; nx++)
                        if (next[nx] == 1 && (nx == left || next[nx - 1] != 1))
                            pending.Push((nx, ny));
                }
            }

            return count;
        }

        private static FillMask Trim(byte[] coverage, PixelRect bounds)
        {
            int w = bounds.Width, h = bounds.Height;
            int x0 = w, y0 = h, x1 = -1, y1 = -1;
            for (int y = 0; y < h; y++)
            {
                var row = coverage.AsSpan(y * w, w);
                var first = row.IndexOfAnyExcept((byte)0);
                if (first < 0)
                    continue;
                x0 = Math.Min(x0, first);
                x1 = Math.Max(x1, row.LastIndexOfAnyExcept((byte)0));
                y0 = Math.Min(y0, y);
                y1 = y;
            }

            var region = new PixelRect(bounds.X + x0, bounds.Y + y0, x1 - x0 + 1, y1 - y0 + 1);
            if (region == bounds)
                return new FillMask(region, coverage);

            var trimmed = new byte[region.Width * region.Height];
            for (int y = 0; y < region.Height; y++)
                Buffer.BlockCopy(coverage, (y0 + y) * w + x0, trimmed, y * region.Width, region.Width);
            return new FillMask(region, trimmed);
        }
    }
}
