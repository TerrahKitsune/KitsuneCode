using System.Text;
using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Mcp;
using Terminal.Gui.App;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// <c>/mcp</c>: the MCP servers with their state, and per server the tools it reports (live or cached) with enable and disable; connect,
/// disconnect, add and remove. Changes to <c>mcp.json</c> go through <see cref="McpStore"/> (so a <c>.jsonc</c> file is refused) and reach
/// the open session at once; connect and disconnect are this session's only and are never written.
/// </summary>
internal sealed class McpDialogs(IApplication app, KitsunePaths paths, AgentSession session, ConsoleCommands commands, Action<string> say, Action changed)
{
    internal const string NotApplied = "The change is saved in mcp.json, but this session has not taken it yet: it was waiting for a server that is connecting. "
        + "A new session has it, and so does this one after your next change here.";

    private const string AddRow = "+ Add a server";

    private static readonly Dictionary<char, string> ServerKeys = new() { ['a'] = "add", ['r'] = "remove", ['c'] = "connect", ['d'] = "disconnect", ['s'] = "signout" };
    private static readonly Dictionary<char, string> ToolKeys = new() { ['e'] = "enable", ['d'] = "disable", ['c'] = "connect" };

    private readonly McpStore _store = new(paths, session.Log);

    private McpServers Servers => session.Mcp;

    public void Menu()
    {
        int selected = 0;
        while (true)
        {
            var servers = Servers.Status().OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
            var rows = servers.Select(Row).Append(AddRow).ToList();
            var pick = Dialogs.Pick(app, "MCP servers", "Enter opens a server · a adds one · r removes · c connects, reconnects or signs in · d disconnects (this session only) · s signs out · Esc closes", rows, ServerKeys, selected);
            if (pick is not var (action, index))
            {
                return;
            }

            selected = index;
            if (action == "add" || (index == servers.Count && action == "open"))
            {
                Add();
                continue;
            }
            if (index == servers.Count)
            {
                continue;
            }

            string name = servers[index].Name;
            switch (action)
            {
                case "remove":
                    Remove(name);
                    break;
                case "connect":
                    Connect(name);
                    break;
                case "disconnect":
                    Disconnect(name);
                    break;
                case "signout":
                    SignOut(servers[index]);
                    break;
                default:
                    ServerMenu(name);
                    break;
            }
        }
    }

    /// <summary>The lines of <see cref="ShowTool"/>, wrapped to <paramref name="width"/>: the description, then each parameter with its type, whether it is required and its description.</summary>
    internal static List<string> ToolText(McpReportedTool tool, int width)
    {
        List<string> lines = [.. TranscriptView.Wrap(tool.Description is { Length: > 0 } d ? d : "(no description)", width), string.Empty];
        var schema = tool.InputSchema;
        var required = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array ? names.EnumerateArray().Select(n => n.GetString()).ToHashSet() : [];
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object || !properties.EnumerateObject().Any())
        {
            lines.Add("No parameters.");
            return lines;
        }
        lines.Add("Parameters:");
        foreach (var parameter in properties.EnumerateObject())
        {
            lines.Add($"  {parameter.Name}  {TypeOf(parameter.Value)}  {(required.Contains(parameter.Name) ? "required" : "optional")}");
            if (parameter.Value.ValueKind == JsonValueKind.Object && parameter.Value.TryGetProperty("description", out var text) && text.ValueKind == JsonValueKind.String && text.GetString() is { Length: > 0 } description)
            {
                lines.AddRange(TranscriptView.Wrap(description, width - 6).Select(l => "      " + l));
            }
        }
        return lines;
    }

    /// <summary>Words separated by spaces; double or single quotes keep spaces in a word and are removed. A backslash is a path character, not an escape.</summary>
    internal static List<string> SplitCommandLine(string line)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool inWord = false;
        char? quote = null;
        foreach (char c in line)
        {
            if (quote is { } open)
            {
                if (c == open)
                {
                    quote = null;
                }
                else
                {
                    word.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                inWord = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (inWord)
                {
                    words.Add(word.ToString());
                }

                word.Clear();
                inWord = false;
            }
            else
            {
                word.Append(c);
                inWord = true;
            }
        }
        if (inWord)
        {
            words.Add(word.ToString());
        }

        return words;
    }

    private static string Row(McpServerStatus s) =>
        $"{s.Name,-16} {(s.Transport == McpTransport.Http ? "http" : "stdio"),-6} {State(s.State),-13} {s.ToolCount,3} tools{(s.ToolsFromCache ? " (cached)" : string.Empty)}{(s.SignedIn ? " signed in" : string.Empty)}{(s.Error is null ? string.Empty : $"  {OneLine(s.Error)}")}";

    private static string State(McpServerState state) => state switch
    {
        McpServerState.NotStarted => "not started",
        McpServerState.NeedsSignIn => "needs sign-in",
        _ => state.ToString().ToLowerInvariant(),
    };

    /// <summary>A parameter's <c>type</c>: a name, or several joined with <c>|</c>; <c>any</c> when the schema names none.</summary>
    private static string TypeOf(JsonElement parameter) =>
        parameter.ValueKind != JsonValueKind.Object || !parameter.TryGetProperty("type", out var type) ? "any" : type.ValueKind == JsonValueKind.Array ? string.Join("|", type.EnumerateArray().Select(t => t.ToString())) : type.ToString();

    private static string OneLine(string? text) => (text ?? string.Empty).ReplaceLineEndings(" ").Trim();

    private void ServerMenu(string name)
    {
        int selected = 0;
        while (true)
        {
            if (!Servers.Status().Any(s => s.Name == name))
            {
                return;
            }

            // What this session applies, which the file only matches once a change has reached the session.
            var disabled = Servers.DisabledTools(name);
            var tools = Servers.ReportedTools(name);
            var status = Servers.Status().Single(s => s.Name == name);
            if (tools.Count == 0)
            {
                if (!Dialogs.Confirm(app, name, $"{name} has not reported any tools yet ({State(status.State)}{(status.Error is null ? string.Empty : $": {OneLine(status.Error)}")}). Connect it now?", "Connect"))
                {
                    return;
                }

                Connect(name);
                if (Servers.ReportedTools(name).Count == 0)
                {
                    return;
                }

                continue;
            }
            var rows = tools.Select(t => $"{(disabled.Contains(t.Name) ? "disabled" : "enabled"),-9} {t.Name,-28} {OneLine(t.Description)}").ToList();
            string help = $"{name}: {State(status.State)}{(status.ToolsFromCache ? ", tools from the cache" : string.Empty)}. Enter shows a tool in full · e enables · d disables (saved in mcp.json) · c reconnects · Esc goes back";
            var pick = Dialogs.Pick(app, $"Tools of {name}", help, rows, ToolKeys, selected);
            if (pick is not var (action, index))
            {
                return;
            }

            selected = index;
            switch (action)
            {
                case "enable":
                    Change(() => _store.SetToolDisabled(name, tools[index].Name, false));
                    break;
                case "disable":
                    Change(() => _store.SetToolDisabled(name, tools[index].Name, true));
                    break;
                case "open":
                    ShowTool(tools[index]);
                    break;
                case "connect":
                    Connect(name);
                    break;
            }
        }
    }

    /// <summary>One tool as its server reported it, read-only: the whole description, then each parameter. Esc goes back.</summary>
    private void ShowTool(McpReportedTool tool)
    {
        int width = Math.Max(20, (Dialogs.ScreenSize(app).Width * 85 / 100) - 4);
        Dialogs.Pick(app, tool.Name, "Esc goes back", ToolText(tool, width));
    }

    private void Add()
    {
        string? name = Dialogs.Ask(app, "Add MCP server", "Name (its tools are named mcp__<name>__<tool>):");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        int? type = Dialogs.Choose(app, "Add MCP server", "How kc reaches it (stdio: a program kc starts; http: a server at a URL):", "stdio", "http");
        if (type is null)
        {
            return;
        }

        var server = new McpServerConfig { Type = type == 1 ? McpTransport.Http : McpTransport.Stdio };
        if (server.Type == McpTransport.Http)
        {
            string? url = Dialogs.Ask(app, "Add MCP server", "URL (for example http://127.0.0.1:8770/mcp):");
            if (url is null)
            {
                return;
            }

            server.Url = url.Trim();
        }
        else
        {
            string? line = Dialogs.Ask(app, "Add MCP server", "Command and its arguments, as on a command line (quote an argument that has spaces):");
            if (line is null)
            {
                return;
            }

            var words = SplitCommandLine(line);
            server.Command = words.FirstOrDefault();
            server.Args = [.. words.Skip(1)];
        }
        if (Change(() => _store.AddServer(name, server)))
        {
            say($"Added {name.Trim()}. It starts when an agent that uses its tools runs; c connects it now. env, headers and timeoutMs are set in mcp.json by hand.");
        }
    }

    private void Remove(string name)
    {
        bool used = session.OfferedTools.Any(t => t.Name.StartsWith(McpServers.ToolNamePrefix(name), StringComparison.Ordinal));
        string message = $"Remove {name} from mcp.json?"
            + (used ? $" The agent {session.Agent.Name} uses it: its tools leave this session's tool definitions and the prompt cache starts over." : string.Empty);
        if (Dialogs.Confirm(app, "Remove MCP server", message, "Remove"))
        {
            Change(() => _store.RemoveServer(name));
        }
    }

    private void Connect(string name)
    {
        string waiting = Servers.Status().FirstOrDefault(s => s.Name == name) switch
        {
            { State: McpServerState.NeedsSignIn } => $"Signing in to {name} in your browser… (Esc cancels)",
            { Transport: McpTransport.Http } => $"Connecting {name}, or signing in in your browser… (Esc cancels)",
            _ => $"Connecting {name}… (Esc cancels)",
        };
        var (finished, result) = Dialogs.Wait(app, name, waiting, ct => commands.Mcp("connect", name, ct, maySignIn: true));
        if (!finished || result is null)
        {
            say($"Connecting {name} was cancelled.");
            return;
        }
        if (Servers.Status().FirstOrDefault(s => s.Name == name) is { State: not McpServerState.Connected } status)
        {
            say(status.State == McpServerState.NeedsSignIn ? $"{name}: the sign-in was not finished. c tries again." : $"{name} did not connect: {status.Error}");
        }
    }

    /// <summary>Signs out of a server at once (signing in again undoes it); a server without a saved sign-in has nothing to sign out of.</summary>
    private void SignOut(McpServerStatus server)
    {
        if (!server.SignedIn)
        {
            return;
        }

        var (finished, failure) = Dialogs.Wait(app, server.Name, $"Signing out of {server.Name}…", ct => SignOutAsync(server.Name, ct));
        if (!finished)
        {
            say($"Signing out of {server.Name} was cancelled.");
        }
        else if (failure is not null)
        {
            say($"Signing out of {server.Name} failed: {failure}");
        }
        else
        {
            say($"Signed out of {server.Name}. c signs in again.");
        }
    }

    /// <summary>Why the sign out failed (its saved sign-in could not be deleted), or null when it was done.</summary>
    private async Task<string?> SignOutAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            await Servers.SignOutAsync(name, cancellationToken);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    private void Disconnect(string name)
    {
        var (finished, result) = Dialogs.Wait(app, name, $"Disconnecting {name}…", ct => commands.Mcp("disconnect", name, ct));
        if (finished && result is not null)
        {
            say($"{result.Text} c connects it again.");
        }
    }

    /// <summary>
    /// Makes a change to <c>mcp.json</c> and brings the open session in line with it. True when both happened. What the store refuses, and a
    /// change the session has not taken because the user stopped waiting for it, are told to the user.
    /// </summary>
    private bool Change(Action change)
    {
        McpConfig saved;
        try
        {
            change();
            saved = ConfigLoader.Load(paths).Mcp;
            changed();
        }
        catch (McpStoreException e)
        {
            say(e.Message);
            return false;
        }
        catch (ConfigException e)
        {
            say(e.Message);
            return false;
        }
        catch (IOException e)
        {
            say($"Could not write the file: {e.Message}");
            return false;
        }
        var (applied, _) = Dialogs.Wait(app, "MCP servers", "Applying the change… (Esc stops waiting)", async ct =>
        {
            await Servers.ApplyAsync(saved, ct);
            return true;
        });
        if (applied)
        {
            return true;
        }

        say(NotApplied);
        return false;
    }
}
