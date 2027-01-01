using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Prisc.Drawing.Effects
{
    /// <summary>
    /// An image's effect list: objects with a "kind" (<see cref="ImageEffectKind.Name"/>) and the
    /// record's properties. Elements are read one at a time, so one this build does not know or
    /// cannot read becomes an <see cref="UnknownEffect"/> and the others still load.
    /// </summary>
    internal sealed class ImageEffectArrayConverter : JsonConverter<ImageEffect[]>
    {
        private const string KindProperty = "kind";

        // only on an unknown effect, see UnknownEffect.Recovered
        private const string RecoveredProperty = "recovered";

        /// <summary>The "kind" of a saved element, or null if it has none.</summary>
        internal static string GetKindName(JsonElement element) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(KindProperty, out var name) &&
            name.ValueKind == JsonValueKind.String ? name.GetString() : null;

        public override ImageEffect[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null; // same as absent: the image falls back to its legacy shapes

            var effects = new List<ImageEffect>();
            foreach (var element in document.RootElement.EnumerateArray())
                effects.Add(ReadEffect(element, options));
            return effects.ToArray();
        }

        private static ImageEffect ReadEffect(JsonElement element, JsonSerializerOptions options)
        {
            // an effect saved without an id gets one from the image, the same on every load; the
            // default (a new guid) would not be
            if (element.ValueKind != JsonValueKind.Object)
                return new UnknownEffect(element.Clone()) { Id = null };

            if (ImageEffectKinds.ByName(GetKindName(element)) is { } kind)
            {
                try
                {
                    var effect = (ImageEffect)element.Deserialize(kind.Type, options);
                    return element.TryGetProperty("id", out _) ? effect : effect with { Id = null };
                }
                catch
                {
                    // damaged, or written by a version that stores this kind differently
                }
            }

            return new UnknownEffect(element.Clone())
            {
                Id = element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null,
                Hidden = element.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True,
                Recovered = element.TryGetProperty(RecoveredProperty, out var recovered) && recovered.ValueKind == JsonValueKind.True,
            };
        }

        public override void Write(Utf8JsonWriter writer, ImageEffect[] value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var effect in value)
            {
                if (effect is UnknownEffect unknown)
                {
                    WriteUnknown(writer, unknown);
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteString(KindProperty, effect.Kind.Name);
                foreach (var property in JsonSerializer.SerializeToElement(effect, effect.GetType(), options).EnumerateObject())
                    property.WriteTo(writer);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        // as found, except for what can be changed here
        private static void WriteUnknown(Utf8JsonWriter writer, UnknownEffect effect)
        {
            if (effect.Raw.ValueKind != JsonValueKind.Object)
            {
                effect.Raw.WriteTo(writer);
                return;
            }

            writer.WriteStartObject();
            writer.WriteString("id", effect.Id);
            writer.WriteBoolean("hidden", effect.Hidden);
            if (effect.Recovered)
                writer.WriteBoolean(RecoveredProperty, true);
            foreach (var property in effect.Raw.EnumerateObject())
                if (!property.NameEquals("id") && !property.NameEquals("hidden") &&
                    !(effect.Recovered && property.NameEquals(RecoveredProperty)))
                    property.WriteTo(writer);
            writer.WriteEndObject();
        }
    }
}
