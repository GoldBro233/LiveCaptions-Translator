using System.Text.Json;
using System.Text.Json.Serialization;

using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.apis
{
    public sealed class ConfigDictConverter : JsonConverter<Dictionary<string, List<TranslateAPIConfig>>>
    {
        private static Type ResolveType(string key)
        {
            var type = Type.GetType($"LiveCaptionsTranslator.models.{key}Config");
            return type != null && typeof(TranslateAPIConfig).IsAssignableFrom(type) ? type : typeof(TranslateAPIConfig);
        }

        public override Dictionary<string, List<TranslateAPIConfig>> Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException("Expected a StartObject token.");

            var configs = new Dictionary<string, List<TranslateAPIConfig>>();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string key = reader.GetString() ?? "";
                reader.Read();
                if (reader.TokenType != JsonTokenType.StartArray)
                    throw new JsonException("Expected a StartArray token.");

                var configType = ResolveType(key);
                var list = new List<TranslateAPIConfig>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    var config = (TranslateAPIConfig?)JsonSerializer.Deserialize(ref reader, configType, options)
                        ?? throw new JsonException($"Unable to deserialize config '{key}'.");
                    list.Add(config);
                }
                configs[key] = list;
            }

            if (reader.TokenType != JsonTokenType.EndObject)
                throw new JsonException("Expected an EndObject token.");
            return configs;
        }

        public override void Write(
            Utf8JsonWriter writer, Dictionary<string, List<TranslateAPIConfig>> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            foreach (var (key, list) in value)
            {
                writer.WritePropertyName(key);
                var configType = ResolveType(key);
                writer.WriteStartArray();
                foreach (var config in list)
                    JsonSerializer.Serialize(writer, config, configType, options);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
    }
}
