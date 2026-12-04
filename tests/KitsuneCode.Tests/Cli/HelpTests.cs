using System.Text.RegularExpressions;
using KitsuneCode.Cli;
using KitsuneCode.Cli.Commands;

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
        string? root = SourceRoot();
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

    [Fact]
    public void The_help_of_a_command_for_a_running_session_names_the_options_it_takes_and_no_others()
    {
        var wrong = ControlCommands.Options.SelectMany(command => Differences($"kc help {command.Key}", Help.For(command.Key) ?? string.Empty, command.Key, command.Value));

        Assert.Empty(wrong);
    }

    [Fact]
    public void The_command_line_document_names_for_each_command_for_a_running_session_the_options_it_takes_and_no_others()
    {
        string? root = SourceRoot();
        if (root is null)
        {
            Assert.Skip("The source folder isn't next to the test run.");
        }

        string document = File.ReadAllText(Path.Combine(root, "docs", "cli.md")).ReplaceLineEndings("\n");
        var wrong = ControlCommands.Options.SelectMany(command => Differences($"docs/cli.md, kc {command.Key}", Section(document, command.Key), command.Key, command.Value));

        Assert.Empty(wrong);
    }

    private static string? SourceRoot()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "KitsuneCode.sln")))
        {
            root = Path.GetDirectoryName(root);
        }

        return root;
    }

    /// <summary>The part of the document under the heading that names <paramref name="command"/>, up to the next heading of its level.</summary>
    private static string Section(string document, string command)
    {
        var heading = Regex.Match(document, $@"^## .*\bkc {command}\b.*$", RegexOptions.Multiline);
        if (!heading.Success)
        {
            return string.Empty;
        }

        int end = document.IndexOf("\n## ", heading.Index + heading.Length, StringComparison.Ordinal);
        return end < 0 ? document[heading.Index..] : document[heading.Index..end];
    }

    /// <summary>
    /// The options <paramref name="text"/> should name and doesn't, and those it names that the command doesn't take. An option written
    /// right after another command (<c>kc export --text</c>) is that command's. <c>kc sessions</c> is two commands in one text, so the
    /// options of the list of stored sessions are not counted against it.
    /// </summary>
    private static IEnumerable<string> Differences(string where, string text, string command, IReadOnlyList<string> options)
    {
        var named = Option().Matches(text).Select(m => m.Value).ToHashSet();
        var missing = options.Where(option => !named.Contains(option)).Select(option => $"{where}: {option} is missing");

        string ownText = OptionsOfACommand().Replace(text, mention => mention.Groups[1].Value == command ? mention.Value : string.Empty);
        var extra = Option().Matches(ownText).Select(m => m.Value).Distinct()
            .Where(option => command != "sessions" && option != ControlCommands.JsonOption && !options.Contains(option))
            .Select(option => $"{where}: {option} is not an option of the command");

        return missing.Concat(extra);
    }

    /// <summary>A command where the overview lists it: at the start of a line or of a column, not in a sentence.</summary>
    [GeneratedRegex(@"(?<=^\s*|\s{2})kc ([a-z]+)\b", RegexOptions.Multiline)]
    private static partial Regex CommandMention();

    [GeneratedRegex(@"--[a-z][a-z-]*")]
    private static partial Regex Option();

    /// <summary>A command with the options written right after it, as in a sentence that points at another command.</summary>
    [GeneratedRegex(@"\bkc ([a-z]+)(?: (?:--[a-z][a-z-]*|<[^>\n]*>))+")]
    private static partial Regex OptionsOfACommand();
}
