using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

/// <summary>Everything read from the config folder.</summary>
public sealed class LoadedConfig(KitsunePaths paths, AppConfig app, McpConfig mcp, IReadOnlyDictionary<string, AgentConfig> agents)
{
    public KitsunePaths Paths { get; } = paths;
    public AppConfig App { get; } = app;
    public McpConfig Mcp { get; } = mcp;
    public IReadOnlyDictionary<string, AgentConfig> Agents { get; } = agents;

    public AgentConfig Agent(string name) =>
        Agents.TryGetValue(name, out var agent) ? agent
        : throw new ConfigException(Path.Combine(Paths.AgentsDir, name + ".json"), null,
            $"no agent named '{name}' (agents: {string.Join(", ", Agents.Keys.Order())})");

    public ModelConfig Model(string name) =>
        App.Models.TryGetValue(name, out var model) ? model
        : throw new ConfigException(Paths.ConfigFile, "models", $"no model named '{name}' (models: {string.Join(", ", App.Models.Keys.Order())})");
}

/// <summary>A config problem, naming the file and, when known, the field.</summary>
public sealed class ConfigException(string file, string? field, string problem)
    : Exception(field is null ? $"{file}: {problem}" : $"{file}: {field}: {problem}")
{
    public string File { get; } = file;
    public string? Field { get; } = field;
}

public static class ConfigLoader
{
    public static readonly string[] HookEvents =
        ["SessionStart", "PreToolUse", "PostToolUse", "PostToolUseFailure", "PreCompact", "PostCompact", "Stop"];

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static LoadedConfig Load(KitsunePaths paths)
    {
        var app = Read<AppConfig>(paths.ConfigFile) ?? new AppConfig();
        Validate(paths.ConfigFile, app);
        var mcp = Read<McpConfig>(paths.McpFile) ?? new McpConfig();
        Validate(paths.McpFile, mcp);

        var agents = new Dictionary<string, AgentConfig>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(paths.AgentsDir))
        {
            var files = Directory.EnumerateFiles(paths.AgentsDir).Where(KitsunePaths.IsConfigFile).Order().ToList();
            foreach (var twin in files.GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                throw new ConfigException(twin.First(), null, $"{Path.GetFileName(twin.Last())} exists too; keep only one of the two");
            foreach (var file in files)
            {
                var agent = ReadAgent(file, app);
                if (!agents.TryAdd(agent.Name, agent))
                    throw new ConfigException(file, "name", $"another agent file already uses the name '{agent.Name}'");
            }
        }
        return new LoadedConfig(paths, app, mcp, agents);
    }

    /// <summary>Reads and validates one agent file.</summary>
    internal static AgentConfig ReadAgent(string file, AppConfig app)
    {
        var agent = Read<AgentConfig>(file)!;
        Validate(file, agent, app);
        return agent;
    }

    static T? Read<T>(string file) where T : class
    {
        if (!File.Exists(file)) return null;
        string text = File.ReadAllText(file);
        bool jsonc = file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase);
        try
        {
            return JsonSerializer.Deserialize<T>(text, jsonc ? JsonOptions : StrictOptions)
                ?? throw new ConfigException(file, null, "the file is empty or null");
        }
        catch (JsonException e)
        {
            if (!jsonc && FirstCommentLine(text) is { } line)
                throw new ConfigException(file, null, $"line {line}: a .json file can't have comments; rename it to .jsonc to keep comments");
            throw new ConfigException(file, FieldOf(e.Path), Describe(e));
        }
    }

    /// <summary>A <c>.json</c> file is plain JSON: no comments, no trailing commas.</summary>
    static JsonSerializerOptions StrictOptions { get; } = new(JsonOptions) { ReadCommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false };

    /// <summary>The line (from 1) of the first comment in the text, or null when it has none or isn't JSON at all.</summary>
    static int? FirstCommentLine(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
        try
        {
            while (reader.Read())
                if (reader.TokenType == JsonTokenType.Comment)
                    return 1 + bytes.Take((int)reader.TokenStartIndex).Count(b => b == (byte)'\n');
        }
        catch (JsonException) { }
        return null;
    }

    static string? FieldOf(string? jsonPath) =>
        string.IsNullOrEmpty(jsonPath) || jsonPath == "$" ? null : jsonPath.StartsWith("$.") ? jsonPath[2..] : jsonPath;

    // System.Text.Json appends "Path: … | LineNumber: …" to its own messages; keep the reason and the line.
    static string Describe(JsonException e)
    {
        string message = e.Message;
        int at = message.IndexOf(" Path: ", StringComparison.Ordinal);
        if (at >= 0) message = message[..at];
        return e.LineNumber is { } line ? $"{message} (line {line + 1})" : message;
    }

    static void Validate(string file, AppConfig app)
    {
        foreach (var (name, provider) in app.Providers)
            if (provider.Type == ProviderType.OpenAI && string.IsNullOrWhiteSpace(provider.BaseUrl))
                throw new ConfigException(file, $"providers.{name}.baseUrl", "is required for an openai provider");
        foreach (var (name, model) in app.Models)
        {
            if (!app.Providers.ContainsKey(model.Provider))
                throw new ConfigException(file, $"models.{name}.provider", $"unknown provider '{model.Provider}'");
            if (string.IsNullOrWhiteSpace(model.Id))
                throw new ConfigException(file, $"models.{name}.id", "is required");
            if (model.ContextWindow is <= 0)
                throw new ConfigException(file, $"models.{name}.contextWindow", "must be above 0");
            if (model.MaxOutputTokens <= 0)
                throw new ConfigException(file, $"models.{name}.maxOutputTokens", "must be above 0");
            if (model.CompactAt is <= 0 or > 1)
                throw new ConfigException(file, $"models.{name}.compactAt", "must be a share of the context window, above 0 and at most 1");
            if (model.ReasoningLevels?.Budgets is { } budgets)
                foreach (var (level, budget) in budgets)
                    if (budget < 1024 || budget >= model.MaxOutputTokens)
                        throw new ConfigException(file, $"models.{name}.reasoningLevels.{level}", $"a thinking budget must be at least 1024 and below maxOutputTokens ({model.MaxOutputTokens})");
            if (model.ReasoningEffort is { } effort && model.ReasoningLevels is { } levels && !levels.Names.Contains(effort))
                throw new ConfigException(file, $"models.{name}.reasoningEffort", $"'{effort}' is not one of reasoningLevels ({string.Join(", ", levels.Names)})");
        }
        if (app.Defaults.Model is { } defaultModel && !app.Models.ContainsKey(defaultModel))
            throw new ConfigException(file, "defaults.model", $"unknown model '{defaultModel}'");
        if (app.Search is { } search)
        {
            if (!string.Equals(search.Provider, "tavily", StringComparison.OrdinalIgnoreCase))
                throw new ConfigException(file, "search.provider", $"unknown provider '{search.Provider}' (providers: tavily)");
            if (search.ApiKey is null)
                throw new ConfigException(file, "search.apiKey", "is required, as a {env:NAME} or {file:path} reference");
        }
        if (app.TitleModel is { } titleModel && !app.Models.ContainsKey(titleModel))
            throw new ConfigException(file, "titleModel", $"unknown model '{titleModel}'");
        if (app.Defaults.CompactAt is <= 0 or > 1)
            throw new ConfigException(file, "defaults.compactAt", "must be a share of the context window, above 0 and at most 1");
    }

    static void Validate(string file, McpConfig mcp)
    {
        foreach (var (name, server) in mcp.Servers)
        {
            if (server.Type == McpTransport.Stdio && string.IsNullOrWhiteSpace(server.Command))
                throw new ConfigException(file, $"servers.{name}.command", "is required for a stdio server");
            if (server.Type == McpTransport.Http && !EnvReference.Contains(server.Url ?? "") && !Uri.TryCreate(server.Url, UriKind.Absolute, out _))
                throw new ConfigException(file, $"servers.{name}.url", "must be an absolute URL for an http server");
        }
    }

    static void Validate(string file, AgentConfig agent, AppConfig app)
    {
        if (string.IsNullOrWhiteSpace(agent.Name))
            throw new ConfigException(file, "name", "is required");
        if (agent.Model is { } model && !app.Models.ContainsKey(model))
            throw new ConfigException(file, "model", $"unknown model '{model}'");
        for (int i = 0; i < (agent.Subagent?.Models.Count ?? 0); i++)
            if (!app.Models.ContainsKey(agent.Subagent!.Models[i]))
                throw new ConfigException(file, $"subagent.models[{i}]", $"unknown model '{agent.Subagent.Models[i]}'");
        if (agent.SystemPrompt is not null && agent.SystemPromptFile is not null)
            throw new ConfigException(file, "systemPromptFile", "give either systemPrompt or systemPromptFile, not both");
        foreach (var (hookEvent, hooks) in agent.Hooks)
        {
            if (!HookEvents.Contains(hookEvent))
                throw new ConfigException(file, $"hooks.{hookEvent}", $"unknown event (events: {string.Join(", ", HookEvents)})");
            for (int i = 0; i < hooks.Count; i++)
                if (string.IsNullOrWhiteSpace(hooks[i].Command))
                    throw new ConfigException(file, $"hooks.{hookEvent}[{i}].command", "is required");
        }
        if (agent.Compaction.At is <= 0 or > 1)
            throw new ConfigException(file, "compaction.at", "must be a share of the context window, above 0 and at most 1");
        if (agent.Compaction.KeepSteps < 1)
            throw new ConfigException(file, "compaction.keepSteps", "must be 1 or more");
        if (agent.Compaction.Prompt is not null && agent.Compaction.PromptFile is not null)
            throw new ConfigException(file, "compaction.promptFile", "give either compaction.prompt or compaction.promptFile, not both");
        if (agent.OnOutputLimit.MaxRetries < 0)
            throw new ConfigException(file, "onOutputLimit.maxRetries", "must be 0 or more");
        if (agent.OnOutputLimit.Action == OutputLimitAction.Retry && string.IsNullOrWhiteSpace(agent.OnOutputLimit.Message))
            throw new ConfigException(file, "onOutputLimit.message", "is required when the action is retry");
        if (agent.Limits.MaxSteps is <= 0)
            throw new ConfigException(file, "limits.maxSteps", "must be above 0");
        if (agent.Limits.MaxToolCalls is <= 0)
            throw new ConfigException(file, "limits.maxToolCalls", "must be above 0");
        if (agent.Limits.MaxWallTime is { } wall && wall <= TimeSpan.Zero)
            throw new ConfigException(file, "limits.maxWallTime", "must be above 0");
    }
}
