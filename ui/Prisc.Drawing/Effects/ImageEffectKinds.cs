using System;
using Avalonia.Media;

namespace Prisc.Drawing.Effects
{
    /// <summary>A setting of an effect that the property bar can edit, by the skill that already
    /// edits the same setting on a tool.</summary>
    public sealed record EffectSetting(Skill Skill, Func<ImageEffect, object> Get, Func<ImageEffect, object, ImageEffect> With);

    /// <param name="Name">The persisted discriminator ("kind"). Never rename one.</param>
    public sealed record ImageEffectKind(string Name, Type Type, string DisplayName, string IconKey, params EffectSetting[] Settings);

    /// <summary>The registered effect kinds: the one place a new kind has to be added besides its
    /// own record.</summary>
    public static class ImageEffectKinds
    {
        internal const string ObscureName = "obscure";

        public static readonly ImageEffectKind[] All =
        {
            new("cursor", typeof(CursorEffect), "Cursor", "IconCursorArrow"),
            new(ObscureName, typeof(ObscureEffect), "Obscure", "IconToolPixelate",
                new EffectSetting(Skill.BlurRadius, e => ((ObscureEffect)e).BlurRadius,
                                  (e, v) => (ObscureEffect)e with { BlurRadius = (double)v }),
                new EffectSetting(Skill.ObscureMode, e => ((ObscureEffect)e).Mode,
                                  (e, v) => (ObscureEffect)e with { Mode = (ObscureMode)v })),
            new("fill", typeof(FillEffect), "Fill", "IconToolBucketFill",
                new EffectSetting(Skill.Color, e => ((FillEffect)e).Color,
                                  (e, v) => (FillEffect)e with { Color = (Color)v })),
        };

        private static readonly ImageEffectKind Unknown = new("", typeof(UnknownEffect), "Unsupported effect", "IconToolNone");

        public static ImageEffectKind Of(ImageEffect effect)
        {
            foreach (var kind in All)
                if (kind.Type == effect.GetType())
                    return kind;
            return Unknown;
        }

        internal static ImageEffectKind ByName(string name)
        {
            foreach (var kind in All)
                if (string.Equals(kind.Name, name, StringComparison.Ordinal))
                    return kind;
            return null;
        }
    }
}
