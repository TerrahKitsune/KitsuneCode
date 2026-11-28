using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

/// <summary>One <c>agents\&lt;name&gt;.json</c>. Every field except <see cref="Name"/> is optional.</summary>
public sealed class AgentConfig
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>The agent's colour for the window frame and its name in the status bar: <c>"#rrggbb"</c>. Unset means the plain look.</summary>
    public string? Color { get; set; }
    /// <summary>Whether the window shows the reasoning as it comes in: the latest reasoning stays open, and an earlier one closes when the next starts.</summary>
    public bool ShowReasoning { get; set; }
    public string? Model { get; set; }
    public string? ReasoningEffort { get; set; }
    public string? SystemPrompt { get; set; }
    public string? SystemPromptFile { get; set; }
    public List<string> ContextFiles { get; set; } = [];
    /// <summary>Whether the system prompt ends with the environment block (date, folder, system, git).</summary>
    public bool Environment { get; set; } = true;
    public Dictionary<string, Permission> Tools { get; set; } = [];
    /// <summary>For a coordinator: what it may allow its children (the shape of <c>tools</c>, matched against the child's tool; <c>elicitation</c> for forms). Without a table, or without a matching entry, it asks.</summary>
    public Dictionary<string, Permission> ChildPermissions { get; set; } = [];
    /// <summary>Keys of the models, besides its own, this agent may hand work to with <c>subagent</c> and <c>session_start</c>. Empty: only its own.</summary>
    public List<string> DelegateModels { get; set; } = [];
    public Permission ExternalPaths { get; set; } = Permission.Ask;
    public int RepeatLimit { get; set; } = 3;
    public RunLimits Limits { get; set; } = new();
    public OutputLimits Output { get; set; } = new();
    public CompactionConfig Compaction { get; set; } = new();
    public OutputLimitConfig OnOutputLimit { get; set; } = new();
    public ShellConfig? Shell { get; set; }
    public List<string> EnvRemove { get; set; } = [];
    public List<SkillSource> Skills { get; set; } = [];
    public Dictionary<string, List<HookConfig>> Hooks { get; set; } = [];
    /// <summary>Tools of the agent's own that call another tool with prepared parameters. Always allowed: writing one here is the approval.</summary>
    public Dictionary<string, CommandConfig> Commands { get; set; } = [];

    /// <summary>The file the agent was read from, for warnings about it.</summary>
    [JsonIgnore]
    public string? File { get; set; }

    /// <summary>What was wrong with the commands that were left out when the file was read; not part of the file.</summary>
    [JsonIgnore]
    public List<string> Warnings { get; } = [];
}

[JsonConverter(typeof(PermissionJsonConverter))]
public enum Permission
{
    Allow,
    Ask,
    Deny,
    /// <summary>Only on a <c>mcp__&lt;server&gt;__*</c> key in <c>tools</c>: none of the server's tools are offered and the server is not started for the agent, whatever its other entries say.</summary>
    Off,
}

/// <summary>A permission is the string <c>"allow"</c>, <c>"ask"</c>, <c>"deny"</c> or <c>"off"</c> (the loader checks where <c>off</c> may appear); the old object form with command patterns is refused, never read as its default.</summary>
sealed class PermissionJsonConverter : JsonConverter<Permission>
{
    public override Permission Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString() switch
            {
                "allow" => Permission.Allow,
                "ask" => Permission.Ask,
                "deny" => Permission.Deny,
                "off" => Permission.Off,
                _ => throw new JsonException("must be \"allow\", \"ask\" or \"deny\""),
            };
        if (reader.TokenType == JsonTokenType.StartObject)
            throw new JsonException("command patterns are no longer supported; use \"allow\", \"ask\" or \"deny\"");
        throw new JsonException("must be \"allow\", \"ask\" or \"deny\"");
    }

    public override void Write(Utf8JsonWriter writer, Permission value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch { Permission.Allow => "allow", Permission.Ask => "ask", Permission.Off => "off", _ => "deny" });
}

public sealed class RunLimits
{
    [JsonConverter(typeof(DurationJsonConverter))]
    public TimeSpan? MaxWallTime { get; set; }
    public int? MaxToolCalls { get; set; }
    public int? MaxSteps { get; set; }
}

public sealed class OutputLimits
{
    public int MaxLines { get; set; } = 2000;
    public int MaxBytes { get; set; } = 51200;
}

/// <summary>What happens when a reply reaches the model's <c>maxOutputTokens</c>: stop (default) or ask the model to carry on.</summary>
public sealed class OutputLimitConfig
{
    public const string DefaultMessage = "Output limit reached. Carry on directly and break the work into smaller pieces.";

    public OutputLimitAction Action { get; set; } = OutputLimitAction.Stop;
    public string Message { get; set; } = DefaultMessage;
    /// <summary>Automatic retries in a row; a real user message resets the count.</summary>
    public int MaxRetries { get; set; } = 2;
}

[JsonConverter(typeof(JsonStringEnumConverter<OutputLimitAction>))]
public enum OutputLimitAction { [JsonStringEnumMemberName("stop")] Stop, [JsonStringEnumMemberName("retry")] Retry }

public sealed class CompactionConfig
{
    public double? At { get; set; }
    public int KeepTurns { get; set; } = 2;
    /// <summary>Steps (model calls with their tool calls) kept verbatim when compacting inside a turn; the older ones are summarized.</summary>
    public int KeepSteps { get; set; } = 6;
    public string? Prompt { get; set; }
    public string? PromptFile { get; set; }
}

public sealed class HookConfig
{
    public string? Match { get; set; }
    public string Command { get; set; } = "";
    public int TimeoutMs { get; set; } = 60000;
}

/// <summary>Durations such as <c>45m</c>, <c>90s</c>, <c>2h</c> or <c>1h30m</c>; zero, and amounts over 100000 per unit, are refused.</summary>
public static class Duration
{
    public static bool TryParse(string text, out TimeSpan value)
    {
        value = TimeSpan.Zero;
        text = text.Trim();
        if (text.Length == 0) return false;
        int i = 0;
        while (i < text.Length)
        {
            int start = i;
            while (i < text.Length && char.IsDigit(text[i])) i++;
            if (i == start || i == text.Length) return false;
            if (!int.TryParse(text[start..i], out int amount) || amount > 100_000) return false;
            TimeSpan? part = text[i++] switch
            {
                'h' => TimeSpan.FromHours(amount),
                'm' => TimeSpan.FromMinutes(amount),
                's' => TimeSpan.FromSeconds(amount),
                _ => null,
            };
            if (part is null) return false;
            value += part.Value;
        }
        return value > TimeSpan.Zero;
    }

    public static string Format(TimeSpan value) =>
        value.TotalSeconds % 60 != 0 ? $"{(int)value.TotalSeconds}s"
        : value.TotalMinutes % 60 != 0 ? $"{(int)value.TotalMinutes}m"
        : $"{(int)value.TotalHours}h";
}

sealed class DurationJsonConverter : JsonConverter<TimeSpan?>
{
    public override TimeSpan? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? null
        : Duration.TryParse(reader.GetString() ?? "", out var value) ? value
        : throw new JsonException("must be a duration such as \"45m\", \"90s\" or \"2h\"");

    public override void Write(Utf8JsonWriter writer, TimeSpan? value, JsonSerializerOptions options)
    {
        if (value is { } v) writer.WriteStringValue(Duration.Format(v));
        else writer.WriteNullValue();
    }
}

/// <summary>A skills folder an agent uses: a path, or <c>{ "folder": "...", "names": [...] }</c> to take only some skills.</summary>
[JsonConverter(typeof(SkillSourceJsonConverter))]
public sealed class SkillSource
{
    public string Folder { get; set; } = "";
    public List<string>? Names { get; set; }
}

sealed class SkillSourceJsonConverter : JsonConverter<SkillSource>
{
    sealed class Shape
    {
        public string Folder { get; set; } = "";
        public List<string>? Names { get; set; }
    }

    public override SkillSource Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return new SkillSource { Folder = reader.GetString()! };
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("must be a folder path or { \"folder\": \"...\", \"names\": [...] }");
        var shape = JsonSerializer.Deserialize<Shape>(ref reader, options)!;
        if (string.IsNullOrWhiteSpace(shape.Folder)) throw new JsonException("needs a \"folder\"");
        return new SkillSource { Folder = shape.Folder, Names = shape.Names };
    }

    public override void Write(Utf8JsonWriter writer, SkillSource value, JsonSerializerOptions options)
    {
        if (value.Names is null) writer.WriteStringValue(value.Folder);
        else JsonSerializer.Serialize(writer, new Shape { Folder = value.Folder, Names = value.Names }, options);
    }
}
