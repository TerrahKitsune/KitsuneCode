using System.Text.RegularExpressions;
using KitsuneCode.Cli;

namespace KitsuneCode.Tests.Cli;

/// <summary><c>kc --help</c>, the help of each command, and the document that describes the same commands.</summary>
public partial class HelpTests
{
    [Theory]
    [InlineData(new[] { "run", "--help" }, "run")]
    [InlineData(new[] { "send", "-h" }, "send")]
    [InlineData(new[] { "help", "answer" }, "answer")]
    [InlineData(new[] { "help", "nonsense" }, "nonsense")]
    public void Help_for_one_command_is_asked_for_after_the_command_or_with_help_before_it(string[] args, string command)
    {
        Assert.Equal(command, Help.RequestedTopic(args));
    }

    [Theory]
    [InlineData]
    [InlineData("--help")]
    [InlineData("run")]
    [InlineData("--session", "--help")]
    [InlineData("send", "ses_1", "--help")]
    public void Other_arguments_ask_for_no_command_help(params string[] args)
    {
        Assert.Null(Help.RequestedTopic(args));
    }

    [Fact]
    public void Every_command_the_overview_lists_has_its_own_help_that_starts_with_how_it_is_written()
    {
        var listed = CommandMention().Matches(Help.Text).Select(m => m.Groups[1].Value).Where(c => c != "help").Distinct().ToList();

        Assert.NotEmpty(listed);
        Assert.All(listed, command => Assert.StartsWith("kc ", Help.For(command) ?? $"no help for {command}"));
        Assert.Null(Help.For("nonsense"));
    }

    [Fact]
    public void The_command_line_document_covers_every_command_and_every_option_the_help_names()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "KitsuneCode.sln")))
        {
            root = Path.GetDirectoryName(root);
        }

        if (root is null)
        {
            Assert.Skip("The source folder isn't next to the test run.");
        }

        string document = File.ReadAllText(Path.Combine(root, "docs", "cli.md"));

        var missing = Help.Commands.Where(command => !document.Contains($"kc {command}")).Select(command => $"kc {command}")
            .Concat(Help.Commands.SelectMany(command => Option().Matches(Help.For(command)!).Select(m => m.Value)).Distinct().Where(option => !document.Contains(option)))
            .Concat(Option().Matches(Help.Text).Select(m => m.Value).Distinct().Where(option => !document.Contains(option)));

        Assert.Empty(missing);
    }

    /// <summary>A command where the overview lists it: at the start of a line or of a column, not in a sentence.</summary>
    [GeneratedRegex(@"(?<=^\s*|\s{2})kc ([a-z]+)\b", RegexOptions.Multiline)]
    private static partial Regex CommandMention();

    [GeneratedRegex(@"--[a-z][a-z-]*")]
    private static partial Regex Option();
}
