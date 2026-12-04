using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

[JsonConverter(typeof(PermissionJsonConverter))]
public enum Permission
{
    Allow,
    Ask,
    Deny,

    /// <summary>Only on a <c>mcp__&lt;server&gt;__*</c> key in <c>tools</c>: none of the server's tools are offered and the server is not started for the agent, whatever its other entries say.</summary>
    Off,
}

[JsonConverter(typeof(JsonStringEnumConverter<OutputLimitAction>))]
public enum OutputLimitAction
{
    [JsonStringEnumMemberName("stop")]
    Stop,
    [JsonStringEnumMemberName("retry")]
    Retry
}

/// <summary>One <c>agents\&lt;name&gt;.json</c>. Every field except <see cref="Name"/> is optional.</summary>
public sealed class AgentConfig
{
    public string Name { get; set; } = string.Empty;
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

    /// <summary>How many times in a row a reply may say the same passage before it is stopped as a loop. 0 turns the guard off.</summary>
    public int TextRepeatLimit { get; set; } = 3;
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
