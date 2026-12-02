using System.Text.Json;
using KitsuneCode.Cli.Ui;

namespace KitsuneCode.Tests.Ui;

public class ElicitationFormTests
{
    [Fact]
    public void An_optional_string_schema_from_anyOf_has_no_choices()
    {
        // pydantic writes Optional[str] as anyOf [{type: string}, {type: null}].
        Assert.Null(DialogElicitation.Choices(Schema("""{ "anyOf": [{ "type": "string" }, { "type": "null" }], "type": "string" }""")));
    }

    [Fact]
    public void OneOf_with_const_entries_gives_value_and_title()
    {
        var choices = DialogElicitation.Choices(Schema("""{ "oneOf": [{ "const": "a", "title": "Apple" }, { "const": "b" }] }"""));
        Assert.Equal([("a", "Apple"), ("b", "b")], choices);
    }

    [Fact]
    public void Enum_values_use_enumNames_when_present()
    {
        var choices = DialogElicitation.Choices(Schema("""{ "enum": ["x", "y"], "enumNames": ["Ex"] }"""));
        Assert.Equal([("x", "Ex"), ("y", "y")], choices);
    }

    [Fact]
    public void Mixed_anyOf_keeps_only_the_const_entries()
    {
        var choices = DialogElicitation.Choices(Schema("""{ "anyOf": [{ "const": "a" }, { "type": "null" }] }"""));
        Assert.Equal([("a", "a")], choices);
    }

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement;
}
