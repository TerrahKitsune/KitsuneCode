using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

public static class ConfigLoader
{
    public const string NoProvidersMessage = "no providers: run kc to add one, or add providers/<name>.json";

    public static readonly string[] HookEvents =
        ["SessionStart", "PreToolUse", "PostToolUse", "PostToolUseFailure", "PreCompact", "PostCompact", "Stop"];

    private const string OffOnlyOnAServer = "\"off\" is only for a whole MCP server, on a key such as \"mcp__<server>__*\"; use \"allow\", \"ask\" or \"deny\"";

    // The serializer refuses a null where a property takes none, but not as an entry of a list or a map.
    private const string IsNull = "is null; write the value or leave the entry out";

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static LoadedConfig Load(KitsunePaths paths)
    {
        RejectOldShape(paths.ConfigFile);
        var app = Read<AppConfig>(paths.ConfigFile) ?? new AppConfig();
        ReadProviders(paths, app);
        Validate(paths.ConfigFile, app);
        var mcp = Read<McpConfig>(paths.McpFile) ?? new McpConfig();
        Validate(paths.McpFile, mcp);

        var agents = new Dictionary<string, AgentConfig>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(paths.AgentsDir))
        {
            foreach (var file in ConfigFiles(paths.AgentsDir))
            {
                var agent = ReadAgent(file);
                if (!agents.TryAdd(agent.Name, agent))
                {
                    throw new ConfigException(file, "name", $"another agent file already uses the name '{agent.Name}'");
                }
            }
        }

        // A secret kept in the environment stays out of the processes the agent starts: the shell, hooks and MCP servers.
        foreach (var agent in agents.Values)
        {
            KeepSecretsOutOfProcesses(agent, app, mcp);
        }

        return new LoadedConfig(paths, app, mcp, agents);
    }

    /// <summary>The variables the config reads secrets from are removed from what the agent starts: the shell, hooks and MCP servers.</summary>
    internal static void KeepSecretsOutOfProcesses(AgentConfig agent, AppConfig app, McpConfig mcp)
    {
        foreach (var name in SecretEnvironment(app, mcp).Where(n => !agent.EnvRemove.Contains(n, StringComparer.OrdinalIgnoreCase)))
        {
            agent.EnvRemove.Add(name);
        }
    }

    /// <summary>The <c>.json</c> and <c>.jsonc</c> files of a folder in name order; one name with both extensions is an error naming both.</summary>
    internal static List<string> ConfigFiles(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }

        var files = Directory.EnumerateFiles(folder).Where(KitsunePaths.IsConfigFile).Order().ToList();
        foreach (var twin in files.GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            throw new ConfigException(twin.First(), null, $"{Path.GetFileName(twin.Last())} exists too; keep only one of the two");
        }

        return files;
    }

    /// <summary>Reads and validates one agent file.</summary>
    internal static AgentConfig ReadAgent(string file)
    {
        var agent = Read<AgentConfig>(file)!;
        agent.File = file;
        Validate(file, agent);
        CommandCheck.Apply(file, agent);
        return agent;
    }

    /// <summary>Reads a config file. Both extensions are read leniently: comments and trailing commas are skipped, whoever wrote the file.</summary>
    /// <typeparam name="T">The shape the file is read into.</typeparam>
    internal static T? Read<T>(string file)
        where T : class
    {
        if (!File.Exists(file))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(file), JsonOptions)
                ?? throw new ConfigException(file, null, "the file is empty or null");
        }
        catch (JsonException e)
        {
            throw new ConfigException(file, FieldOf(e.Path), Describe(e));
        }
    }

    /// <summary>What is wrong with one server of <c>mcp.json</c>: the field and the problem, or null when nothing is.</summary>
    internal static (string Field, string Problem)? ServerProblem(McpServerConfig server)
    {
        if (server.Type == McpTransport.Stdio && string.IsNullOrWhiteSpace(server.Command))
        {
            return ("command", "is required for a stdio server");
        }

        if (server.TimeoutMs <= 0)
        {
            return ("timeoutMs", "must be above 0");
        }

        if (server.Type == McpTransport.Http && !EnvReference.Contains(server.Url ?? string.Empty) && !Uri.TryCreate(server.Url, UriKind.Absolute, out _))
        {
            return ("url", "must be an absolute URL for an http server");
        }

        return null;
    }

    /// <summary>The variables the config reads secrets from: provider and search keys, and an MCP server's <c>env</c> or header value that is one whole <c>{env:NAME}</c> (a path or a setting named in a command is not a secret).</summary>
    private static IEnumerable<string> SecretEnvironment(AppConfig app, McpConfig mcp)
    {
        var secrets = app.Providers.Values.Select(p => p.ApiKey).Append(app.Search?.ApiKey).OfType<SecretRef>().Where(s => s.Kind == SecretKind.Env).Select(s => s.Target);
        var wholeReferences = mcp.Servers.Values.SelectMany(s => s.Headers.Values.Concat(s.Env.Values)).Select(EnvReference.WholeName).OfType<string>();
        return secrets.Concat(wholeReferences).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Providers and models moved to <c>providers\</c>; a config that still has them is an error, not read.</summary>
    private static void RejectOldShape(string file)
    {
        if (!File.Exists(file))
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject config
                && (config.ContainsKey("providers") || config.ContainsKey("models")))
            {
                throw new ConfigException(file, config.ContainsKey("providers") ? "providers" : "models", "providers and models now live in providers\\<name>.json; move them there");
            }
        }
        catch (JsonException) { } // the normal read reports it, naming the line
    }

    /// <summary>
    /// Reads <c>providers\*.json|jsonc</c>: each file is a provider named after it, with its models. A model's name is <c>provider/key</c>, so
    /// two files may use the same key.
    /// </summary>
    private static void ReadProviders(KitsunePaths paths, AppConfig app)
    {
        foreach (var file in ConfigFiles(paths.ProvidersDir))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            var shape = Read<ProviderFileShape>(file)!;
            ValidateProvider(file, shape);
            app.Providers[name] = shape.Connection;
            app.ProviderFiles[name] = file;
            foreach (var (key, model) in shape.Models ?? [])
            {
                model.Provider = name;
                model.Key = key;
                app.Models[AppConfig.ModelName(name, key)] = model;
            }
        }
    }

    private static void ValidateProvider(string file, ProviderFileShape shape)
    {
        if (shape.Connection.Type is ProviderType.OpenAI or ProviderType.Single && string.IsNullOrWhiteSpace(shape.Connection.BaseUrl))
        {
            throw new ConfigException(file, "connection.baseUrl", $"is required for {(shape.Connection.Type == ProviderType.Single ? "a single" : "an openai")} provider");
        }

        if (shape.Connection.Type == ProviderType.Single && shape.Models is not null)
        {
            throw new ConfigException(file, "models", "a single provider takes no models: its one model is whatever its server has loaded");
        }

        if (shape.Connection.Type == ProviderType.DeepSeek && shape.Connection.BaseUrl is not null)
        {
            throw new ConfigException(file, "connection.baseUrl", $"a deepseek provider has a fixed address ({ProviderConfig.DeepSeekAddress}); remove baseUrl");
        }

        if (!string.IsNullOrWhiteSpace(shape.Connection.BaseUrl) && !Providers.ProviderHttp.IsValidBaseUrl(shape.Connection.BaseUrl))
        {
            throw new ConfigException(file, "connection.baseUrl", "must start with http:// or https://");
        }

        if (shape.Connection.CacheLifetime is not null && shape.Connection.Type != ProviderType.Anthropic)
        {
            throw new ConfigException(file, "connection.cacheLifetime", "is only for an anthropic provider");
        }

        foreach (var (name, model) in shape.Models ?? [])
        {
            if (model is null)
            {
                throw new ConfigException(file, $"models.{name}", IsNull);
            }

            if (string.IsNullOrWhiteSpace(model.Id))
            {
                throw new ConfigException(file, $"models.{name}.id", "is required");
            }

            if (model.ContextWindow is <= 0)
            {
                throw new ConfigException(file, $"models.{name}.contextWindow", "must be above 0");
            }

            if (model.MaxOutputTokens <= 0)
            {
                throw new ConfigException(file, $"models.{name}.maxOutputTokens", "must be above 0");
            }

            if (model.CompactAt is <= 0 or > 1)
            {
                throw new ConfigException(file, $"models.{name}.compactAt", "must be a share of the context window, above 0 and at most 1");
            }

            if (model.ReasoningLevels?.Budgets is { } budgets)
            {
                foreach (var (level, budget) in budgets)
                    if (budget < 1024 || budget >= model.MaxOutputTokens)
                    {
                        throw new ConfigException(file, $"models.{name}.reasoningLevels.{level}", $"a thinking budget must be at least 1024 and below maxOutputTokens ({model.MaxOutputTokens})");
                    }
            }

            if (model.ReasoningEffort is { } effort && model.ReasoningLevels is { } levels && !levels.Names.Contains(effort))
            {
                throw new ConfigException(file, $"models.{name}.reasoningEffort", $"'{effort}' is not one of reasoningLevels ({string.Join(", ", levels.Names)})");
            }
        }
    }

    private static string? FieldOf(string? jsonPath) =>
        string.IsNullOrEmpty(jsonPath) || jsonPath == "$" ? null : jsonPath.StartsWith("$.") ? jsonPath[2..] : jsonPath;

    // System.Text.Json appends "Path: … | LineNumber: …" to its own messages; keep the reason and the line.
    private static string Describe(JsonException e)
    {
        string message = e.Message;
        int at = message.IndexOf(" Path: ", StringComparison.Ordinal);
        if (at >= 0)
        {
            message = message[..at];
        }

        return e.LineNumber is { } line ? $"{message} (line {line + 1})" : message;
    }

    private static void Validate(string file, AppConfig app)
    {
        if (app.Defaults.Model is { } defaultModel && !app.IsAvailable(defaultModel))
        {
            string where = !app.Models.TryGetValue(defaultModel, out var model)
                ? $"no file in {Path.GetDirectoryName(file)}{Path.DirectorySeparatorChar}providers defines it"
                : $"it is disabled in {app.ProviderFiles[model.Provider]}";
            throw new ConfigException(file, "defaults.model", $"the default model '{defaultModel}' is not available: {where}.{app.FullNameHint(defaultModel)}");
        }
        if (app.Search is { } search)
        {
            if (!string.Equals(search.Provider, "tavily", StringComparison.OrdinalIgnoreCase))
            {
                throw new ConfigException(file, "search.provider", $"unknown provider '{search.Provider}' (providers: tavily)");
            }

            if (search.ApiKey is null)
            {
                throw new ConfigException(file, "search.apiKey", "is required, as a {env:NAME} or {file:path} reference");
            }
        }
        if (app.TitleModel is { } titleModel && app.Find(titleModel) is null)
        {
            throw new ConfigException(file, "titleModel", $"unknown model '{titleModel}'.{app.FullNameHint(titleModel)}");
        }

        if (app.Defaults.CompactAt is <= 0 or > 1)
        {
            throw new ConfigException(file, "defaults.compactAt", "must be a share of the context window, above 0 and at most 1");
        }
    }

    private static void Validate(string file, McpConfig mcp)
    {
        foreach (var (name, server) in mcp.Servers)
        {
            if (server is null)
            {
                throw new ConfigException(file, $"servers.{name}", IsNull);
            }

            if (ServerProblem(server) is (var field, var problem))
            {
                throw new ConfigException(file, $"servers.{name}.{field}", problem);
            }
        }
    }

    private static void Validate(string file, AgentConfig agent)
    {
        if (string.IsNullOrWhiteSpace(agent.Name))
        {
            throw new ConfigException(file, "name", "is required");
        }

        if (agent.Color is not null && !AgentColor.TryParse(agent.Color, out _))
        {
            throw new ConfigException(file, "color", $"agent '{agent.Name}' has the colour '{agent.Color}'; it must be hex, like \"#5fafff\"");
        }

        // An agent's model, and the models in delegateModels, may be gone or disabled: the session then uses the default model, with a notice.
        if (agent.SystemPrompt is not null && agent.SystemPromptFile is not null)
        {
            throw new ConfigException(file, "systemPromptFile", "give either systemPrompt or systemPromptFile, not both");
        }

        foreach (var (hookEvent, hooks) in agent.Hooks)
        {
            if (!HookEvents.Contains(hookEvent))
            {
                throw new ConfigException(file, $"hooks.{hookEvent}", $"unknown event (events: {string.Join(", ", HookEvents)})");
            }

            if (hooks is null)
            {
                throw new ConfigException(file, $"hooks.{hookEvent}", IsNull);
            }

            for (int i = 0; i < hooks.Count; i++)
            {
                if (hooks[i] is null)
                {
                    throw new ConfigException(file, $"hooks.{hookEvent}[{i}]", IsNull);
                }

                if (string.IsNullOrWhiteSpace(hooks[i].Command))
                {
                    throw new ConfigException(file, $"hooks.{hookEvent}[{i}].command", "is required");
                }
            }
        }
        foreach (var key in agent.Tools.Keys)
        {
            if (key.StartsWith(McpServers.ToolPrefix, StringComparison.Ordinal) && !McpToolDefinitions.IsMatchableKey(key))
            {
                throw new ConfigException(file, $"tools.{key}", "MCP tool names use only letters, digits, _ and -; write any other character as _, as the model sees the name");
            }
        }

        foreach (var (key, value) in agent.Tools)
            if (value == Permission.Off && PermissionRules.ServerOfWildcard(key) is null)
            {
                throw new ConfigException(file, $"tools.{key}", OffOnlyOnAServer);
            }

        foreach (var (key, value) in agent.ChildPermissions)
            if (value == Permission.Off)
            {
                throw new ConfigException(file, $"childPermissions.{key}", OffOnlyOnAServer);
            }

        if (agent.ExternalPaths == Permission.Off)
        {
            throw new ConfigException(file, "externalPaths", OffOnlyOnAServer);
        }

        if (agent.Compaction.At is <= 0 or > 1)
        {
            throw new ConfigException(file, "compaction.at", "must be a share of the context window, above 0 and at most 1");
        }

        if (agent.Compaction.KeepSteps < 1)
        {
            throw new ConfigException(file, "compaction.keepSteps", "must be 1 or more");
        }

        if (agent.Compaction.Prompt is not null && agent.Compaction.PromptFile is not null)
        {
            throw new ConfigException(file, "compaction.promptFile", "give either compaction.prompt or compaction.promptFile, not both");
        }

        if (agent.OnOutputLimit.MaxRetries < 0)
        {
            throw new ConfigException(file, "onOutputLimit.maxRetries", "must be 0 or more");
        }

        if (agent.OnOutputLimit.Action == OutputLimitAction.Retry && string.IsNullOrWhiteSpace(agent.OnOutputLimit.Message))
        {
            throw new ConfigException(file, "onOutputLimit.message", "is required when the action is retry");
        }

        if (agent.Limits.MaxSteps is <= 0)
        {
            throw new ConfigException(file, "limits.maxSteps", "must be above 0");
        }

        if (agent.Limits.MaxToolCalls is <= 0)
        {
            throw new ConfigException(file, "limits.maxToolCalls", "must be above 0");
        }
    }
}
