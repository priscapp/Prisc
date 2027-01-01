using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;

namespace Prisc.Drawing.History
{
    /// <summary>
    /// Per-field-type capture/compare/diff behavior for the history delta engine (final-design
    /// §B.1). A codec must satisfy two contracts:
    /// <list type="number">
    /// <item><b>Capture</b> deep-copies mutable reference values (List&lt;Point&gt;,
    /// ObscuredShape[]) so a stored record can never be mutated through the live graphic, and is
    /// also used when writing a record back into a live instance for the same reason.</item>
    /// <item><b>AreEqual/EmitPaths</b> must agree EXACTLY with what
    /// <see cref="UndoManager.GetChangedNodes"/> reports over the serialized JSON — the change-set
    /// grammar drives the undo merge decision, and the JSON diff remains the DEBUG parity oracle.
    /// That is why doubles compare bitwise (the serializer's shortest-round-trip text is injective
    /// on bit patterns, so 0.0 vs -0.0 is a JSON-visible change) and why list/array codecs emit
    /// the same positional "item.N" (and nested member) paths as DiffChildren.</item>
    /// </list>
    /// </summary>
    internal interface IFieldCodec
    {
        /// <summary>Snapshot of a field value; deep-copies mutable reference types.</summary>
        object Capture(object value);

        /// <summary>True when the serialized JSON of both values would be identical.</summary>
        bool AreEqual(object before, object after);

        /// <summary>
        /// Adds the changed-path set for this field, rooted at <paramref name="prefix"/>
        /// ("root/Graphics/&lt;id&gt;/&lt;jsonName&gt;"), matching DiffChildren's grammar.
        /// </summary>
        void EmitPaths(string prefix, object before, object after, SortedSet<string> changes);
    }

    internal static class FieldCodec
    {
        private static readonly IFieldCodec _scalar = new ScalarCodec();
        private static readonly IFieldCodec _double = new DoubleCodec();
        private static readonly IFieldCodec _point = new PointCodec();
        private static readonly IFieldCodec _size = new SizeCodec();
        private static readonly IFieldCodec _rect = new RectCodec();
        private static readonly IFieldCodec _obscuredShapes = new ObscuredShapeArrayCodec();
        private static readonly IFieldCodec _imageEffects = new ImageEffectArrayCodec();
        private static readonly IFieldCodec _pathAnchors = new PathAnchorArrayCodec();
        private static readonly IFieldCodec _brushSamples = new BrushSampleArrayCodec();

        public static IFieldCodec ForType(Type fieldType)
        {
            if (fieldType == typeof(double)) return _double;
            if (fieldType == typeof(Point)) return _point;
            if (fieldType == typeof(Size)) return _size;
            if (fieldType == typeof(Rect)) return _rect;
            if (fieldType == typeof(GraphicImage.ObscuredShape[])) return _obscuredShapes;
            if (fieldType == typeof(ImageEffect[])) return _imageEffects;
            if (fieldType == typeof(PathAnchor[])) return _pathAnchors;
            if (fieldType == typeof(GraphicBrush.Sample[])) return _brushSamples;

            // every remaining persisted field type today (string, bool, int, Color, PixelRect,
            // font enums) serializes to a single leaf and has value/ordinal equality semantics.
            // A new mutable container type needs its own codec or history records would alias the
            // live value — fail loudly at map construction rather than corrupt silently.
            if (fieldType.IsArray ||
                (fieldType.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(fieldType) && fieldType != typeof(string)))
            {
                throw new InvalidOperationException(
                    $"No history field codec is registered for '{fieldType}'. Add one to FieldCodec.ForType " +
                    "(it must deep-copy on capture and reproduce the GetChangedNodes path grammar).");
            }

            return _scalar;
        }

        // bitwise: shortest-round-trip formatting is injective on non-NaN bit patterns, so this is
        // exactly "the serialized text differs" (unlike ==, which treats 0.0 and -0.0 as equal)
        internal static bool DoubleEquals(double a, double b) =>
            BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

        internal static bool PointEquals(Point a, Point b) =>
            DoubleEquals(a.X, b.X) && DoubleEquals(a.Y, b.Y);

        private sealed class ScalarCodec : IFieldCodec
        {
            public object Capture(object value) => value; // immutable (string/boxed value type)

            public bool AreEqual(object before, object after) => Equals(before, after);

            public void EmitPaths(string prefix, object before, object after, SortedSet<string> changes)
            {
                if (!AreEqual(before, after))
                    changes.Add(prefix);
            }
        }

        private sealed class DoubleCodec : IFieldCodec
        {
            public object Capture(object value) => value;

            public bool AreEqual(object before, object after) => DoubleEquals((double)before, (double)after);

            public void EmitPaths(string prefix, object before, object after, SortedSet<string> changes)
            {
                if (!AreEqual(before, after))
                    changes.Add(prefix);
            }
        }

        private sealed class PointCodec : IFieldCodec
        {
            public object Capture(object value) => value;

            public bool AreEqual(object before, object after) => PointEquals((Point)before, (Point)after);

            public void EmitPaths(string prefix, object before, object after, SortedSet<string> changes)
            {
                if (!AreEqual(before, after))
                    changes.Add(prefix);
            }
        }

        private sealed class SizeCodec : IFieldCodec
        {
            public object Capture(object value) => value;

            public bool AreEqual(object before, object after)
            {
                var a = (Size)before;
                var b = (Size)after;
                return DoubleEquals(a.Width, b.Width) && DoubleEquals(a.Height, b.Height);
            }

            public void EmitPaths(string prefix, object before, object after, SortedSet<string> changes)
            {
                if (!AreEqual(before, after))
                    changes.Add(prefix);
            }
        }

        private sealed class RectCodec : IFieldCodec
        {
            public object Capture(object value) => value;

            public bool AreEqual(object before, object after)
            {
                var a = (Rect)before;
                var b = (Rect)after;
                return DoubleEquals(a.X, b.X) && DoubleEquals(a.Y, b.Y) &&
                       DoubleEquals(a.Width, b.Width) && DoubleEquals(a.Height, b.Height);
            }

            public void EmitPaths(string prefix, object before, object after, SortedSet<string> changes)
            {
                if (!AreEqual(before, after))
                    changes.Add(prefix);
            }
        }

        /// <summary>
        /// GraphicImage._obscuredShapes. Each element serializes as an object (no "id" property →
        /// positional "item.N" key), so DiffChildren recurses per element into the record's
        /// serialized properties: P0..P3 ("x,y" leaves), BlurRadius and Mode (an enum string leaf).
        /// </summary>
        private sealed class ObscuredShapeArrayCodec : IFieldCodec
        {
            public object Capture(object value) =>
                value == null ? null : (GraphicImage.ObscuredShape[])((GraphicImage.ObscuredShape[])value).Clone();

            public bool AreEqual(object before, object after)
            {
                var b = (GraphicImage.ObscuredShape[])before;
                var a = (GraphicImage.ObscuredShape[])after;
                if (b == null || a == null) return ReferenceEquals(b, a);
                if (b.Length != a.Length) return false;
                for (int i = 0; i < b.Length; i++)
                    if (!ShapeEquals(b[i], a[i]))
                        return false;
                return true;
            }

            public void EmitPaths(string prefix, object before, object after, SortedSet<string> changes)
            {
                var b = (GraphicImage.ObscuredShape[])before;
                var a = (GraphicImage.ObscuredShape[])after;
                if (b == null || a == null)
                {
                    if (!ReferenceEquals(b, a))
                        changes.Add(prefix);
                    return;
                }

                int min = Math.Min(b.Length, a.Length);
                int max = Math.Max(b.Length, a.Length);
                for (int i = 0; i < min; i++)
                {
                    var itemPrefix = prefix + "/item." + i;
                    if (!PointEquals(b[i].P0, a[i].P0)) changes.Add(itemPrefix + "/P0");
                    if (!PointEquals(b[i].P1, a[i].P1)) changes.Add(itemPrefix + "/P1");
                    if (!PointEquals(b[i].P2, a[i].P2)) changes.Add(itemPrefix + "/P2");
                    if (!PointEquals(b[i].P3, a[i].P3)) changes.Add(itemPrefix + "/P3");
                    if (!DoubleEquals(b[i].BlurRadius, a[i].BlurRadius)) changes.Add(itemPrefix + "/BlurRadius");
                    if (b[i].Mode != a[i].Mode) changes.Add(itemPrefix + "/Mode");
                }

                for (int i = min; i < max; i++)
                    changes.Add(prefix + "/item." + i);
            }

            private static bool ShapeEquals(in GraphicImage.ObscuredShape x, in GraphicImage.ObscuredShape y) =>
                PointEquals(x.P0, y.P0) && PointEquals(x.P1, y.P1) && PointEquals(x.P2, y.P2) &&
                PointEquals(x.P3, y.P3) && DoubleEquals(x.BlurRadius, y.BlurRadius) && x.Mode == y.Mode;
        }

        /// <summary>
        /// GraphicImage._effects. Both the array and its elements are immutable, so a capture is the
        /// reference itself and comparing two versions of the list is mostly comparing references.
        /// Changed lists are diffed by the oracle's own code over their JSON, so a new effect kind
        /// needs nothing here.
        /// </summary>
        private sealed class ImageEffectArrayCodec : IFieldCodec
        {
            public object Capture(object value) => value;

            public bool AreEqual(object before, object after)
            {
                if (ReferenceEquals(before, after)) return true;
                if (before is not ImageEffect[] b || after is not ImageEffect[] a || b.Length != a.Length) return false;
                for (int i = 0; i < b.Length; i++)
                    if (!ReferenceEquals(b[i], a[i]))
                        return JsonNode.DeepEquals(ToJson(b), ToJson(a));
                return true;
            }

            public void EmitPaths(string prefix, object before, object after, SortedSet<string> changes)
            {
                if (AreEqual(before, after)) return;
                if (before == null || after == null)
                    changes.Add(prefix);
                else
                    UndoManager.DiffChildren(prefix, ToJson(before), ToJson(after), changes);
            }

            private static JsonNode ToJson(object effects) =>
                JsonSerializer.SerializeToNode((ImageEffect[])effects, GraphicsSerializer.Options);
        }

        /// <summary>
        /// GraphicPath._anchors. Same shape as the obscured shapes: each element is an object with
        /// no "id", so DiffChildren keys it positionally and recurses into P/In/Out ("x,y" leaves)
        /// and Smooth (a bool leaf).
        /// </summary>
        private sealed class PathAnchorArrayCodec : IFieldCodec
        {
            public object Capture(object value) =>
                value == null ? null : (PathAnchor[])((PathAnchor[])value).Clone();

            public bool AreEqual(object before, object after)
            {
                var b = (PathAnchor[])before;
                var a = (PathAnchor[])after;
                if (b == null || a == null) return ReferenceEquals(b, a);
                if (b.Length != a.Length) return false;
                for (int i = 0; i < b.Length; i++)
                    if (!AnchorEquals(b[i], a[i]))
                        return false;
                return true;
            }

            public void EmitPaths(string prefix, object before, object after, SortedSet<string> changes)
            {
                var b = (PathAnchor[])before;
                var a = (PathAnchor[])after;
                if (b == null || a == null)
                {
                    if (!ReferenceEquals(b, a))
                        changes.Add(prefix);
                    return;
                }

                int min = Math.Min(b.Length, a.Length);
                int max = Math.Max(b.Length, a.Length);
                for (int i = 0; i < min; i++)
                {
                    var itemPrefix = prefix + "/item." + i;
                    if (!PointEquals(b[i].P, a[i].P)) changes.Add(itemPrefix + "/P");
                    if (!PointEquals(b[i].In, a[i].In)) changes.Add(itemPrefix + "/In");
                    if (!PointEquals(b[i].Out, a[i].Out)) changes.Add(itemPrefix + "/Out");
                    if (b[i].Smooth != a[i].Smooth) changes.Add(itemPrefix + "/Smooth");
                }

                for (int i = min; i < max; i++)
                    changes.Add(prefix + "/item." + i);
            }

            private static bool AnchorEquals(in PathAnchor x, in PathAnchor y) =>
                PointEquals(x.P, y.P) && PointEquals(x.In, y.In) && PointEquals(x.Out, y.Out) && x.Smooth == y.Smooth;
        }

        /// <summary>
        /// GraphicBrush._samples. Each element is an object with no "id", keyed positionally,
        /// with P (an "x,y" leaf) and T (a double leaf).
        /// </summary>
        private sealed class BrushSampleArrayCodec : IFieldCodec
        {
            public object Capture(object value) =>
                value == null ? null : (GraphicBrush.Sample[])((GraphicBrush.Sample[])value).Clone();

            public bool AreEqual(object before, object after)
            {
                var b = (GraphicBrush.Sample[])before;
                var a = (GraphicBrush.Sample[])after;
                if (b == null || a == null) return ReferenceEquals(b, a);
                if (b.Length != a.Length) return false;
                for (int i = 0; i < b.Length; i++)
                    if (!SampleEquals(b[i], a[i]))
                        return false;
                return true;
            }

            public void EmitPaths(string prefix, object before, object after, SortedSet<string> changes)
            {
                var b = (GraphicBrush.Sample[])before;
                var a = (GraphicBrush.Sample[])after;
                if (b == null || a == null)
                {
                    if (!ReferenceEquals(b, a))
                        changes.Add(prefix);
                    return;
                }

                int min = Math.Min(b.Length, a.Length);
                int max = Math.Max(b.Length, a.Length);
                for (int i = 0; i < min; i++)
                {
                    var itemPrefix = prefix + "/item." + i;
                    if (!PointEquals(b[i].P, a[i].P)) changes.Add(itemPrefix + "/P");
                    if (!DoubleEquals(b[i].T, a[i].T)) changes.Add(itemPrefix + "/T");
                }

                for (int i = min; i < max; i++)
                    changes.Add(prefix + "/item." + i);
            }

            private static bool SampleEquals(in GraphicBrush.Sample x, in GraphicBrush.Sample y) =>
                PointEquals(x.P, y.P) && DoubleEquals(x.T, y.T);
        }
    }
}
