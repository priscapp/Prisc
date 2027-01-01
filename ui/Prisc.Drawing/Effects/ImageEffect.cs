using System;
using System.Collections.Generic;
using Avalonia;
using Prisc.Drawing.Graphics;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// One layer applied to an image's own pixels (<see cref="GraphicImage.Effects"/>). An image
    /// holds an ordered list of these, bottom to top, and each works on the result of the ones
    /// below it. Effects are immutable: an edit replaces the record in a new array, which is what
    /// lets the undo history hold references instead of copies.
    ///
    /// To add a kind, derive a record here and add its row to <see cref="ImageEffectKinds"/>. Only
    /// <see cref="Apply"/> is required. A kind that covers part of the image also implements
    /// <see cref="IRegionEffect"/> (outline and double-click), and one the user can move and resize
    /// implements <see cref="IQuadEffect"/>; a whole-image adjustment implements neither.
    /// </summary>
    public abstract record ImageEffect
    {
        /// <summary>Unique within the image. The undo diff keys on it.</summary>
        public string Id { get; init; } = Guid.NewGuid().ToString("N");

        public bool Hidden { get; init; }

        internal ImageEffectKind Kind => ImageEffectKinds.Of(this);

        public virtual string DisplayName => Kind.DisplayName;

        /// <summary>Resource key of the icon the layers panel shows.</summary>
        public virtual string IconKey => Kind.IconKey;

        /// <summary>Whether the effect gets a row in the layers panel.</summary>
        public virtual bool IsListed(GraphicImage owner) => true;

        /// <summary>Whether the effect is applied to the image at all.</summary>
        public virtual bool IsVisible(GraphicImage owner) => !Hidden;

        /// <summary>Rewrites the surface, which holds the result of the effects below.</summary>
        internal abstract void Apply(EffectSurface surface);

        /// <summary>True for an effect whose absence would expose something: if it cannot be
        /// applied <see cref="ApplyFallback"/> runs, and if the image cannot be composed at all it
        /// is blacked out rather than drawn without the effect.</summary>
        internal virtual bool FailsClosed => false;

        /// <summary>Runs when <see cref="Apply"/> threw on an effect that fails closed.</summary>
        internal virtual void ApplyFallback(EffectSurface surface) { }

        internal virtual void SetVisible(GraphicImage owner, bool visible) => owner.ReplaceEffect(this with { Hidden = !visible });

        internal virtual void Delete(GraphicImage owner) => owner.RemoveEffect(Id);
    }

    /// <summary>An effect that covers part of its image, so it can be outlined and hit-tested.</summary>
    internal interface IRegionEffect
    {
        /// <summary>Closed loops in image pixels, or null when there is nothing to outline.</summary>
        IReadOnlyList<Point[]> GetOutline(GraphicImage owner);

        bool HitTest(GraphicImage owner, Point imagePoint);
    }

    /// <summary>A region effect the user can move and resize.</summary>
    internal interface IQuadEffect : IRegionEffect
    {
        EffectQuad Quad { get; }

        ImageEffect WithQuad(EffectQuad quad);
    }
}
