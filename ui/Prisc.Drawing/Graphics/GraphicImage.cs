using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Rendering;

namespace Prisc.Drawing.Graphics
{
    [GraphicDesc("Image", Skills = Skill.Angle | Skill.Crop | Skill.Cursor | Skill.Radius)]
    public class GraphicImage : GraphicRectangle
    {
        public bool Editing => !_editingAnchor.IsEmptyRect();

        public bool HasCursor => !String.IsNullOrWhiteSpace(_cursorFilePath) && File.Exists(_cursorFilePath);

        public int BitmapPixelWidth
        {
            get
            {
                if (_imageSource == null) UpdateImageCache();
                return _imageSource.PixelSize.Width;
            }
        }

        public int BitmapPixelHeight
        {
            get
            {
                if (_imageSource == null) UpdateImageCache();
                return _imageSource.PixelSize.Height;
            }
        }

        public string BitmapFilePath
        {
            get => _bitmapFilePath;
            set
            {
                _imageSource = null;
                Set(ref _bitmapFilePath, value);
            }
        }

        public string CursorFilePath
        {
            get => _cursorFilePath;
            set
            {
                Set(ref _cursorFilePath, value);
                SetEffects(WithCursor(_effects));
            }
        }

        public PixelRect CursorPosition
        {
            get => _cursorPosition;
            set => Set(ref _cursorPosition, value);
        }

        public bool CursorVisible
        {
            get => _cursorVisible;
            set => Set(ref _cursorVisible, value);
        }

        public override bool IsSelected
        {
            get => base.IsSelected;
            set
            {
                base.IsSelected = value;
                if (value) return;
                EndCrop();
                SelectedEffectId = null;
            }
        }

        public PixelRect Crop
        {
            get => _crop;
            set => Set(ref _crop, value);
        }

        /// <summary>
        /// For an image the inherited <see cref="GraphicRectangle.CornerRadius"/> is read in
        /// <b>bitmap (crop) pixels</b>, not canvas units: it is seeded from the capturer's
        /// <c>CornerRadius</c> (the OS corner radius of the picked window, in pixels of the crop —
        /// CAPTURE_PROTOCOL.md §1.3), and a corner radius that is a property of the photographed
        /// window should keep rounding the same pixels however the graphic is stretched on the
        /// canvas. At draw time it is scaled by the render scale (drawn width ÷ crop width) and
        /// clamped like a rectangle's, then applied as a rounded clip around the drawn crop, so the
        /// corners are transparent on screen and in every export. The properties bar edits it
        /// through the same "Radius" spinner rectangles use; at the 1:1 scale a capture opens at
        /// the number shown is exactly the pixels being cut.
        /// </summary>
        /// <remarks>Returns the clip radius in canvas units for <paramref name="drawn"/>, or 0 when
        /// there is nothing to round.</remarks>
        internal double DrawnCornerRadius(Rect drawn, Rect crop)
        {
            if (CornerRadius <= 0 || crop.Width <= 0 || drawn.Width <= 0)
                return 0;
            // the horizontal scale is the one the width-based radius travels with; the crop's
            // aspect is preserved on load and a user stretch changes both axes the same way in
            // the common (corner-handle) case — the clamp below covers the rest
            var scaled = CornerRadius * (drawn.Width / crop.Width);
            return Math.Max(0, Math.Min(scaled, Math.Min(drawn.Width, drawn.Height) / 2));
        }

        public int FlipX
        {
            get => _scaleX;
            set => Set(ref _scaleX, value);
        }

        public int FlipY
        {
            get => _scaleY;
            set => Set(ref _scaleY, value);
        }

        public Size OriginalSize
        {
            get => _originalSize;
            set => Set(ref _originalSize, value);
        }

        /// <summary>The effects applied to this image's pixels, bottom to top.</summary>
        public IReadOnlyList<ImageEffect> Effects => _effects;

        /// <summary>The effect selected within this image, or null. While there is one the image
        /// stays selected but shows no handles of its own.</summary>
        public ImageEffect SelectedEffect => FindEffect(_selectedEffectId);

        internal string SelectedEffectId
        {
            get => SelectedEffect == null ? null : _selectedEffectId;
            set
            {
                if (value == null) _compositor.DropBelow();
                Set(ref _selectedEffectId, value, nameof(SelectedEffect));
            }
        }

        /// <summary>For the undo engine, which raises (or not) by itself.</summary>
        internal void ResetEffectSelection()
        {
            _compositor.DropBelow();
            _selectedEffectId = null;
        }

        internal override bool ShowsHandles => base.ShowsHandles && SelectedEffect == null;

        /// <summary>The obscured areas alone, in the form saved for older versions (see
        /// <see cref="BuildLegacyShapes"/>). Setting it replaces them, keeping the other effects and
        /// everyone's place in the order.</summary>
        public ObscuredShape[] ObscuredShapes
        {
            get => _obscuredShapes;
            set
            {
                var shapes = new Queue<ObscuredShape>(value ?? Array.Empty<ObscuredShape>());
                var effects = new List<ImageEffect>();
                foreach (var effect in _effects)
                {
                    if (effect is not ObscureEffect obscure)
                        effects.Add(effect);
                    else if (shapes.TryDequeue(out var shape))
                        effects.Add(obscure.WithShape(shape));
                }

                effects.AddRange(shapes.Select(ObscureEffect.FromShape));
                SetEffects(effects.ToArray());
            }
        }

        /// <summary><paramref name="Mode"/> is optional and defaults to
        /// <see cref="ObscureMode.Mosaic"/>: shapes persisted before the mode existed carry no
        /// "Mode" property, and the serializer leaves absent members at their default.</summary>
        public record struct ObscuredShape(Point P0, Point P1, Point P2, Point P3, double BlurRadius,
                                           ObscureMode Mode = ObscureMode.Mosaic);

        private string _cursorFilePath;
        private PixelRect _cursorPosition;
        private bool _cursorVisible;
        private string _bitmapFilePath;
        private int _scaleX = 1;
        private int _scaleY = 1;
        private PixelRect _crop;
        private Size _originalSize;
        private ObscuredShape[] _obscuredShapes = new ObscuredShape[0]; // derived from _effects
        private ImageEffect[] _effects; // never changed in place; null only while deserializing

        /// <summary>The decoded source bitmap (exposed for tests of the shared decode cache).</summary>
        internal Bitmap ImageSource
        {
            get
            {
                if (_imageSource == null) UpdateImageCache();
                return _imageSource;
            }
        }

        // not persisted by GraphicsSerializer
        [Transient] private Bitmap _imageSource;
        [Transient] private readonly EffectCompositor _compositor = new EffectCompositor();
        [Transient] private string _selectedEffectId;
        [Transient] private Rect _editingAnchor;
        // geometry on entering crop mode, put back when the crop is cancelled (see EndCrop)
        [Transient] private (double Left, double Top, double Right, double Bottom, Point Center) _editingRestore;
        // sub-unit remainder carried between Move calls so pixel-snapping can't drift (see Move)
        [Transient] private double _moveRemainderX;
        [Transient] private double _moveRemainderY;
        [Transient] private DrawingCanvas _editingCanvas;

        protected GraphicImage()
        { }

        public GraphicImage(string imageFilePath, Size imageSize)
            : this(imageFilePath, new Rect(new Point(0, 0), imageSize), new PixelRect())
        { }

        public GraphicImage(string imageFilePath, Rect displayRect, PixelRect crop, double angle = 0, int flipX = 1, int flipY = 1,
                            string cursorFilePath = default, PixelRect cursorPosition = default, bool cursorVisible = false)
            : this(imageFilePath, displayRect, crop, angle, flipX, flipY, displayRect.Size, cursorFilePath, cursorPosition, cursorVisible)
        { }

        protected GraphicImage(string imageFilePath, Rect displayRect, PixelRect crop, double angle, int flipX, int flipY,
                               Size originalSize, string cursorFilePath, PixelRect cursorPosition, bool cursorVisible)
            : base(Colors.Transparent, 0, displayRect, angle, false)
        {
            _bitmapFilePath = imageFilePath;
            _cursorFilePath = cursorFilePath;
            _cursorPosition = cursorPosition;
            _cursorVisible = cursorVisible;
            _originalSize = originalSize;
            _crop = crop;
            _scaleX = flipX;
            _scaleY = flipY;
            _effects = WithCursor(Array.Empty<ImageEffect>());
        }

        // PORT NOTE (aspect map entry): images have no shadow. The bitmap and cursor paths change the
        // pixels, and effects change them within the same bounds; crop/flip change the displayed pixels
        // but not the artwork bounds rectangle, so they map to Bounds (conservative recompute) only.
        internal override void DeclarePropertyEffects(Dictionary<string, InvalidationAspects> map)
        {
            base.DeclarePropertyEffects(map);
            const InvalidationAspects sourceAspects = InvalidationAspects.Bounds | InvalidationAspects.ImageCache;
            map[nameof(BitmapFilePath)] = sourceAspects;
            map[nameof(CursorFilePath)] = sourceAspects;
            map[nameof(CursorPosition)] = sourceAspects;
            map[nameof(CursorVisible)] = sourceAspects;
            map[nameof(Effects)] = InvalidationAspects.ImageCache;
            map[nameof(SelectedEffect)] = InvalidationAspects.None;
            map[nameof(Crop)] = InvalidationAspects.Bounds;
            map[nameof(FlipX)] = InvalidationAspects.Bounds;
            map[nameof(FlipY)] = InvalidationAspects.Bounds;
        }

        // The history engine writes restored values straight into fields (no setter side-effects
        // fire), so re-null the decoded source here, but only when the file it came from changed, so
        // undoing a resize does not force a PNG re-decode. The compositor compares what it was built
        // from on every draw, so it needs no telling.
        internal override void OnFieldsRestored(IReadOnlyCollection<string> changedJsonNames)
        {
            if (changedJsonNames.Contains("bitmapFilePath"))
                _imageSource = null;

            base.OnFieldsRestored(changedJsonNames); // nuke the derived bounds/geometry sidecar
        }

        // Retained-instance trim (deleted graphics kept by the history engine): drop the decoded
        // bitmaps so a retained 4K screenshot costs a field record, not 33 MB. Reload is cheap via
        // the decode LRU if the graphic is ever re-inserted.
        internal override void TrimTransientCaches()
        {
            _imageSource = null;
            _compositor.Clear();
            base.TrimTransientCaches();
        }

        internal override void Draw(DrawingContext ctx, DpiScale uiscale)
        {
            if (_imageSource == null) UpdateImageCache();

            if (Editing)
            {
                var whole = new Rect(_imageSource.Size);
                DrawTransformed(
                    ctx,
                    c =>
                    {
                        using (c.PushOpacity(0.5))
                            DrawImagePixels(c, whole, _editingAnchor);
                        using (c.PushClip(UnrotatedBounds))
                            DrawImagePixels(c, whole, _editingAnchor);
                    },
                    c => DrawTrackers(c, uiscale));
            }
            else
            {
                Action<DrawingContext> trackers = ShowsHandles ? (c => DrawTrackers(c, uiscale)) : null;
                DrawTransformed(ctx, DrawImageBody, trackers);
            }
        }

        internal override void DrawObject(DrawingContext drawingContext)
        {
            if (_imageSource == null) UpdateImageCache();

            DrawTransformed(drawingContext, DrawImageBody);
        }

        internal override void DrawHoverOutline(DrawingContext ctx, IPen pen)
        {
            Rect r = UnrotatedBounds;
            var radius = _imageSource == null ? 0 : DrawnCornerRadius(r, Crop.IsEmptyRect() ? new Rect(_imageSource.Size) : Crop.ToRect());
            DrawTransformed(ctx, c => c.DrawRectangle(null, pen, r, radius, radius));
        }

        private void DrawImageBody(DrawingContext ctx)
        {
            // decision #21: CroppedBitmap → DrawImage with the crop as the source rect.
            Rect r = UnrotatedBounds;
            Rect src = Crop.IsEmptyRect() ? new Rect(_imageSource.Size) : Crop.ToRect();

            // A rounded image (a picked window's corner radius, or one the user set) is the same
            // blit under a rounded clip — the corners stay transparent rather than showing the
            // pixels that sat behind the window, on screen and in DrawObject's export alike. The
            // clip is pushed inside the rotate/flip transforms the body runs under, so it follows
            // them for free. No clip at all for 0: the plain path stays byte-identical.
            var radius = DrawnCornerRadius(r, src);
            if (radius > 0)
            {
                using (ctx.PushClip(new RoundedRect(r, radius)))
                    DrawImagePixels(ctx, src, r);
            }
            else
            {
                DrawImagePixels(ctx, src, r);
            }
        }

        private void DrawImagePixels(DrawingContext ctx, Rect src, Rect r)
        {
            var pixels = GetComposite();
            if (pixels != null)
                ctx.DrawImage(pixels, src, r);
            else
                ctx.DrawRectangle(Brushes.Black, null, r);
        }

        /// <summary>The image with its effects applied, or null when that failed and drawing the
        /// image without them would expose an obscured area.</summary>
        internal Bitmap GetComposite() =>
            _compositor.Get(this, ImageSource, _effects, Array.FindIndex(_effects, e => e.Id == _selectedEffectId));

        // Transform-scoping rule (§2.1): order rotate → flip → temp-mirror; body runs inside all three,
        // trackers run inside the rotation scope only. All pushes are using-scoped (decision #27).
        private void DrawTransformed(DrawingContext ctx, Action<DrawingContext> body, Action<DrawingContext> trackers = null)
        {
            var centerPt = CenterOfRotation;

            using (ctx.PushTransform(MatrixHelper.Rotation(Angle, centerPt)))
            {
                using (ctx.PushTransform(MatrixHelper.ScaleAt(_scaleX, _scaleY, centerPt)))
                {
                    // push any current/unrealized resizing/rendering transform
                    if (Right <= Left || Bottom <= Top)
                    {
                        using (ctx.PushTransform(MatrixHelper.ScaleAt(Right <= Left ? -1 : 1, Bottom <= Top ? -1 : 1, centerPt)))
                            body(ctx);
                    }
                    else
                    {
                        body(ctx);
                    }
                }

                trackers?.Invoke(ctx);
            }
        }

        protected override Rect GetHandleRectangle(int handleNumber, DpiScale uiscale)
        {
            if (!Editing) return base.GetHandleRectangle(handleNumber, uiscale);

            double longEdge = 30 * uiscale.DpiScaleX;
            double longEdgeHalf = longEdge / 2;
            double shortEdge = 6 * uiscale.DpiScaleX;
            var pt = GetHandle(handleNumber, uiscale);

            return handleNumber switch
            {
                1 => new Rect(pt, new Point(pt.X + longEdge, pt.Y + longEdge)),
                2 => new Rect(pt.X - longEdgeHalf, pt.Y, longEdge, shortEdge),
                3 => new Rect(pt.X - longEdge, pt.Y, longEdge, longEdge),
                4 => new Rect(pt.X - shortEdge, pt.Y - longEdgeHalf, shortEdge, longEdge),
                5 => new Rect(new Point(pt.X - longEdge, pt.Y - longEdge), pt),
                6 => new Rect(pt.X - longEdgeHalf, pt.Y - shortEdge, longEdge, shortEdge),
                7 => new Rect(pt.X, pt.Y - longEdge, longEdge, longEdge),
                8 => new Rect(pt.X, pt.Y - longEdgeHalf, shortEdge, longEdge),
                9 => new Rect(0, 0, 0, 0),
                _ => base.GetHandleRectangle(handleNumber, uiscale),
            };
        }

        protected override void DrawSingleTracker(DrawingContext drawingContext, int handleNum, DpiScale uiscale)
        {
            if (!Editing)
            {
                base.DrawSingleTracker(drawingContext, handleNum, uiscale);
                return;
            }

            // crop brackets: 30 (long edge) / 6 (short edge) / 2 (buffer) × uiscale
            double edge = 6 * uiscale.DpiScaleX;
            double buffer = 2 * uiscale.DpiScaleX;

            var o = UnrotatedBounds;
            var r = o.Inflate(-edge);

            using (drawingContext.PushGeometryClip(
                       new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(o), new RectangleGeometry(r))))
                drawingContext.DrawRectangle(Brushes.White, null, GetHandleRectangle(handleNum, uiscale));

            r = r.Inflate(buffer);
            using (drawingContext.PushGeometryClip(
                       new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(o), new RectangleGeometry(r))))
                drawingContext.DrawRectangle(HandleBrush, null, GetHandleRectangle(handleNum, uiscale));
        }

        internal override void MoveHandleTo(Point point, int handleNumber)
        {
            base.MoveHandleTo(point, handleNumber);

            if (Editing)
            {
                Left = Math.Max(Left, _editingAnchor.Left);
                Top = Math.Max(Top, _editingAnchor.Top);
                Right = Math.Min(Right, _editingAnchor.Right);
                Bottom = Math.Min(Bottom, _editingAnchor.Bottom);
            }
        }

        internal override void Move(double deltaX, double deltaY)
        {
            if (Editing)
            {
                // decision #29: Matrix.Rotate + Transform(Vector) → transform by Matrix.CreateRotation.
                // (Avalonia has no Vector*Matrix operator; Point*Matrix is identical here since a pure
                // rotation matrix carries no translation.)
                var vector = new Point(deltaX, deltaY) * Matrix.CreateRotation(Matrix.ToRadians(-Angle));

                var centerPt = CenterOfRotation;
                base.Move(vector.X, vector.Y);

                Left = Math.Max(Left, _editingAnchor.Left);
                Top = Math.Max(Top, _editingAnchor.Top);
                Right = Math.Min(Right, _editingAnchor.Right);
                Bottom = Math.Min(Bottom, _editingAnchor.Bottom);
                CenterOfRotation = centerPt;
            }
            else
            {
                // Keep raster content pixel aligned. A body drag arrives as a fractional
                // logical-unit delta, and unlike a vector graphic an image is blitted rather than
                // re-rasterized: land it on a fractional origin and the sampler resamples every
                // pixel, which reads as a blurry screenshot with a half-transparent edge row — on
                // screen and in anything exported from the canvas.
                //
                // Move is called with INCREMENTAL deltas, so the rounding residual has to be carried
                // forward explicitly. Rounding each delta in isolation discards it, and since the
                // discarded part is a signed quantity that nothing ever repays, the image separates
                // from the cursor without bound: at 150% DPI a 0.667-unit step rounds to 1 every
                // event (the image outruns the pointer by half), and at zoom 2 a steady 0.5-unit
                // step rounds to even — i.e. to zero — every event, freezing the image completely.
                // Carrying the residual keeps the quantized position within half a unit of the
                // intended one forever. Nudges (already integral) are unaffected either way.
                var targetX = Left + deltaX + _moveRemainderX;
                var targetY = Top + deltaY + _moveRemainderY;

                var appliedX = Math.Round(targetX) - Left;
                var appliedY = Math.Round(targetY) - Top;

                _moveRemainderX = targetX - (Left + appliedX);
                _moveRemainderY = targetY - (Top + appliedY);

                base.Move(appliedX, appliedY);
            }
        }

        /// <summary>A double-click: finishes an open crop, or picks the effect under the pointer.
        /// On bare image it does nothing.</summary>
        internal override void Activate(DrawingCanvas canvas, Point point)
        {
            if (Editing)
                EndCrop();
            else if (canvas.Tool == ToolType.Pointer && HitTestEffect(point) is { } effect)
                canvas.SelectEffect(this, effect.Id);
        }

        /// <summary>The crop button: enters crop mode, or finishes it.</summary>
        internal override void Activate(DrawingCanvas canvas)
        {
            if (Editing)
            {
                EndCrop();
                return;
            }

            SelectedEffectId = null;
            _editingAnchor = GetExtendedImageRect();
            _editingRestore = (Left, Top, Right, Bottom, CenterOfRotation);
            _editingCanvas = canvas;

            OnPropertyChanged(nameof(Editing));
        }

        /// <summary>Leaves crop mode. Committing turns the adjusted bounds into the new crop;
        /// cancelling puts the bounds back as they were when crop mode was entered. Either way a
        /// history step is offered once crop mode has closed: the canvas records no steps while
        /// a crop is open, so a commit is the whole crop as one step, and a cancel is a no-op
        /// the undo manager drops.</summary>
        internal void EndCrop(bool commit = true)
        {
            if (!Editing) return;

            if (!commit)
            {
                (Left, Top, Right, Bottom, CenterOfRotation) = _editingRestore;
                FinishCrop();
                return;
            }

            var renderW = Right - Left;
            var renderH = Bottom - Top;
            var scaleX = BitmapPixelWidth / _editingAnchor.Width;
            var scaleY = BitmapPixelHeight / _editingAnchor.Height;

            var x = (Left - _editingAnchor.Left) * scaleX;
            var y = (Top - _editingAnchor.Top) * scaleY;
            var w = renderW * scaleX;
            var h = renderH * scaleY;

            Crop = new PixelRect((int)x, (int)y, (int)w, (int)h);
            FinishCrop();
        }

        private void FinishCrop()
        {
            // close crop mode before committing: DrawingCanvas.AddCommandToHistory ignores
            // commits while a crop is open
            var canvas = _editingCanvas;
            _editingAnchor = default;
            _editingRestore = default;
            _editingCanvas = null;

            OnPropertyChanged(nameof(Editing));
            canvas?.AddCommandToHistory(false);
        }

        /// <summary>Drop the carried sub-unit rounding residual at the end of a drag — it belongs to
        /// the gesture that produced it. Without this the next drag's first step would pop by up to
        /// half a unit. Normalize covers the geometry-rewrite paths (undo/redo, restore, resize);
        /// this covers a plain body move, which is the only gesture that actually builds residue and
        /// the one path that never calls Normalize.</summary>
        internal override void OnGestureCompleted()
        {
            _moveRemainderX = 0;
            _moveRemainderY = 0;
        }

        internal override void Normalize()
        {
            _moveRemainderX = 0;
            _moveRemainderY = 0;

            if (Editing) return;
            if (Right <= Left) _scaleX /= -1;
            if (Bottom <= Top) _scaleY /= -1;
            base.Normalize();
        }

        // ====================================================================
        // Effects
        // ====================================================================

        internal ImageEffect FindEffect(string id) => id == null ? null : Array.Find(_effects, e => e.Id == id);

        // every change to the list goes through here
        private void SetEffects(ImageEffect[] effects)
        {
            if (ReferenceEquals(effects, _effects))
                return;

            _effects = effects;
            _obscuredShapes = BuildLegacyShapes(effects);
            if (SelectedEffect == null)
                SelectedEffectId = null;
            OnPropertyChanged(nameof(Effects));
        }

        /// <summary>
        /// The obscured areas in the shape versions before effects existed read and write. Such a
        /// version ignores the effect list, and this field alone decides what it hides.
        ///
        /// Hidden obscures are included. Those versions have no way to hide one, so the choice is
        /// between showing an area the user has marked as private and obscuring one they switched
        /// off, and only the first can do harm. If such a version saves the session, the obscure
        /// comes back visible.
        /// </summary>
        private static ObscuredShape[] BuildLegacyShapes(ImageEffect[] effects) =>
            effects.OfType<ObscureEffect>().Select(o => o.ToShape()).ToArray();

        // an image with a cursor file has one cursor effect, at the bottom unless it was moved. Goes
        // by the path rather than the file so that a saved list always loads back the same.
        private ImageEffect[] WithCursor(ImageEffect[] effects)
        {
            var has = Array.Exists(effects, e => e is CursorEffect);
            if (String.IsNullOrEmpty(_cursorFilePath))
                return has ? Array.FindAll(effects, e => e is not CursorEffect) : effects;
            return has ? effects : effects.Prepend(new CursorEffect()).ToArray();
        }

        // Sessions from before effects have only the obscured shapes. The ids made up here have to
        // be the same on every load: the undo history is accepted only if replaying it gives exactly
        // the document that was loaded.
        internal override void OnDeserialized()
        {
            var shapes = _obscuredShapes ?? Array.Empty<ObscuredShape>();
            var effects = new List<ImageEffect>(_effects ?? Array.Empty<ImageEffect>());

            // a list that could not be read completely may have lost an obscure; the legacy field
            // still knows about it. One it does not account for leaves the image blacked out.
            if (_effects == null || effects.Any(e => e is UnknownEffect))
            {
                var known = effects.OfType<ObscureEffect>().Select(o => o.ToShape()).ToArray();
                for (int i = 0; i < shapes.Length; i++)
                    if (!known.Contains(shapes[i]))
                        effects.Add(ObscureEffect.FromShape(shapes[i]) with { Id = "legacy-" + (i + 1) });

                // by count, so that two obscures over the same area still count as two
                var unclaimed = shapes.ToList();
                foreach (var shape in known)
                    unclaimed.Remove(shape);
                for (int i = 0, left = unclaimed.Count; i < effects.Count && left > 0; i++)
                {
                    if (effects[i] is UnknownEffect { FailsClosed: true } lost)
                    {
                        effects[i] = lost with { Recovered = true };
                        left--;
                    }
                }
            }

            _effects = WithCursor(WithUniqueIds(effects));
            _obscuredShapes = BuildLegacyShapes(_effects);
        }

        private static ImageEffect[] WithUniqueIds(List<ImageEffect> effects)
        {
            // "item.N" is how the undo diff names an element that has no id
            var used = new HashSet<string>(StringComparer.Ordinal) { CursorEffect.CursorId };
            var result = new List<ImageEffect>(effects.Count);
            foreach (var effect in effects)
            {
                if (effect is CursorEffect)
                {
                    if (!result.Exists(e => e is CursorEffect))
                        result.Add(effect.Id == CursorEffect.CursorId ? effect : effect with { Id = CursorEffect.CursorId });
                    continue;
                }

                var id = String.IsNullOrEmpty(effect.Id) || effect.Id.StartsWith("item.", StringComparison.Ordinal) ? "effect" : effect.Id;
                var unique = id;
                for (int n = 2; !used.Add(unique); n++)
                    unique = id + "-" + n;
                result.Add(unique == effect.Id ? effect : effect with { Id = unique });
            }

            return result.ToArray();
        }

        /// <summary>Adds an effect on top of the others.</summary>
        internal void AddEffect(ImageEffect effect) => SetEffects(_effects.Append(effect).ToArray());

        /// <summary>Puts an edited effect in the place of the one with its id.</summary>
        internal void ReplaceEffect(ImageEffect effect)
        {
            var index = Array.FindIndex(_effects, e => e.Id == effect.Id);
            if (index < 0 || _effects[index].Equals(effect))
                return;

            var effects = (ImageEffect[])_effects.Clone();
            effects[index] = effect;
            SetEffects(effects);
        }

        internal void RemoveEffect(string id)
        {
            if (FindEffect(id) != null)
                SetEffects(Array.FindAll(_effects, e => e.Id != id));
        }

        /// <summary>Moves an effect so that it ends up at <paramref name="index"/>, counted from the
        /// bottom.</summary>
        internal void MoveEffect(string id, int index)
        {
            var effects = _effects.ToList();
            var from = effects.FindIndex(e => e.Id == id);
            index = Math.Clamp(index, 0, effects.Count - 1);
            if (from < 0 || from == index)
                return;

            var effect = effects[from];
            effects.RemoveAt(from);
            effects.Insert(index, effect);
            SetEffects(effects.ToArray());
        }

        /// <summary>The part of the bitmap that the crop shows.</summary>
        private PixelRect VisiblePixels
        {
            get
            {
                var whole = new PixelRect(0, 0, BitmapPixelWidth, BitmapPixelHeight);
                return Crop.IsEmptyRect() ? whole : EffectSurface.Intersect(Crop, whole);
            }
        }

        /// <summary>Moves an effect to where <paramref name="start"/> is, shifted by an offset in
        /// image pixels. Its center stays on the visible part of the image, so that it cannot be
        /// dragged to where only the layers panel could reach it. One that is already outside (the
        /// area was drawn from there, or cropped away) stays put, and can only be moved closer.</summary>
        internal void MoveQuadEffect(string id, EffectQuad start, Vector offset)
        {
            if (FindEffect(id) is not IQuadEffect effect)
                return;

            var center = start.At(0.5, 0.5);
            var visible = VisiblePixels.ToRect();
            var dx = Math.Clamp(center.X + offset.X, Math.Min(visible.X, center.X), Math.Max(visible.Right, center.X)) - center.X;
            var dy = Math.Clamp(center.Y + offset.Y, Math.Min(visible.Y, center.Y), Math.Max(visible.Bottom, center.Y)) - center.Y;
            ReplaceEffect(effect.WithQuad(start.Offset(dx, dy)));
        }

        /// <summary>Resizes an effect by dragging a handle of <paramref name="start"/>, the quad it had
        /// when the drag began. Ignored while that would leave none of it on the visible part of
        /// the image.</summary>
        internal void ResizeQuadEffect(string id, EffectQuad start, int handle, Point imagePoint, bool lockAspect)
        {
            if (FindEffect(id) is not IQuadEffect effect)
                return;

            var visible = VisiblePixels.ToRect();
            var quad = start.Resize(handle, imagePoint, lockAspect);
            if (EffectQuad.PolygonsIntersect(quad.ToPoints(), new[] { visible.TopLeft, visible.TopRight, visible.BottomRight, visible.BottomLeft }))
                ReplaceEffect(effect.WithQuad(quad));
        }

        /// <summary>The topmost visible effect at a point on the canvas, or null.</summary>
        internal ImageEffect HitTestEffect(Point canvasPoint)
        {
            if (!Contains(canvasPoint))
                return null;

            var p = CanvasToImage(canvasPoint);
            return Array.FindLast(_effects, e => e is IRegionEffect region && e.IsVisible(this) && region.HitTest(this, p));
        }

        /// <summary>The outline of an effect in canvas space, or null if it has none. Loops may
        /// reach outside the part of the image that the crop shows.</summary>
        internal Geometry GetEffectOutline(ImageEffect effect)
        {
            var loops = (effect as IRegionEffect)?.GetOutline(this);
            if (loops == null || loops.Count == 0)
                return null;

            var toCanvas = ImageToCanvasMatrix;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                foreach (var loop in loops)
                {
                    ctx.BeginFigure(loop[0].Transform(toCanvas), true);
                    for (int i = 1; i < loop.Length; i++)
                        ctx.LineTo(loop[i].Transform(toCanvas));
                    ctx.EndFigure(true);
                }
            }

            return geo;
        }

        /// <summary>Obscures the part of the image under a canvas rectangle. Returns the new effect,
        /// or null when the rectangle is empty or does not touch the image.</summary>
        internal ObscureEffect AddObscuredArea(Rect rect, double blurRadius, ObscureMode mode = ObscureMode.Mosaic)
        {
            if (rect.Width <= 0 || rect.Height <= 0)
                return null;

            var pts = new Point[] { rect.TopLeft, rect.TopRight, rect.BottomRight, rect.BottomLeft }.Select(UnapplyRotation).ToArray();
            var bounds = UnrotatedBounds;
            if (!EffectQuad.PolygonsIntersect(pts, new Point[] { bounds.TopLeft, bounds.TopRight, bounds.BottomRight, bounds.BottomLeft }))
                return null;

            pts = pts.Select(TranslateUnrotatedPointToImageSpace).ToArray();
            var obscure = ObscureEffect.FromShape(new ObscuredShape(pts[0], pts[1], pts[2], pts[3], blurRadius, mode));
            AddEffect(obscure);
            return obscure;
        }

        /// <summary>
        /// Fills the area around a point on the canvas, going by the colors the user sees there, and
        /// adds the fill on top of the other effects. <paramref name="tolerance"/> is in percent.
        /// Returns null when the point is not on the image; throws when the mask cannot be saved,
        /// with no effect added.
        /// </summary>
        internal FillEffect AddFill(Point canvasPoint, Color color, double tolerance, bool contiguous)
        {
            if (!Contains(canvasPoint) || GetComposite() is not { } composite)
                return null;

            var size = composite.PixelSize;
            var p = CanvasToImage(canvasPoint);
            var visible = VisiblePixels;
            if (visible.Width == 0)
                return null;

            // a click on the right or bottom edge itself is past the last pixel
            var x = (int)Math.Clamp(Math.Floor(p.X), visible.X, visible.Right - 1);
            var y = (int)Math.Clamp(Math.Floor(p.Y), visible.Y, visible.Bottom - 1);

            var pixels = EffectCompositor.ReadPixels(composite, new PixelRect(size));
            var mask = FloodFill.Compute(pixels, size.Width, size.Height, visible, x, y, tolerance, contiguous);

            var path = Path.Combine(Path.GetDirectoryName(_bitmapFilePath) ?? "", "fill-" + Guid.NewGuid().ToString("N") + ".png");
            FillMaskCache.Save(path, mask);

            var fill = new FillEffect
            {
                Color = color,
                Matched = EffectCompositor.GetColor(pixels, (y * size.Width + x) * 4),
                MaskFile = path,
                Region = mask.Region,
                Over = _effects.OfType<ObscureEffect>().Where(o => o.IsVisible(this)).Select(o => o.Signature).ToArray(),
            };
            AddEffect(fill);
            return fill;
        }

        /// <summary>Copies every file this image uses into <paramref name="directory"/>, for a paste
        /// into another session. <paramref name="copy"/> makes the copy and returns its path. Files
        /// already there are left alone, and a fill whose mask is gone keeps its old path.</summary>
        public void CopyFilesInto(string directory, Func<string, string> copy)
        {
            bool IsOutside(string path) => !String.IsNullOrEmpty(path) && !path.StartsWith(directory, StringComparison.OrdinalIgnoreCase);

            if (IsOutside(_cursorFilePath))
                CursorFilePath = copy(_cursorFilePath);
            if (IsOutside(_bitmapFilePath))
                BitmapFilePath = copy(_bitmapFilePath);

            foreach (var fill in _effects.OfType<FillEffect>())
            {
                if (IsOutside(fill.MaskFile) && File.Exists(fill.MaskFile))
                {
                    try
                    {
                        ReplaceEffect(fill with { MaskFile = copy(fill.MaskFile) });
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // the rest of the image is still worth pasting
                    }
                }
            }
        }

        private Rect GetExtendedImageRect()
        {
            if (Crop.IsEmptyRect())
                return UnrotatedBounds;

            var renderW = Right - Left;
            var renderH = Bottom - Top;
            var scaleX = Math.Abs(renderW / Crop.Width);
            var scaleY = Math.Abs(renderH / Crop.Height);
            return new Rect(Left - (Crop.X * scaleX), Top - (Crop.Y * scaleY), BitmapPixelWidth * scaleX, BitmapPixelHeight * scaleY);
        }

        private Point TranslateUnrotatedPointToImageSpace(Point p)
        {
            var x = p.X;
            var y = p.Y;

            var renderW = Right - Left;
            var renderH = Bottom - Top;
            var cropW = Crop.IsEmptyRect() ? BitmapPixelWidth : Crop.Width;
            var cropH = Crop.IsEmptyRect() ? BitmapPixelHeight : Crop.Height;
            var offsetX = Crop.IsEmptyRect() ? 0 : Crop.X;
            var offsetY = Crop.IsEmptyRect() ? 0 : Crop.Y;

            x -= Left;
            x /= renderW;
            x *= cropW;
            if (FlipX < 0) x = cropW - x;
            x += offsetX;

            y -= Top;
            y /= renderH;
            y *= cropH;
            if (FlipY < 0) y = cropH - y;
            y += offsetY;

            return new Point(x, y);
        }

        /// <summary>A canvas point in bitmap pixels, through the rotation, stretch, flip and crop.</summary>
        internal Point CanvasToImage(Point p) => TranslateUnrotatedPointToImageSpace(UnapplyRotation(p));

        internal Point ImageToCanvas(Point p) => p.Transform(ImageToCanvasMatrix);

        /// <summary>The inverse of <see cref="CanvasToImage"/>.</summary>
        internal Matrix ImageToCanvasMatrix
        {
            get
            {
                var crop = Crop.IsEmptyRect() ? new PixelRect(0, 0, BitmapPixelWidth, BitmapPixelHeight) : Crop;
                var scaleX = (Right - Left) / crop.Width;
                var scaleY = (Bottom - Top) / crop.Height;
                return Matrix.CreateTranslation(-crop.X, -crop.Y)
                       * Matrix.CreateScale(FlipX < 0 ? -scaleX : scaleX, FlipY < 0 ? -scaleY : scaleY)
                       * Matrix.CreateTranslation(FlipX < 0 ? Right : Left, FlipY < 0 ? Bottom : Top)
                       * MatrixHelper.Rotation(Angle, CenterOfRotation);
            }
        }

        // Decoding the screenshot (disk read + PNG decode) costs far
        // more than everything else on the undo/redo and editor-open paths, and undo/redo restores
        // snapshots into brand new GraphicImage instances whose [Transient] caches start out null.
        // The decoded result is therefore shared process-wide, keyed by every input that affects
        // it (paths include mtime/size so a rewritten file is not served stale). Entries are never
        // disposed on eviction — live graphics may still be drawing them; the GC reclaims them.
        private readonly record struct ImageCacheKey(string BitmapPath, long BitmapStamp);

        private const int SourceCacheCapacity = 8;
        private static readonly object _sourceCacheLock = new object();
        private static readonly Dictionary<ImageCacheKey, Bitmap> _sourceCache = new Dictionary<ImageCacheKey, Bitmap>();
        private static readonly List<ImageCacheKey> _sourceCacheLru = new List<ImageCacheKey>(); // most recently used last

        private static long GetFileStamp(string path)
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.LastWriteTimeUtc.Ticks ^ (fi.Length << 1) : 0;
        }

        private void UpdateImageCache()
        {
            var key = new ImageCacheKey(_bitmapFilePath, GetFileStamp(_bitmapFilePath));

            lock (_sourceCacheLock)
            {
                if (_sourceCache.TryGetValue(key, out var cached))
                {
                    _sourceCacheLru.Remove(key);
                    _sourceCacheLru.Add(key);
                    _imageSource = cached;
                    return;
                }
            }

            var loaded = LoadImageSource();

            lock (_sourceCacheLock)
            {
                if (!_sourceCache.ContainsKey(key))
                {
                    _sourceCache.Add(key, loaded);
                    _sourceCacheLru.Add(key);
                    if (_sourceCacheLru.Count > SourceCacheCapacity)
                    {
                        _sourceCache.Remove(_sourceCacheLru[0]);
                        _sourceCacheLru.RemoveAt(0);
                    }
                }
            }

            _imageSource = loaded;
        }

        private Bitmap LoadImageSource()
        {
            // decision #21 note: bitmaps are normalized to 96 DPI on load so pixel rects == DIP rects.
            Bitmap bi;
            using (var bifs = File.OpenRead(_bitmapFilePath))
                bi = new Bitmap(bifs);

            if (Math.Abs(bi.Dpi.X - 96) <= 0.01 && Math.Abs(bi.Dpi.Y - 96) <= 0.01)
                return bi;

            using (bi)
            {
                // DPI is metadata only: re-tag the pixels as 96 DPI with a raw copy (no render pass)
                var copied = TryCopyPixels(bi);
                if (copied != null)
                    return copied;

                using var rtb = new RenderTargetBitmap(bi.PixelSize, new Vector(96, 96));
                using (var ctx = rtb.CreateDrawingContext())
                    ctx.DrawImage(bi, new Rect(0, 0, bi.PixelSize.Width, bi.PixelSize.Height));

                using var ms = new MemoryStream();
                rtb.Save(ms, PngBitmapEncoderOptions.Default);
                ms.Position = 0;
                return new Bitmap(ms);
            }
        }

        /// <summary>Raw-copies a bitmap's pixels into a readable 96-DPI bitmap, avoiding a render
        /// pass / PNG round-trip. Returns null if the source does not support
        /// CopyPixels.</summary>
        private static Bitmap TryCopyPixels(Bitmap source)
        {
            if (source.Format == null)
                return null;

            var format = source.Format.Value;
            var size = source.PixelSize;
            var stride = (size.Width * format.BitsPerPixel + 7) / 8;
            var buffer = Marshal.AllocHGlobal(stride * size.Height);
            try
            {
                source.CopyPixels(new PixelRect(size), buffer, stride * size.Height, stride);
                return new Bitmap(format, AlphaFormat.Premul, buffer, size, new Vector(96, 96), stride);
            }
            catch (NotSupportedException)
            {
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
