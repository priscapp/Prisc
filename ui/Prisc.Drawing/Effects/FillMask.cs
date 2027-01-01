using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using SkiaSharp;

namespace Prisc.Drawing.Effects
{
    /// <summary>The coverage of a bucket fill, 0 to 255 per pixel of <see cref="Region"/>. Stored
    /// as an 8-bit grayscale PNG.</summary>
    internal sealed class FillMask
    {
        // specks smaller than this (in pixels) are left out of the outline
        private const int MinOutlinedArea = 64;

        // past this many segments an outline is noise, and slow to draw
        private const int MaxOutlineSegments = 8000;

        private readonly byte[] _coverage;
        private IReadOnlyList<Point[]> _outline;

        /// <summary>In image pixels.</summary>
        public PixelRect Region { get; }

        public FillMask(PixelRect region, byte[] coverage)
        {
            Region = region;
            _coverage = coverage;
        }

        public int ByteSize => _coverage.Length;

        public byte this[int imageX, int imageY] =>
            imageX < Region.X || imageY < Region.Y || imageX >= Region.Right || imageY >= Region.Bottom
                ? (byte)0
                : _coverage[(imageY - Region.Y) * Region.Width + imageX - Region.X];

        public bool Contains(Point imagePoint) =>
            Region.ToRect().Contains(imagePoint) && this[(int)Math.Floor(imagePoint.X), (int)Math.Floor(imagePoint.Y)] >= 128;

        /// <summary>The coverage of <paramref name="area"/>, which may reach outside the mask, copied
        /// into <paramref name="target"/> or a new array.</summary>
        public byte[] CopyCoverage(PixelRect area, byte[] target = null)
        {
            var copy = target ?? new byte[area.Width * area.Height];
            if (target != null)
                Array.Clear(target, 0, area.Width * area.Height);
            var shared = EffectSurface.Intersect(area, Region);
            for (int y = shared.Y; y < shared.Bottom; y++)
                Buffer.BlockCopy(_coverage, (y - Region.Y) * Region.Width + shared.X - Region.X,
                                 copy, (y - area.Y) * area.Width + shared.X - area.X, shared.Width);
            return copy;
        }

        // ---- file ----------------------------------------------------------------------------

        private static SKImageInfo Info(PixelRect region) =>
            new SKImageInfo(region.Width, region.Height, SKColorType.Gray8, SKAlphaType.Opaque);

        /// <summary>Writes the mask under a temporary name first, so that the file is never seen
        /// half written.</summary>
        public void Save(string path)
        {
            var handle = GCHandle.Alloc(_coverage, GCHandleType.Pinned);
            try
            {
                using var pixmap = new SKPixmap(Info(Region), handle.AddrOfPinnedObject(), Region.Width);
                using var data = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.NoFilters, 3))
                                 ?? throw new IOException("The fill mask could not be encoded.");
                var temp = path + ".tmp";
                using (var file = File.Create(temp))
                    data.SaveTo(file);
                File.Move(temp, path, true);
            }
            finally
            {
                handle.Free();
            }
        }

        /// <summary>Null when the file is missing, unreadable, or not a mask of this region.</summary>
        public static FillMask Load(string path, PixelRect region)
        {
            try
            {
                using var codec = SKCodec.Create(path);
                if (codec == null || codec.Info.Width != region.Width || codec.Info.Height != region.Height)
                    return null;

                var coverage = new byte[region.Width * region.Height];
                var handle = GCHandle.Alloc(coverage, GCHandleType.Pinned);
                try
                {
                    return codec.GetPixels(Info(region), handle.AddrOfPinnedObject()) == SKCodecResult.Success
                        ? new FillMask(region, coverage)
                        : null;
                }
                finally
                {
                    handle.Free();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        // ---- outline -------------------------------------------------------------------------

        /// <summary>The outer edges of the filled areas, or the bounding box when that would be too
        /// intricate. Holes (the letters inside a filled background) are not outlined.</summary>
        public IReadOnlyList<Point[]> Outline => _outline ??= BuildOutline();

        private IReadOnlyList<Point[]> BuildOutline()
        {
            int w = Region.Width, h = Region.Height;
            var state = new byte[_coverage.Length];
            for (int i = 0; i < state.Length; i++)
                state[i] = _coverage[i] >= 128 ? (byte)1 : (byte)0;

            var loops = new List<Point[]>();
            var segments = 0;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (state[y * w + x] != 1 || FloodFill.FloodRegion(state, w, h, x, y) < MinOutlinedArea)
                        continue;

                    var loop = TraceEdge(state, w, h, x, y, MaxOutlineSegments - segments);
                    if (loop == null)
                        return new[] { BoundingBox() };
                    segments += loop.Length;
                    loops.Add(loop);
                }
            }

            return loops.Count > 0 ? loops : new[] { BoundingBox() };
        }

        private Point[] BoundingBox() => new[]
        {
            new Point(Region.X, Region.Y), new Point(Region.Right, Region.Y),
            new Point(Region.Right, Region.Bottom), new Point(Region.X, Region.Bottom),
        };

        // Walks the cracks between pixels with the filled side on the right, starting along the top
        // of the area's first pixel in reading order, which is always on the outer edge.
        private Point[] TraceEdge(byte[] state, int w, int h, int startX, int startY, int maxSegments)
        {
            bool Filled(int px, int py) => px >= 0 && py >= 0 && px < w && py < h && state[py * w + px] == 2;

            var points = new List<Point> { new Point(Region.X + startX, Region.Y + startY) };
            int x = startX + 1, y = startY, dx = 1, dy = 0;
            while (x != startX || y != startY)
            {
                // the two pixels ahead of this corner, on the left and right of the direction
                var right = Filled(x + (dx - dy - 1) / 2, y + (dy + dx - 1) / 2);
                var left = Filled(x + (dx + dy - 1) / 2, y + (dy - dx - 1) / 2);
                if (!right || left)
                {
                    if (points.Count == maxSegments)
                        return null;
                    points.Add(new Point(Region.X + x, Region.Y + y));
                    (dx, dy) = !right ? (-dy, dx) : (dy, -dx);
                }

                x += dx;
                y += dy;
            }

            return points.ToArray();
        }
    }

    /// <summary>
    /// Decoded fill masks, shared by every image that shows the same fill (undo and paste create
    /// new instances). Least recently used masks are dropped past a total size; they reload from
    /// their file.
    /// </summary>
    internal static class FillMaskCache
    {
        private const long Capacity = 128L << 20;

        private readonly record struct Key(string Path, long Stamp, PixelRect Region);

        private static readonly object _lock = new object();
        private static readonly LinkedList<(Key Key, FillMask Mask)> _recent = new LinkedList<(Key, FillMask)>(); // most recent first
        private static long _size;

        private static long GetStamp(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? file.LastWriteTimeUtc.Ticks ^ (file.Length << 1) : 0;
        }

        public static FillMask Get(string path, PixelRect region)
        {
            if (string.IsNullOrEmpty(path) || region.Width <= 0 || region.Height <= 0 ||
                (long)region.Width * region.Height > int.MaxValue / 4)
                return null;

            var key = new Key(path, GetStamp(path), region);
            if (key.Stamp == 0)
                return null;

            lock (_lock)
            {
                for (var node = _recent.First; node != null; node = node.Next)
                {
                    if (node.Value.Key != key) continue;
                    _recent.Remove(node);
                    _recent.AddFirst(node);
                    return node.Value.Mask;
                }
            }

            var mask = FillMask.Load(path, region);
            if (mask != null)
                Add(key, mask);
            return mask;
        }

        /// <summary>Saves a new mask and keeps it, so that it is not decoded right back.</summary>
        public static void Save(string path, FillMask mask)
        {
            mask.Save(path);
            Add(new Key(path, GetStamp(path), mask.Region), mask);
        }

        private static void Add(Key key, FillMask mask)
        {
            lock (_lock)
            {
                _recent.AddFirst((key, mask));
                _size += mask.ByteSize;
                while (_size > Capacity && _recent.Count > 1)
                {
                    _size -= _recent.Last.Value.Mask.ByteSize;
                    _recent.RemoveLast();
                }
            }
        }
    }
}
