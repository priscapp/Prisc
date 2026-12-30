using System;
using System.Text.Json;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// An element of a saved effect list that this build cannot read: a kind added by a newer
    /// version, or a damaged one. It draws nothing, and is written back as it was found so that
    /// opening and saving a session here does not lose it. The exception is an obscure that cannot
    /// be read and that nothing stands in for: where it was is not known, so the image is not shown.
    /// </summary>
    internal sealed record UnknownEffect(JsonElement Raw) : ImageEffect
    {
        /// <summary>Set when the area this element obscured was recovered from the legacy shapes. It
        /// is saved, because on the next load the recovered obscure is one like any other.</summary>
        public bool Recovered { get; init; }

        internal bool IsObscure => ImageEffectArrayConverter.GetKindName(Raw) == ImageEffectKinds.ObscureName;

        public override string DisplayName => FailsClosed ? "Unreadable obscured area" : base.DisplayName;

        internal override bool FailsClosed => IsObscure && !Recovered;

        internal override void Apply(EffectSurface surface)
        {
            if (FailsClosed)
                throw new InvalidOperationException("An obscured area could not be read.");
        }

        // no pixel is safe to show, so this must not count as a result
        internal override void ApplyFallback(EffectSurface surface) => Apply(surface);
    }
}
