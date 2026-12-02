using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Skills;
using KitsuneCode.Core.Tools;
using Terminal.Gui.App;

namespace KitsuneCode.Cli.Ui;

internal enum ToolRowKind
{
    Heading,
    BuiltIn,
    Server,
    McpTool,
    Pattern
}

/// <summary>
/// <c>/agent</c>: the agents, where Enter switches, <c>c</c> copies an agent to a new one (a name, a colour, then its tools screen), and
/// <c>t</c> opens an agent's tools: every built-in tool and every tool of the servers in
/// <c>mcp.json</c>, each with its effective value. A change is written to the agent's file at once through <see cref="AgentStore"/>
/// (so a <c>.jsonc</c> file is refused); for the open session's agent, it is applied on leaving the tools screen.
/// </summary>
/// <param name="app">The application the dialogs run in.</param>
/// <param name="config">The config as last read.</param>
/// <param name="session">The open session.</param>
/// <param name="say">Tells the user something.</param>
/// <param name="changed">Reads the config again after a write.</param>
/// <param name="applyToSession">Brings the open session in line with its agent's changed file, and tells the user.</param>
internal sealed class AgentDialogs(IApplication app, Func<LoadedConfig> config, AgentSession session, Action<string> say, Action changed, Action applyToSession)
{
    private const string PatternsHeading = "Hand-written patterns (edit the file to change them)";
    private const string TypeHex = "Type a hex…";

    private static readonly Dictionary<char, string> AgentKeys = new() { ['t'] = "tools", ['c'] = "copy" };
    private static readonly Dictionary<char, string> ToolKeys = new() { ['a'] = "allow", ['k'] = "ask", ['d'] = "deny", ['o'] = "off", ['i'] = "inherit" };

    /// <summary>The agent list; returns the agent Enter picked, to switch to, or null.</summary>
    public string? Menu()
    {
        int selected = -1;
        string? highlight = null;
        while (true)
        {
            var agents = config().Agents.Values.OrderBy(a => a.Name).ToList(); // the order Tab uses
            if (highlight is not null)
            {
                selected = agents.FindIndex(a => a.Name.Equals(highlight, StringComparison.OrdinalIgnoreCase));
            }

            if (selected < 0)
            {
                selected = agents.FindIndex(a => a.Name == session.Agent.Name);
            }

            highlight = null;
            var pick = Dialogs.Pick(
                app,
                "Agent",
                "Enter switches · t edits the agent's tools · c copies it to a new agent · Esc closes",
                [.. agents.Select(a => $"{a.Name,-16} {a.Description}")],
                AgentKeys,
                selected);
            if (pick is not var (action, index))
            {
                return null;
            }

            selected = index;
            if (action == "open")
            {
                return agents[index].Name;
            }

            if (action == "tools")
            {
                Tools(agents[index].Name);
            }
            else if (Copy(agents[index]) is { } created)
            {
                Tools(created);
                highlight = created;
            }
        }
    }

    /// <summary>
    /// The rows: a <c>Built-in</c> group, then each server and its tools, then the hand-written patterns (any other key with a <c>*</c>),
    /// read-only. Every value is the effective one, as <see cref="PermissionRules.For"/> gives it.
    /// </summary>
    internal static List<ToolRow> Rows(IReadOnlyDictionary<string, Permission> tools, IEnumerable<string> builtIn, IEnumerable<(string Name, IReadOnlyList<string> Tools)> servers)
    {
        List<ToolRow> rows = [new(ToolRowKind.Heading, "Built-in")];
        rows.AddRange(builtIn.Select(name => new ToolRow(ToolRowKind.BuiltIn, name, Word(PermissionRules.For(tools, name) ?? Permission.Deny), name)));
        var serverKeys = new HashSet<string>();
        foreach (var (name, serverTools) in servers)
        {
            string key = ServerKey(name);
            serverKeys.Add(key);
            rows.Add(new ToolRow(ToolRowKind.Server, name, ServerValue(tools, key), key));
            rows.AddRange(serverTools.Select(tool => new ToolRow(ToolRowKind.McpTool, tool, McpToolValue(tools, tool), tool)));
        }
        var patterns = tools.Where(t => t.Key.Contains('*') && !serverKeys.Contains(t.Key)).ToList();
        if (patterns.Count > 0)
        {
            rows.Add(new ToolRow(ToolRowKind.Heading, PatternsHeading));
            rows.AddRange(patterns.Select(p => new ToolRow(ToolRowKind.Pattern, p.Key, Word(p.Value), p.Key)));
        }
        return rows;
    }

    internal static string Text(ToolRow row) => row.Kind switch
    {
        ToolRowKind.Heading => row.Name,
        ToolRowKind.Server => $"{row.Name + " (MCP server)",-42} {row.Value}",
        _ => $"  {row.Name,-40} {row.Value}",
    };

    /// <summary>
    /// What a key writes for a row: the <c>tools</c> key and its new value (null removes it), or null when the key does not apply to the row
    /// or would leave the file as it is.
    /// </summary>
    internal static (string Key, Permission? Value)? Write(ToolRow row, string action, IReadOnlyDictionary<string, Permission> tools)
    {
        bool editable = row.Kind is ToolRowKind.BuiltIn or ToolRowKind.Server or ToolRowKind.McpTool;
        Permission? value;
        switch (action)
        {
            case "allow" when editable:
                value = Permission.Allow;
                break;
            case "ask" when editable:
                value = Permission.Ask;
                break;
            case "deny" when row.Kind == ToolRowKind.BuiltIn:
                value = DenyForBuiltIn(row.Key, tools);
                break;
            case "deny" when editable:
                value = Permission.Deny;
                break;
            case "off" when row.Kind == ToolRowKind.Server:
                value = Permission.Off;
                break;
            case "inherit" when row.Kind == ToolRowKind.McpTool:
                value = null;
                break;
            default: return null;
        }
        Permission? current = tools.TryGetValue(row.Key, out var entry) ? entry : null;
        return current == value ? null : (row.Key, value);
    }

    private static Terminal.Gui.Drawing.Color? Ink(string? hex) =>
        AgentColor.TryParse(hex, out var rgb) ? new Terminal.Gui.Drawing.Color(rgb.R, rgb.G, rgb.B) : null;

    private static string ServerKey(string server) => McpServers.ToolNamePrefix(server) + "*";

    /// <summary>The server's own entry, else what a broader wildcard (such as <c>mcp__*</c>) gives its key, else deny.</summary>
    private static string ServerValue(IReadOnlyDictionary<string, Permission> tools, string key) =>
        tools.TryGetValue(key, out var own) ? Word(own) : Inherited(tools, key) ?? Word(Permission.Deny);

    private static string? Inherited(IReadOnlyDictionary<string, Permission> tools, string key) =>
        PermissionRules.Source(tools, key) is { } source ? $"inherit ({Word(tools[source])}, {source})" : null;

    private static string McpToolValue(IReadOnlyDictionary<string, Permission> tools, string tool)
    {
        if (PermissionRules.For(tools, tool) == Permission.Off)
        {
            return Word(Permission.Off);
        }

        if (tools.TryGetValue(tool, out var exact))
        {
            return Word(exact);
        }

        return Inherited(tools, tool) ?? "inherit (deny, unlisted)";
    }

    private static string Word(Permission value) => value.ToString().ToLowerInvariant();

    /// <summary>Unlisted means deny, so the entry goes; unless a hand-written wildcard would still give the tool something else.</summary>
    private static Permission? DenyForBuiltIn(string tool, IReadOnlyDictionary<string, Permission> tools)
    {
        var without = tools.Where(t => t.Key != tool).ToDictionary();
        return PermissionRules.For(without, tool) is null or Permission.Deny ? null : Permission.Deny;
    }

    /// <summary>A name, then a colour, then the copy is written; returns the new agent's name, or null when nothing was written.</summary>
    private string? Copy(AgentConfig source)
    {
        if (source.File is not { } file)
        {
            say($"The agent {source.Name} has no file to copy.");
            return null;
        }
        string prompt = $"Name of the new agent, a copy of {source.Name} (letters, digits, - and _):"
            + (AgentStore.CopyLosesComments(file) ? $" {Path.GetFileName(file)} has comments; the copy is a .json file without them." : string.Empty);
        string name = source.Name + "-copy";
        while (true)
        {
            if (Dialogs.Ask(app, "New agent", prompt, name) is not { } typed)
            {
                return null;
            }

            name = typed;
            if (AgentStore.NameRefusal(config(), name) is not { } refusal)
            {
                break;
            }

            say(refusal);
        }
        if (!PickColor(name, out var color))
        {
            return null;
        }

        try
        {
            AgentStore.Copy(config(), source.Name, name, color);
            changed();
            return name;
        }
        catch (Exception e) when (e is AgentStoreException or ConfigException or IOException or UnauthorizedAccessException)
        {
            say(e.Message);
            return null;
        }
    }

    /// <summary>The new agent's colour, or null for none; false when cancelled. Random is chosen when the list opens, so its row shows it.</summary>
    private bool PickColor(string agentName, out string? color)
    {
        string random = AgentColor.Pick(config().Agents.Values.Select(a => a.Color), Random.Shared);
        List<(string Text, string? Hex)> rows = [($"Random ({random})", random), .. AgentColor.Palette.Select(c => (c, (string?)c)), (TypeHex, null), ("None (no colour)", null)];
        color = null;
        var pick = Dialogs.Pick(
            app,
            $"Colour of {agentName}",
            "Enter picks · Esc cancels (nothing is written)",
            [.. rows.Select(r => r.Text)],
            colors: [.. rows.Select(r => Ink(r.Hex))]);
        if (pick is not var (_, index))
        {
            return false;
        }

        if (rows[index].Text != TypeHex)
        {
            color = rows[index].Hex;
            return true;
        }
        string typed = "#";
        while (true)
        {
            if (Dialogs.Ask(app, $"Colour of {agentName}", "A colour as #rrggbb:", typed) is not { } text)
            {
                return false;
            }

            typed = text;
            if (AgentColor.TryParse(text, out _))
            {
                color = text;
                return true;
            }
            say($"'{text}' is not a colour: it must be hex, like \"#5fafff\".");
        }
    }

    private void Tools(string agentName)
    {
        var agent = config().Agent(agentName);
        if (agent.File is not { } file)
        {
            say($"The agent {agentName} has no file to write.");
            return;
        }
        if (AgentStore.Refusal(file) is { } refusal)
        {
            say(refusal);
            return;
        }
        bool open = agentName.Equals(session.Agent.Name, StringComparison.OrdinalIgnoreCase), edited = false;
        string help = $"a allow · k ask · d deny · o off (a server) · i inherit (an MCP tool) · saved in {Path.GetFileName(file)} at once · Esc goes back"
            + (open ? "\nThe open session's agent: changes apply from the next request, and the prompt cache starts over." : string.Empty);
        int selected = 0;
        while (true)
        {
            var rows = Rows(config().Agent(agentName).Tools, BuiltInTools(), Servers());
            var pick = Dialogs.Pick(app, $"Tools of {agentName}", help, [.. rows.Select(Text)], ToolKeys, selected);
            if (pick is not var (action, index))
            {
                break;
            }

            selected = index;
            if (Write(rows[index], action, config().Agent(agentName).Tools) is not var (key, value))
            {
                continue;
            }

            try
            {
                AgentStore.SetTool(file, key, value);
                edited = true;
                changed();
            }
            catch (Exception e) when (e is AgentStoreException or ConfigException or IOException or UnauthorizedAccessException)
            {
                say(e.Message);
            }
        }
        if (edited && open)
        {
            applyToSession();
        }
    }

    /// <summary>The built-in tools this session has, in its order: neither MCP tools nor the ones every agent has without asking (skills).</summary>
    private List<string> BuiltInTools() =>
        [.. session.AvailableTools.Where(t => t is not IImplicitTool && !t.Name.StartsWith(McpServers.ToolPrefix, StringComparison.Ordinal)).Select(t => t.Name)];

    /// <summary>The servers of <c>mcp.json</c> by name, each with the tools it reported (live or cached).</summary>
    private List<(string Name, IReadOnlyList<string> Tools)> Servers() =>
        [.. config().Mcp.Servers.Keys.Order(StringComparer.Ordinal).Select(name => (name, session.Mcp.ToolNames(name)))];
}
