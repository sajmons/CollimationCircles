using Avalonia.Styling;
using Newtonsoft.Json;
using System;

namespace CollimationCircles.Themes
{
    internal class ThemeVariantJsonConverter : JsonConverter<ThemeVariant>
    {
        public override void WriteJson(JsonWriter writer, ThemeVariant? value, JsonSerializer serializer)
        {
            if (value is null)
            {
                throw new JsonSerializationException("A theme variant is required.");
            }

            writer.WriteValue(value.ToString());
        }

        public override ThemeVariant ReadJson(JsonReader reader, Type objectType, ThemeVariant? existingValue, bool hasExistingValue, JsonSerializer serializer)
        {
            if (reader.TokenType != JsonToken.String)
            {
                throw new JsonSerializationException("Expected a theme variant name.");
            }

            return (string?)reader.Value switch
            {
                "Light" => ThemeVariant.Light,
                "Dark" => ThemeVariant.Dark,
                "Default" => ThemeVariant.Default,
                "Night" => Custom.Night,
                _ => throw new JsonSerializationException($"Unknown theme variant '{reader.Value}'.")
            };
        }
    }
}
