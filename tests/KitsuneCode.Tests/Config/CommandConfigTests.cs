using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>The <c>commands</c> table of an agent file: what loads, and what is left out with a warning.</summary>
public class CommandConfigTests
{
    private const string Good = """
        "create_dir": {
          "description": "Create a folder",
          "tool": "bash",
          "arguments": { "dir": { "type": "path", "description": "The folder" } },
          "parameters": { "command": "mkdir {@dir}" }
        }
        """;

    [Fact]
    public void A_well_formed_command_loads_with_everything_it_declares()
    {
        var agent = Read(
            """
            "run_script": {
              "description": "Runs a prepared script",
              "tool": "mcp__kitsune-lua__run_lua",
              "arguments": {
                "file": { "type": "path", "description": "The file", "quote": "\"", "escape": "\\" },
                "times": { "type": "number", "description": "How often", "default": 3 },
                "note": { "type": "string", "description": "A note", "default": "x" },
                "flags": { "type": "shell", "description": "Options" }
              },
              "parameters": { "code": "run({@file}, {@times}, {@note}) {@flags}", "timeout": 5 }
            }
            """,
            out _);

        var command = Assert.Single(agent.Commands).Value;
        Assert.Empty(agent.Warnings);
        Assert.Equal("Runs a prepared script", command.Description);
        Assert.Equal("mcp__kitsune-lua__run_lua", command.Tool);
        Assert.Equal(ArgumentKind.Path, command.Arguments["file"].Kind);
        Assert.Equal("\"", command.Arguments["file"].Quote);
        Assert.Equal("\\", command.Arguments["file"].Escape);
        Assert.Equal(3, command.Arguments["times"].Default!.Value.GetInt32());
        Assert.Equal(ArgumentKind.Shell, command.Arguments["flags"].Kind);
        Assert.Equal(["file", "times", "note", "flags"], CommandCheck.PlaceholdersIn(command));
    }

    [Theory]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": {}, "parameters": { "command": "mkdir {@dir}" } }
        """,
        "{@dir} names no argument")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "dir": { "type": "path" } }, "parameters": { "command": "ls" } }
        """,
        "argument 'dir' is not used by any parameter")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "dir": { "type": "folder" } }, "parameters": { "command": "mkdir {@dir}" } }
        """,
        "argument 'dir' has the type 'folder'")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "dir": {} }, "parameters": { "command": "mkdir {@dir}" } }
        """,
        "argument 'dir' has the type ''")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "w": { "type": "shell", "quote": "'" } }, "parameters": { "command": "ls {@w}" } }
        """,
        "quote and escape do not apply to a shell argument")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "d": { "type": "path", "escape": "\\" } }, "parameters": { "command": "ls {@d}" } }
        """,
        "quote and escape do not apply to a path in a command that wraps bash")]
    [InlineData(
        """
        "x": { "tool": "nothing", "arguments": {}, "parameters": {} }
        """,
        "the tool 'nothing' does not exist")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": {}, "parameters": { "cmd": "ls" } }
        """,
        "the tool bash has no parameter 'cmd'")]
    [InlineData(
        """
        "read": { "tool": "bash", "arguments": {}, "parameters": { "command": "ls" } }
        """,
        "'read' is already the name of a tool")]
    [InlineData(
        """
        "mcp__lua__run": { "tool": "bash", "arguments": {}, "parameters": { "command": "ls" } }
        """,
        "is already the name of a tool")]
    [InlineData(
        """
        "two words": { "tool": "bash", "arguments": {}, "parameters": { "command": "ls" } }
        """,
        "the name must be 1 to 64 letters, digits, _ or -")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "s": { "type": "string", "quote": "\"", "escape": "\\" } }, "parameters": { "command": "echo {@s}" } }
        """,
        "do not make a string safe for bash")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "s": { "type": "string", "quote": "'" } }, "parameters": { "command": "echo {@s}" } }
        """,
        "do not make a string safe for bash")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "n": { "type": "number", "default": "five" } }, "parameters": { "command": "sleep {@n}" } }
        """,
        "argument 'n': the default must be a number")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "s": { "type": "shell", "default": 5 } }, "parameters": { "command": "echo {@s}" } }
        """,
        "argument 's': the default must be a string")]
    [InlineData(
        """
        "x": { "tool": "bash", "arguments": { "d": { "type": "path", "default": true } }, "parameters": { "command": "ls {@d}" } }
        """,
        "argument 'd': the default must be a string")]
    [InlineData(
        """
        "outer": { "tool": "good", "arguments": {}, "parameters": {} }
        """,
        "a command cannot wrap another command")]
    public void A_malformed_command_is_left_out_with_a_warning_naming_the_file_and_the_command_and_the_rest_still_loads(string malformed, string problem)
    {
        var agent = Read($"{Good.Replace("create_dir", "good")}, {malformed}", out string file);

        Assert.Equal(["good"], agent.Commands.Keys);
        string warning = Assert.Single(agent.Warnings);
        Assert.StartsWith($"{file}: commands.", warning);
        Assert.Contains(problem, warning);
        Assert.Equal("builder", agent.Name);
    }

    [Fact]
    public void A_string_without_quote_stays_allowed_in_a_bash_command_and_so_does_a_number_with_one_and_a_quoted_string_for_another_tool()
    {
        var agent = Read(
            """
            "raw": { "tool": "bash", "arguments": { "s": { "type": "string" } }, "parameters": { "command": "echo {@s}" } },
            "num": { "tool": "bash", "arguments": { "n": { "type": "number", "quote": "\"", "default": 5 } }, "parameters": { "command": "sleep {@n}" } },
            "lua": { "tool": "mcp__lua__run", "arguments": { "s": { "type": "string", "quote": "\"", "escape": "\\" } }, "parameters": { "code": "say({@s})" } }
            """,
            out _);
        Assert.Empty(agent.Warnings);
        Assert.Equal(["raw", "num", "lua"], agent.Commands.Keys);
    }

    [Fact]
    public void An_agent_without_commands_has_none_and_no_warnings()
    {
        var agent = Read(string.Empty, out _);
        Assert.Empty(agent.Commands);
        Assert.Empty(agent.Warnings);
    }

    [Fact]
    public void A_placeholder_nested_in_a_parameter_counts_as_used()
    {
        var agent = Read(
            """
            "x": { "tool": "bash", "arguments": { "n": { "type": "string" } }, "parameters": { "command": { "list": ["a {@n}"] } } }
            """,
            out _);
        Assert.Empty(agent.Warnings);
        Assert.Single(agent.Commands);
    }

    private static AgentConfig Read(string commands, out string file)
    {
        using var dir = new TempDir();
        file = dir.File("agent.json", $$"""{ "name": "builder", "commands": { {{commands}} } }""");
        return ConfigLoader.ReadAgent(file);
    }
}
