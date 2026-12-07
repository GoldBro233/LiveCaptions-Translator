using System.Text.Json;
using System.Text.Json.Serialization;

using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.apis;

public sealed class ConfigDictConverter : JsonConverter<Dictionary<string, List<TranslateAPIConfig>>>
{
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

            if (key == TranslateAPI.OpenAIApiName)
            {
                var list = new List<TranslateAPIConfig>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    var config = JsonSerializer.Deserialize<OpenAIConfig>(ref reader, options)
                        ?? throw new JsonException("Unable to deserialize OpenAI config.");
                    list.Add(config);
                }
                configs[key] = list;
            }
            else
            {
                // Safely skip legacy provider entries from older setting.json files.
                reader.Skip();
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject)
            throw new JsonException("Expected an EndObject token.");
        return configs;
    }

    public override void Write(
        Utf8JsonWriter writer, Dictionary<string, List<TranslateAPIConfig>> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.TryGetValue(TranslateAPI.OpenAIApiName, out var list))
        {
            writer.WritePropertyName(TranslateAPI.OpenAIApiName);
            writer.WriteStartArray();
            foreach (var config in list)
                JsonSerializer.Serialize(writer, config, typeof(OpenAIConfig), options);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }
}
