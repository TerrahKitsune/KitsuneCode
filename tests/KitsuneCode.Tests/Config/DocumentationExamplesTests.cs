using System.Text.RegularExpressions;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

public partial class DocumentationExamplesTests
{
    [Fact]
    public void The_config_files_shown_in_the_documentation_load_together()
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

        using var home = new TempDir();
        var shownIn = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string document in Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md").Prepend(Path.Combine(root, "README.md")))
        {
            foreach (Match example in NamedExample().Matches(File.ReadAllText(document)))
            {
                string path = example.Groups["path"].Value;

                // The examples are one config folder, so two documents can't show different files of one name.
                Assert.False(shownIn.TryGetValue(path, out var other), $"{path} is shown in both {other} and {Path.GetFileName(document)}");
                shownIn[path] = Path.GetFileName(document);
                home.File(path, example.Groups["json"].Value);
            }
        }

        var config = ConfigLoader.Load(new KitsunePaths(home.Path));

        Assert.Contains("config.json", shownIn.Keys);
        Assert.Contains("mcp.json", shownIn.Keys);
        Assert.Equal(shownIn.Keys.Count(p => p.StartsWith("providers/")), config.App.Providers.Count);
        Assert.Equal(shownIn.Keys.Count(p => p.StartsWith("agents/")), config.Agents.Count);
        Assert.NotEmpty(config.App.Providers);
        Assert.NotEmpty(config.Agents);
        Assert.All(config.Agents.Values, agent => Assert.Empty(agent.Warnings));
    }

    /// <summary>A JSON block whose fence names the config file it shows: <c>```json providers/example.json</c>.</summary>
    [GeneratedRegex(@"^```json[ \t]+(?<path>\S+)[ \t]*\r?\n(?<json>.*?)^```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex NamedExample();
}
