using System.Text.Json;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Skills;

public sealed class SkillTool(SkillCatalog catalog) : IImplicitTool
{
    public const string ToolName = "skill";

    public string Name => ToolName;

    public string Description =>
        "Load a skill's full instructions by name (the skills are listed in the system prompt). The result is the skill's " +
        "instructions and its folder; files the instructions mention are in that folder and can be read with the read tool.";

    public JsonElement Parameters { get; } = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": { "name": { "type": "string", "description": "The skill's name, as listed in the system prompt" } },
          "required": ["name"]
        }
        """).RootElement.Clone();

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string name = ToolArgs.OptionalString(input, "name") ?? string.Empty;
        if (catalog.Find(name) is not { } skill)
        {
            return Task.FromResult(ToolResult.Error($"No skill named '{name}'. Skills: {string.Join(", ", catalog.Skills.Select(s => s.Name))}."));
        }

        return Task.FromResult(new ToolResult($"Skill {skill.Name} (folder: {skill.Folder})\n\n{skill.Body}"));
    }
}
