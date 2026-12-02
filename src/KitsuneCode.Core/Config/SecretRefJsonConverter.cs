using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

internal sealed class SecretRefJsonConverter : JsonConverter<SecretRef>
{
    public override SecretRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string text = reader.GetString() ?? string.Empty;
        return SecretRef.TryParse(text, out var secret)
            ? secret!
            : throw new JsonException("must be a {file:…} or {env:…} reference; config files never hold secrets");
    }

    public override void Write(Utf8JsonWriter writer, SecretRef value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Reference);
}
