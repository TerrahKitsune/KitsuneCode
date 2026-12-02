using System.Text.Json;
using System.Text.RegularExpressions;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Config;

/// <summary>
/// Checks an agent's commands when it is read. A malformed command is taken out and its problem kept as a warning on the agent,
/// so one bad command does not stop the agent from loading. Whether an MCP tool exists is known only once its server has connected.
/// </summary>
public static partial class CommandCheck
{
    public static void Apply(string file, AgentConfig agent)
    {
        foreach (var (name, command) in agent.Commands.ToList())
        {
            var problems = Problems(name, command, agent.Commands).ToList();
            if (problems.Count == 0)
            {
                continue;
            }

            agent.Commands.Remove(name);
            agent.Warnings.Add($"{file}: commands.{name}: {string.Join("; ", problems)}");
        }
    }

    /// <summary>The names of the arguments a command's parameters use, in the order they appear.</summary>
    public static List<string> PlaceholdersIn(CommandConfig command) =>
        [.. command.Parameters.Values.SelectMany(Strings).SelectMany(s => Placeholder().Matches(s).Select(m => m.Groups[1].Value)).Distinct()];

    /// <summary>The text with each placeholder replaced by what <paramref name="write"/> gives for its argument.</summary>
    public static string ReplacePlaceholders(string text, Func<string, string> write) =>
        Placeholder().Replace(text, m => write(m.Groups[1].Value));

    /// <summary>The name of the argument when the text is exactly one placeholder, else null.</summary>
    public static string? WholePlaceholder(string text) =>
        WholeValue().Match(text) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>The parameter names of a tool's schema.</summary>
    public static HashSet<string> ParameterNames(JsonElement schema) =>
        schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
            ? [.. properties.EnumerateObject().Select(p => p.Name)]
            : [];

    private static IEnumerable<string> Strings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString()!],
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Strings),
        JsonValueKind.Object => value.EnumerateObject().SelectMany(p => Strings(p.Value)),
        _ => [],
    };

    private static IEnumerable<string> Problems(string name, CommandConfig command, IReadOnlyDictionary<string, CommandConfig> commands)
    {
        if (!ToolName().IsMatch(name))
        {
            yield return "the name must be 1 to 64 letters, digits, _ or -";
        }
        else if (BuiltInTools.IsToolName(name))
        {
            yield return $"'{name}' is already the name of a tool";
        }

        bool wrapsBash = command.Tool == "bash";
        if (commands.ContainsKey(command.Tool))
        {
            yield return "a command cannot wrap another command";
        }
        else if (command.Tool.StartsWith(Mcp.McpServers.ToolPrefix, StringComparison.Ordinal))
        { /* its parameters are known once its server has connected */
        }
        else if (!BuiltInTools.Wrappable.TryGetValue(command.Tool, out var schema))
        {
            yield return $"the tool '{command.Tool}' does not exist";
        }
        else
        {
            foreach (var parameter in command.Parameters.Keys.Where(p => !ParameterNames(schema).Contains(p)))
            {
                yield return $"the tool {command.Tool} has no parameter '{parameter}'";
            }
        }

        var used = PlaceholdersIn(command);
        foreach (var undeclared in used.Where(u => !command.Arguments.ContainsKey(u)))
        {
            yield return $"{{@{undeclared}}} names no argument";
        }

        foreach (var (argument, shape) in command.Arguments)
        {
            if (shape.Kind is not { } kind)
            {
                yield return $"argument '{argument}' has the type '{shape.Type}'; use path, shell, string or number";
            }
            else if (shape.Quote is not null || shape.Escape is not null)
            {
                if (kind == ArgumentKind.Shell)
                {
                    yield return $"argument '{argument}': quote and escape do not apply to a shell argument";
                }
                else if (kind == ArgumentKind.Path && wrapsBash)
                {
                    yield return $"argument '{argument}': quote and escape do not apply to a path in a command that wraps bash";
                }
                else if (kind == ArgumentKind.String && wrapsBash)
                {
                    yield return $"argument '{argument}': quote and escape do not make a string safe for bash, which still expands $(…) and backticks inside double quotes; use the type shell";
                }
            }
            if (shape.Kind is { } known && shape.Default is { } fallback && (known == ArgumentKind.Number ? JsonValueKind.Number : JsonValueKind.String) is var wanted && fallback.ValueKind != wanted)
            {
                yield return $"argument '{argument}': the default must be {(known == ArgumentKind.Number ? "a number" : "a string")}";
            }

            if (!used.Contains(argument))
            {
                yield return $"argument '{argument}' is not used by any parameter";
            }
        }
    }

    [GeneratedRegex(@"\{@([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^\{@([A-Za-z_][A-Za-z0-9_]*)\}$")]
    private static partial Regex WholeValue();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex ToolName();
}
