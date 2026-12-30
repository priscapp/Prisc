using System;
using System.Threading.Tasks;

namespace Prisc.Drawing.Rendering
{
    /// <summary>CPU gaussian approximation for the obscure effect's Blur mode.</summary>
    internal static class BoxBlur
    {
        // below this many pixels the threads cost more than they save
        private const int ParallelPixels = 256 * 1024;

        // columns blurred together, so that a vertical pass still reads memory row by row
        private const int ColumnBlock = 64;

        /// <summary>
        /// 3 successive box blurs ≈ gaussian (standard boxesForGauss derivation), in place, over
        /// 4 interleaved 8-bit channels. Channels are blurred independently, which is only correct
        /// for premultiplied color. Samples outside the pixels repeat the nearest edge pixel, so an
        /// opaque image stays opaque up to its edge.
        /// </summary>
        internal static void Blur3(byte[] data, int w, int h, double sigma)
        {
            var tmp = new byte[data.Length];
            foreach (var size in BoxesForGauss(sigma, 3))
            {
                var r = (size - 1) / 2;
                if (r <= 0) continue;
                For(h, w * h, y => BlurRow(data, tmp, y * w * 4, w, r));
                For((w + ColumnBlock - 1) / ColumnBlock, w * h,
                    b => BlurColumns(tmp, data, b * ColumnBlock * 4, Math.Min(ColumnBlock, w - b * ColumnBlock) * 4, w * 4, h, r));
            }
        }

        private static void For(int count, int pixels, Action<int> body)
        {
            if (pixels >= ParallelPixels)
                Parallel.For(0, count, body);
            else
                for (int i = 0; i < count; i++)
                    body(i);
        }

        private static int[] BoxesForGauss(double sigma, int n)
        {
            var wIdeal = Math.Sqrt(12 * sigma * sigma / n + 1);
            var wl = (int)Math.Floor(wIdeal);
            if (wl % 2 == 0) wl--;
            var wu = wl + 2;
            var mIdeal = (12 * sigma * sigma - n * (double)wl * wl - 4.0 * n * wl - 3.0 * n) / (-4.0 * wl - 4);
            var m = (int)Math.Round(mIdeal);
            var sizes = new int[n];
            for (int i = 0; i < n; i++)
                sizes[i] = i < m ? wl : wu;
            return sizes;
        }

        // sum / div as a multiply and shift, exact for sums up to 255 * div with div below 65536
        private static ulong Reciprocal(int div) => (1UL << 40) / (ulong)div + 1;

        private static void BlurRow(byte[] src, byte[] dst, int start, int w, int r)
        {
            var scale = Reciprocal(2 * r + 1);
            for (int c = 0; c < 4; c++)
            {
                var first = start + c;
                var last = first + (w - 1) * 4;

                // the window around x = -1, all of whose left half is the edge pixel
                var sum = src[first] * (r + 1);
                for (int k = 0; k < Math.Min(r, w); k++)
                    sum += src[first + k * 4];
                if (r > w)
                    sum += src[last] * (r - w);

                for (int x = 0; x < w; x++)
                {
                    sum += src[x + r < w ? first + (x + r) * 4 : last];
                    sum -= src[x - r - 1 >= 0 ? first + (x - r - 1) * 4 : first];
                    dst[first + x * 4] = (byte)(((ulong)sum * scale) >> 40);
                }
            }
        }

        // a block of columns at once: width is in bytes, and every byte is its own channel
        private static void BlurColumns(byte[] src, byte[] dst, int start, int width, int stride, int h, int r)
        {
            var scale = Reciprocal(2 * r + 1);
            Span<int> sums = stackalloc int[ColumnBlock * 4];
            sums = sums.Slice(0, width);

            var first = src.AsSpan(start, width);
            var last = src.AsSpan(start + (h - 1) * stride, width);
            for (int i = 0; i < width; i++)
                sums[i] = first[i] * (r + 1) + (r > h ? last[i] * (r - h) : 0);
            for (int k = 0; k < Math.Min(r, h); k++)
            {
                var row = src.AsSpan(start + k * stride, width);
                for (int i = 0; i < width; i++)
                    sums[i] += row[i];
            }

            for (int y = 0; y < h; y++)
            {
                var add = y + r < h ? src.AsSpan(start + (y + r) * stride, width) : last;
                var drop = y - r - 1 >= 0 ? src.AsSpan(start + (y - r - 1) * stride, width) : first;
                var to = dst.AsSpan(start + y * stride, width);
                for (int i = 0; i < width; i++)
                {
                    var sum = sums[i] + add[i] - drop[i];
                    sums[i] = sum;
                    to[i] = (byte)(((ulong)sum * scale) >> 40);
                }
            }
        }
    }
}
