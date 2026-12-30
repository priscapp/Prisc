using System.Text.Json;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// An element of a saved effect list that this build cannot read: a kind added by a newer
    /// version, or a damaged one. It draws nothing, and is written back as it was found so that
    /// opening and saving a session here does not lose it.
    /// </summary>
    internal sealed record UnknownEffect(JsonElement Raw) : ImageEffect
    {
        internal override void Apply(EffectSurface surface) { }
    }
}
