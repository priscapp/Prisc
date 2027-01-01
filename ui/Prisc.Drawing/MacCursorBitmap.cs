using System;
using System.Buffers.Binary;
using System.IO;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Prisc.Drawing
{
    /// <summary>
    /// A cursor image for Avalonia's macOS backend, which saves the bitmap of a cursor as a PNG and
    /// loads that into an NSImage. NSImage goes by the DPI in the PNG for the size in points, and
    /// Avalonia's encoder leaves it out, so there a bitmap is always one point per pixel and blurred
    /// on a Retina screen. This one saves as the PNG it was made from, with the DPI filled in. It is
    /// good for nothing else: it cannot be drawn.
    /// </summary>
    internal sealed class MacCursorBitmap : Bitmap
    {
        /// <param name="png">The image.</param>
        /// <param name="pixelsPerPoint">How many of its pixels go to a point, along each axis.</param>
        public MacCursorBitmap(ReadOnlySpan<byte> png, double pixelsPerPoint) : base(new PngImpl(png, pixelsPerPoint))
        { }

        private sealed class PngImpl : IBitmapImpl
        {
            private readonly byte[] _png;

            public PngImpl(ReadOnlySpan<byte> png, double pixelsPerPoint)
            {
                // IHDR comes first, and starts with these
                PixelSize = new PixelSize(BinaryPrimitives.ReadInt32BigEndian(png[16..]), BinaryPrimitives.ReadInt32BigEndian(png[20..]));
                _png = WithDpi(png, 72 * pixelsPerPoint);
            }

            public Vector Dpi => new Vector(96, 96);
            public PixelSize PixelSize { get; }
            public int Version => 1;
            public void Save(Stream stream, BitmapEncoderOptions options) => stream.Write(_png);
            public void Dispose() { }
        }

        /// <summary>The PNG with a pHYs chunk for <paramref name="dpi"/>, in place of any it had.</summary>
        internal static byte[] WithDpi(ReadOnlySpan<byte> png, double dpi)
        {
            const int signature = 8, overhead = 12; // a chunk is length, type, data, CRC

            using var result = new MemoryStream();
            result.Write(png[..signature]);
            for (int at = signature; at < png.Length;)
            {
                var chunk = png.Slice(at, BinaryPrimitives.ReadInt32BigEndian(png[at..]) + overhead);
                at += chunk.Length;

                var type = chunk.Slice(4, 4);
                if (!type.SequenceEqual("pHYs"u8))
                    result.Write(chunk);
                if (type.SequenceEqual("IHDR"u8)) // always first
                    result.Write(DpiChunk(dpi));
            }

            return result.ToArray();
        }

        private static byte[] DpiChunk(double dpi)
        {
            var chunk = new byte[21];
            uint perMetre = (uint)Math.Round(dpi / 0.0254);
            BinaryPrimitives.WriteInt32BigEndian(chunk, 9);
            "pHYs"u8.CopyTo(chunk.AsSpan(4));
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8), perMetre);
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(12), perMetre);
            chunk[16] = 1; // the unit is the metre
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(17), Crc32(chunk.AsSpan(4, 13)));
            return chunk;
        }

        private static uint Crc32(ReadOnlySpan<byte> data)
        {
            uint crc = uint.MaxValue;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int i = 0; i < 8; i++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
            return ~crc;
        }
    }
}
