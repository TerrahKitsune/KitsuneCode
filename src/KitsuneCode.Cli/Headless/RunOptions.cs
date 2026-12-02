using KitsuneCode.Core.Config;

namespace KitsuneCode.Cli.Headless;

internal sealed class RunOptions
{
    public const string Latest = "\0latest";

    public string? Agent { get; private set; }
    public string? Model { get; private set; }

    /// <summary>A session id, <see cref="Latest"/> for <c>--continue</c>, or null for a new session.</summary>
    public string? Resume { get; private set; }
    public string Cwd { get; private set; } = Directory.GetCurrentDirectory();
    public RunLimits Limits { get; } = new();
    public string Elicitation { get; private set; } = "decline";

    /// <summary>Stay alive between turns and wait for kc send, kc answer and kc end.</summary>
    public bool Interactive { get; private set; }

    /// <summary>The session that started this one with the session tools (an internal option, not in --help): the run ends when that session's process does.</summary>
    public string? Parent { get; private set; }

    /// <summary>The title of a new session (an internal option, for children started with a title).</summary>
    public string? Title { get; private set; }
    public TimeSpan? IdleTimeout { get; private set; }

    public static RunOptions Parse(string[] args)
    {
        var options = new RunOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new UsageException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--agent":
                    options.Agent = Value();
                    break;
                case "--model":
                    options.Model = Value();
                    break;
                case "--session":
                    if (options.Resume is not null)
                    {
                        throw new UsageException("give --session or --continue, not both.");
                    }

                    options.Resume = Value();
                    break;
                case "--continue":
                    if (options.Resume is not null)
                    {
                        throw new UsageException("give --session or --continue, not both.");
                    }

                    options.Resume = Latest;
                    break;
                case "--cwd":
                    options.Cwd = Path.GetFullPath(Value());
                    break;
                case "--max-wall-time":
                    options.Limits.MaxWallTime = Duration.TryParse(Value(), out var wall) ? wall : throw new UsageException("--max-wall-time takes a duration such as 45m, 90s or 2h.");
                    break;
                case "--max-tool-calls":
                    options.Limits.MaxToolCalls = Count(Value(), "--max-tool-calls");
                    break;
                case "--elicitation":
                    options.Elicitation = Value() is var answer && answer is "decline" or "cancel" ? answer : throw new UsageException("--elicitation takes decline or cancel.");
                    break;
                case "--max-steps":
                    options.Limits.MaxSteps = Count(Value(), "--max-steps");
                    break;
                case "--cli-interactive":
                    options.Interactive = true;
                    break;
                case "--parent":
                    options.Parent = Value();
                    break;
                case "--title":
                    options.Title = Value();
                    break;
                case "--idle-timeout":
                    options.IdleTimeout = Duration.TryParse(Value(), out var idle) ? idle : throw new UsageException("--idle-timeout takes a duration such as 30m, 90s or 2h.");
                    break;
                default: throw new UsageException($"unknown argument {args[i]}.");
            }
        }
        if (options.IdleTimeout is not null && !options.Interactive)
        {
            throw new UsageException("--idle-timeout needs --cli-interactive.");
        }

        if (options.Parent is not null && !options.Interactive)
        {
            throw new UsageException("--parent needs --cli-interactive.");
        }

        return options;
    }

    /// <summary>When <c>--agent</c> is a file, adds that agent to the config and selects it by name.</summary>
    public LoadedConfig WithAgentFile(LoadedConfig config)
    {
        if (Agent is not { } value || !AgentFile.IsPath(value))
        {
            return config;
        }

        config = AgentFile.Add(config, value, out string name);
        Agent = name;
        return config;
    }

    private static int Count(string text, string flag) =>
        int.TryParse(text, out int n) && n > 0 ? n : throw new UsageException($"{flag} takes a positive whole number.");
}
