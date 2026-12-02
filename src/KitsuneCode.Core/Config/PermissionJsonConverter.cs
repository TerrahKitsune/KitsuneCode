using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

/// <summary>A permission is the string <c>"allow"</c>, <c>"ask"</c>, <c>"deny"</c> or <c>"off"</c> (the loader checks where <c>off</c> may appear); the old object form with command patterns is refused, never read as its default.</summary>
internal sealed class PermissionJsonConverter : JsonConverter<Permission>
{
    public override Permission Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString() switch
            {
                "allow" => Permission.Allow,
                "ask" => Permission.Ask,
                "deny" => Permission.Deny,
                "off" => Permission.Off,
                _ => throw new JsonException("must be \"allow\", \"ask\" or \"deny\""),
            };
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            throw new JsonException("command patterns are no longer supported; use \"allow\", \"ask\" or \"deny\"");
        }

        throw new JsonException("must be \"allow\", \"ask\" or \"deny\"");
    }

    public override void Write(Utf8JsonWriter writer, Permission value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch { Permission.Allow => "allow", Permission.Ask => "ask", Permission.Off => "off", _ => "deny" });
}
