using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

internal sealed class SkillSourceJsonConverter : JsonConverter<SkillSource>
{
    public override SkillSource Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return new SkillSource { Folder = reader.GetString()! };
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("must be a folder path or { \"folder\": \"...\", \"names\": [...] }");
        }

        var shape = JsonSerializer.Deserialize<Shape>(ref reader, options)!;
        if (string.IsNullOrWhiteSpace(shape.Folder))
        {
            throw new JsonException("needs a \"folder\"");
        }

        return new SkillSource { Folder = shape.Folder, Names = shape.Names };
    }

    public override void Write(Utf8JsonWriter writer, SkillSource value, JsonSerializerOptions options)
    {
        if (value.Names is null)
        {
            writer.WriteStringValue(value.Folder);
        }
        else
        {
            JsonSerializer.Serialize(writer, new Shape { Folder = value.Folder, Names = value.Names }, options);
        }
    }

    private sealed class Shape
    {
        public string Folder { get; set; } = string.Empty;
        public List<string>? Names { get; set; }
    }
}
