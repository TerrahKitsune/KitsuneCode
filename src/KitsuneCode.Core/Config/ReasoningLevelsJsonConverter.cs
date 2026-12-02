using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

internal sealed class ReasoningLevelsJsonConverter : JsonConverter<ReasoningLevels>
{
    public override ReasoningLevels Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.StartArray => new ReasoningLevels(JsonSerializer.Deserialize<List<string>>(ref reader, options)!),
            JsonTokenType.StartObject => new ReasoningLevels(JsonSerializer.Deserialize<Dictionary<string, int>>(ref reader, options)!),
            _ => throw new JsonException("must be a list of level names or an object of level → thinking budget"),
        };

    public override void Write(Utf8JsonWriter writer, ReasoningLevels value, JsonSerializerOptions options)
    {
        if (value.Budgets is not null)
        {
            JsonSerializer.Serialize(writer, value.Budgets, options);
        }
        else
        {
            JsonSerializer.Serialize(writer, value.Names, options);
        }
    }
}
