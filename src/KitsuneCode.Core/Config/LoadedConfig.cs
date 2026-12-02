namespace KitsuneCode.Core.Config;

/// <summary>Everything read from the config folder.</summary>
public sealed class LoadedConfig(KitsunePaths paths, AppConfig app, McpConfig mcp, IReadOnlyDictionary<string, AgentConfig> agents)
{
    public KitsunePaths Paths { get; } = paths;
    public AppConfig App { get; } = app;
    public McpConfig Mcp { get; } = mcp;
    public IReadOnlyDictionary<string, AgentConfig> Agents { get; } = agents;

    public AgentConfig Agent(string name) =>
        Agents.TryGetValue(name, out var agent) ? agent : throw new ConfigException(Path.Combine(Paths.AgentsDir, name + ".json"), null, $"no agent named '{name}' (agents: {string.Join(", ", Agents.Keys.Order())})");

    public ModelConfig Model(string name) =>
        App.Find(name) ?? throw new ConfigException(Paths.ProvidersDir, "models", $"no model named '{name}' (models: {string.Join(", ", App.Models.Keys.Order())}).{App.FullNameHint(name)}");
}
