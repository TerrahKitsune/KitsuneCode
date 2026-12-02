using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

internal sealed class DurationJsonConverter : JsonConverter<TimeSpan?>
{
    public override TimeSpan? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? null : Duration.TryParse(reader.GetString() ?? string.Empty, out var value) ? value : throw new JsonException("must be a duration such as \"45m\", \"90s\" or \"2h\"");

    public override void Write(Utf8JsonWriter writer, TimeSpan? value, JsonSerializerOptions options)
    {
        if (value is { } v)
        {
            writer.WriteStringValue(Duration.Format(v));
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}
