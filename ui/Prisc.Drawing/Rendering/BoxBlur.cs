using System;
using System.Threading.Tasks;

namespace Prisc.Drawing.Rendering
{
    /// <summary>CPU gaussian approximation for the obscure effect's Blur mode.</summary>
    internal static class BoxBlur
    {
        // below this many pixels the threads cost more than they save
        private const int ParallelPixels = 256 * 1024;

        // bytes of a row blurred together, so that a vertical pass still reads memory row by row
        private const int ColumnBlock = 256;

        /// <summary>
        /// 3 successive box blurs ≈ gaussian (standard boxesForGauss derivation), in place, over
        /// <paramref name="channels"/> interleaved 8-bit channels. Channels are blurred independently,
        /// which is only correct for premultiplied color. Samples outside the pixels repeat the
        /// nearest edge pixel, so an opaque image stays opaque up to its edge.
        /// </summary>
        internal static void Blur3(byte[] data, int w, int h, double sigma, int channels = 4)
        {
            var stride = w * channels;
            var tmp = new byte[stride * h];
            foreach (var size in BoxesForGauss(sigma, 3))
            {
                var r = (size - 1) / 2;
                if (r <= 0) continue;
                For(h, w * h, y => BlurRow(data, tmp, y * stride, w, r, channels));
                For((stride + ColumnBlock - 1) / ColumnBlock, w * h,
                    b => BlurColumns(tmp, data, b * ColumnBlock, Math.Min(ColumnBlock, stride - b * ColumnBlock), stride, h, r));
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

        private static void BlurRow(byte[] src, byte[] dst, int start, int w, int r, int channels)
        {
            var scale = Reciprocal(2 * r + 1);
            for (int c = 0; c < channels; c++)
            {
                var first = start + c;
                var last = first + (w - 1) * channels;

                // the window around x = -1, all of whose left half is the edge pixel
                var sum = src[first] * (r + 1);
                for (int k = 0; k < Math.Min(r, w); k++)
                    sum += src[first + k * channels];
                if (r > w)
                    sum += src[last] * (r - w);

                for (int x = 0; x < w; x++)
                {
                    sum += src[x + r < w ? first + (x + r) * channels : last];
                    sum -= src[x - r - 1 >= 0 ? first + (x - r - 1) * channels : first];
                    dst[first + x * channels] = (byte)(((ulong)sum * scale) >> 40);
                }
            }
        }

        // a block of columns at once: width is in bytes, and every byte is its own channel
        private static void BlurColumns(byte[] src, byte[] dst, int start, int width, int stride, int h, int r)
        {
            var scale = Reciprocal(2 * r + 1);
            Span<int> sums = stackalloc int[ColumnBlock];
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
