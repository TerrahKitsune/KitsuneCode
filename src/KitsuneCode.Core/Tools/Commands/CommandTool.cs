using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools.Commands;

/// <summary>
/// A tool defined in an agent file: the model's arguments are checked, written into the placeholders of the parameters, and the wrapped
/// tool is run with the result. The wrapped tool's own permission is not applied; the command is the approval.
/// </summary>
public sealed partial class CommandTool(string name, CommandConfig command, Func<string, ITool?> find) : ITool, IPathTool
{
    public string Name => name;
    public string Description => command.Description;

    /// <summary>The name of the tool this command runs.</summary>
    public string Wraps => command.Tool;
    public JsonElement Parameters { get; } = Schema(command);

    /// <summary>The full paths the call names: its <c>path</c> arguments, which the permission decision checks.</summary>
    public IEnumerable<string> Paths(JsonElement input, string workingFolder) =>
        command.Arguments.Where(a => a.Value.Kind == ArgumentKind.Path).Select(a => Resolve(a.Key, Text(a.Key, a.Value, input), workingFolder)).ToList();

    /// <summary>The call as a prompt names it: the command and the model's own arguments, such as <c>create_dir dir=C:/other/x</c>.</summary>
    public string Describe(JsonElement input)
    {
        const int MaxValue = 200;
        var given = command.Arguments.Keys
            .Where(a => input.ValueKind == JsonValueKind.Object && input.TryGetProperty(a, out var v) && v.ValueKind != JsonValueKind.Null)
            .Select(a => (Name: a, Value: input.GetProperty(a)))
            .Select(a => $"{a.Name}={Cut(a.Value.ValueKind == JsonValueKind.String ? a.Value.GetString()! : a.Value.GetRawText(), MaxValue)}");
        return string.Join(' ', [name, .. given]);
    }

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        if (find(command.Tool) is not { } wrapped)
        {
            return ToolResult.Error($"{name} cannot run: the tool {command.Tool} is not available.");
        }

        return await wrapped.ExecuteAsync(Filled(input, context.WorkingFolder), context, cancellationToken);
    }

    private static JsonElement Schema(CommandConfig command)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (argument, shape) in command.Arguments)
        {
            var property = new JsonObject { ["type"] = shape.Kind == ArgumentKind.Number ? "number" : "string" };
            if (shape.Description.Length > 0)
            {
                property["description"] = shape.Description;
            }

            if (shape.Default is { } fallback)
            {
                property["default"] = JsonNode.Parse(fallback.GetRawText());
            }
            else
            {
                required.Add(argument);
            }

            properties[argument] = property;
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        return JsonSerializer.SerializeToElement(schema);
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static JsonNode? Fill(JsonNode? node, Dictionary<string, Value> written)
    {
        switch (node)
        {
            case JsonValue value when value.TryGetValue<string>(out var text):
                return CommandCheck.WholePlaceholder(text) is { } whole
                    ? written[whole].Whole.DeepClone()
                    : JsonValue.Create(CommandCheck.ReplacePlaceholders(text, argument => written[argument].Embedded));
            case JsonObject obj:
                var filledObject = new JsonObject();
                foreach (var (key, child) in obj)
                {
                    filledObject[key] = Fill(child, written);
                }
                return filledObject;
            case JsonArray array:
                return new JsonArray([.. array.Select(child => Fill(child, written))]);
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>The argument as the text it is written from: what the model gave, else the default; a number as its digits.</summary>
    private static string Text(string argument, CommandArgument shape, JsonElement input)
    {
        JsonElement value;
        if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty(argument, out var given) && given.ValueKind != JsonValueKind.Null)
        {
            value = given;
        }
        else
        {
            value = shape.Default ?? throw new ToolArgumentException($"The required parameter '{argument}' is missing.");
        }

        if (shape.Kind == ArgumentKind.Number)
        {
            string digits = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : string.Empty;
            return JsonNumber().IsMatch(digits) ? digits : throw new ToolArgumentException($"The parameter '{argument}' must be a number.");
        }
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new ToolArgumentException($"The parameter '{argument}' must be a string.");
        }

        string text = value.GetString()!;
        return shape.Kind == ArgumentKind.Path && text.Trim().Length == 0 ? throw new ToolArgumentException($"The parameter '{argument}' must not be empty.") : text;
    }

    private static string Resolve(string argument, string text, string workingFolder)
    {
        try
        {
            return ToolPaths.Resolve(text, workingFolder);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ToolArgumentException($"Invalid path in '{argument}': {text}");
        }
    }

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?$")]
    private static partial Regex JsonNumber();

    private JsonElement Filled(JsonElement input, string workingFolder)
    {
        var shell = find("bash") is BashTool bash ? bash.Shell : ShellKind.Bash;
        var written = command.Arguments.ToDictionary(a => a.Key, a => Written(a.Value, Text(a.Key, a.Value, input), a.Key, workingFolder, shell));
        var parameters = new JsonObject();
        foreach (var (parameter, value) in command.Parameters)
        {
            parameters[parameter] = Fill(JsonNode.Parse(value.GetRawText()), written);
        }
        return JsonSerializer.SerializeToElement(parameters);
    }

    private Value Written(CommandArgument shape, string text, string argument, string workingFolder, ShellKind shell)
    {
        switch (shape.Kind)
        {
            case ArgumentKind.Path:
                string full = CommandText.ForwardSlashes(Resolve(argument, text, workingFolder));
                return new(JsonValue.Create(full), command.Tool == "bash" ? CommandText.ShellWord(full, shell) : CommandText.Quoted(full, shape.Quote, shape.Escape));
            case ArgumentKind.Shell:
                return new(JsonValue.Create(text), CommandText.ShellWord(text, shell));
            case ArgumentKind.Number:
                return new(JsonNode.Parse(text)!, CommandText.Quoted(text, shape.Quote, shape.Escape));
            default:
                return new(JsonValue.Create(text), CommandText.Quoted(text, shape.Quote, shape.Escape));
        }
    }

    /// <summary>What an argument's value becomes: <c>Whole</c> where it is a parameter's entire value, <c>Embedded</c> where it sits in text.</summary>
    private readonly record struct Value(JsonNode Whole, string Embedded);
}
