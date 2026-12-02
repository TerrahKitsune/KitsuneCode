using System.Text.Json;
using KitsuneCode.Cli;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Skills;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Skills;

public class SkillTests
{
    [Fact]
    public void Frontmatter_is_read_and_unknown_fields_are_ignored()
    {
        using var dir = new TempDir();
        var catalog = SkillCatalog.Load([new SkillSource { Folder = SkillsFolder(dir) }]);
        Assert.Equal(["fox-facts", "lint"], catalog.Skills.Select(s => s.Name));
        Assert.Equal("Answers questions about foxes", catalog.Find("fox-facts")!.Description);
        Assert.Equal("Runs the linter and fixes warnings", catalog.Find("LINT")!.Description);
        Assert.StartsWith("# Fox facts", catalog.Find("fox-facts")!.Body);
        Assert.Equal("# Skills\n\nWhen one of these skills applies to the task, load its instructions with the skill tool first.\n\n- fox-facts: Answers questions about foxes\n- lint: Runs the linter and fixes warnings", catalog.PromptSection());
    }

    [Fact]
    public void Names_filter_and_the_first_folder_wins()
    {
        using var dir = new TempDir();
        string first = SkillsFolder(dir);
        dir.File("other/fox-facts/SKILL.md", "---\nname: fox-facts\ndescription: impostor\n---\nNo.");
        dir.File("other/extra/SKILL.md", "---\nname: extra\ndescription: x\n---\nx");
        var catalog = SkillCatalog.Load([new SkillSource { Folder = first, Names = ["fox-facts"] }, new SkillSource { Folder = dir.Combine("other") }]);
        Assert.Equal(["fox-facts", "extra"], catalog.Skills.Select(s => s.Name));
        Assert.Equal("Answers questions about foxes", catalog.Find("fox-facts")!.Description);
    }

    [Fact]
    public async Task Listed_for_an_agent_that_names_the_folder_absent_otherwise_and_loaded_by_the_skill_tool()
    {
        using var skills = new TempDir();
        string folder = SkillsFolder(skills).Replace('\\', '/');
        using var h = new SessionHarness(paths =>
        {
            File.WriteAllText(Path.Combine(paths.AgentsDir, "skilled.json"), $$"""{ "name": "skilled", "systemPrompt": "base", "environment": false, "tools": { "read": "allow" }, "externalPaths": "deny", "skills": ["{{folder}}"] }""");
            File.WriteAllText(Path.Combine(paths.AgentsDir, "plain.json"), """{ "name": "plain", "systemPrompt": "base", "environment": false, "tools": { "read": "allow" } }""");
        });
        var services = h.Services();
        h.ToolBoxFactory = (profile, session) =>
            ((Func<AgentProfile, AgentSession, ToolBox>)SessionWiring.Services(services.Config, services.Store, new HttpClient(), new DenyingPermissionPrompt(), new FixedElicitationAnswer("decline")).Tools)(profile, session);
        string factsPath = Path.Combine(skills.Path, "skills", "fox-facts", "facts.txt").Replace('\\', '/');
        h.Provider.ToolCall("skill", """{"name":"fox-facts"}""")
            .ToolCall("read", JsonSerializer.Serialize(new { filePath = factsPath }), "call-2")
            .Text("Foxes are canids.")
            .Text("plain answer");

        using (var skilled = h.NewSession("skilled"))
        {
            await skilled.RunAsync("tell me about foxes", CancellationToken.None);
            var first = h.Provider.Requests[0];
            Assert.StartsWith("base\n\n# Skills\n\n", first.SystemPrompt);
            Assert.Contains("- fox-facts: Answers questions about foxes", first.SystemPrompt);
            Assert.Contains(first.Tools, t => t.Name == "skill");
            var calls = h.Store.Messages(skilled.Id).SelectMany(m => m.ToolCalls).ToList();
            Assert.StartsWith("Skill fox-facts (folder: ", calls[0].Output);
            Assert.Contains("Read facts.txt in this folder", calls[0].Output);
            Assert.Equal("1: Foxes are canids.\n\n(End of file - total 1 lines)", calls[1].Output); // readable though externalPaths is deny
        }
        using (var plain = h.NewSession("plain"))
        {
            await plain.RunAsync("hi", CancellationToken.None);
            var request = h.Provider.Requests[^1];
            Assert.Equal("base", request.SystemPrompt);
            Assert.DoesNotContain(request.Tools, t => t.Name == "skill");
        }
    }

    [Fact]
    public async Task Skill_folders_are_not_writable_through_the_exception()
    {
        // The temp folder is free for every tool, so the skills folder sits outside it for this test.
        string folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "kc-skilltest-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "write": "allow" }, "externalPaths": "deny" }""", ConfigLoader.JsonOptions)!;
        var box = new GatedToolBox(agent, () => [new Core.Tools.BuiltIn.WriteTool(new Core.Tools.BuiltIn.FileReadTracker())], new SessionPermissions(), new DenyingPermissionPrompt(), null, [folder]);
        using var work = new TempDir();
        var context = new ToolContext { WorkingFolder = work.Path, SessionLogDir = work.Combine("log"), CallId = "c" };
        var result = await box.RunAsync("write", JsonSerializer.SerializeToElement(new { filePath = Path.Combine(folder, "x.txt"), content = "x" }), context, CancellationToken.None);
        Assert.True(result.Denied);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>A skills folder with "fox-facts" (Claude Code style, with an extra field) and "lint" (block description).</summary>
    private static string SkillsFolder(TempDir dir)
    {
        dir.File("skills/fox-facts/SKILL.md", """
            ---
            name: fox-facts
            description: "Answers questions about foxes"
            allowed-tools: Read, Grep
            ---
            # Fox facts

            Read facts.txt in this folder, then answer.
            """);
        dir.File("skills/fox-facts/facts.txt", "Foxes are canids.");
        dir.File("skills/lint/SKILL.md", """
            ---
            description: >
              Runs the linter
              and fixes warnings
            ---
            Run the linter.
            """);
        dir.File("skills/not-a-skill/readme.txt", "no SKILL.md here");
        return dir.Combine("skills");
    }
}
