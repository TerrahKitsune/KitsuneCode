using System.Text;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Skills;

/// <summary>A skill: a folder with a <c>SKILL.md</c> (Claude Code's format).</summary>
public sealed record Skill(string Name, string Description, string Folder, string Body);

/// <summary>The skills an agent can use, from the folders its <c>skills</c> setting lists. The first folder wins on a name clash.</summary>
public sealed class SkillCatalog
{
    public IReadOnlyList<Skill> Skills { get; }
    /// <summary>The configured skills folders, readable by the file tools even when outside paths are denied.</summary>
    public IReadOnlyList<string> Folders { get; }

    SkillCatalog(IReadOnlyList<Skill> skills, IReadOnlyList<string> folders)
    {
        Skills = skills;
        Folders = folders;
    }

    public static readonly SkillCatalog Empty = new([], []);

    public Skill? Find(string name) => Skills.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static SkillCatalog Load(IEnumerable<SkillSource> sources)
    {
        var skills = new List<Skill>();
        var folders = new List<string>();
        foreach (var source in sources)
        {
            string root = Path.GetFullPath(KitsunePaths.Expand(source.Folder));
            folders.Add(root);
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
            {
                string file = Path.Combine(dir, "SKILL.md");
                if (!File.Exists(file)) continue;
                Skill skill;
                try { skill = Parse(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; } // one unreadable skill is not a reason to load none
                if (source.Names is { } names && !names.Contains(skill.Name, StringComparer.OrdinalIgnoreCase)) continue;
                if (skills.Any(s => s.Name.Equals(skill.Name, StringComparison.OrdinalIgnoreCase))) continue;
                skills.Add(skill);
            }
        }
        return new SkillCatalog(skills, folders);
    }

    /// <summary>
    /// Reads <c>name</c> and <c>description</c> from the YAML frontmatter (plain, quoted, or <c>|</c>/<c>&gt;</c> block
    /// values); other fields are ignored. Without a name, the folder name is used.
    /// </summary>
    public static Skill Parse(string file)
    {
        var lines = File.ReadAllText(file).Replace("\r\n", "\n").Split('\n');
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int bodyStart = 0;
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            int end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
            if (end > 0)
            {
                for (int i = 1; i < end; i++)
                {
                    var line = lines[i];
                    if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line.TrimStart().StartsWith('#')) continue;
                    int colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    string key = line[..colon].Trim();
                    string value = line[(colon + 1)..].Trim();
                    if (value is "|" or ">" or "|-" or ">-")
                    {
                        var block = new List<string>();
                        while (i + 1 < end && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0]))) block.Add(lines[++i].Trim());
                        value = string.Join(value.StartsWith('|') ? "\n" : " ", block).Trim();
                    }
                    else if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
                    {
                        value = value[1..^1].Replace("\\\"", "\"").Replace("''", "'");
                    }
                    fields[key] = value;
                }
                bodyStart = end + 1;
            }
        }
        string folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        string name = fields.GetValueOrDefault("name") is { Length: > 0 } n ? n : Path.GetFileName(folder);
        string body = string.Join("\n", lines.Skip(bodyStart)).Trim();
        return new Skill(name, fields.GetValueOrDefault("description") ?? "", folder, body);
    }

    /// <summary>The system prompt section listing the skills; null when there are none.</summary>
    public string? PromptSection()
    {
        if (Skills.Count == 0) return null;
        var text = new StringBuilder("# Skills\n\nWhen one of these skills applies to the task, load its instructions with the skill tool first.\n\n");
        foreach (var skill in Skills) text.Append($"- {skill.Name}: {skill.Description.ReplaceLineEndings(" ")}\n");
        return text.ToString().TrimEnd();
    }
}

/// <summary>A tool that an agent gets without listing it, allowed: the <c>skill</c> tool for agents with skills folders.</summary>
public interface IImplicitTool : ITool;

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
        string name = ToolArgs.OptionalString(input, "name") ?? "";
        if (catalog.Find(name) is not { } skill)
            return Task.FromResult(ToolResult.Error($"No skill named '{name}'. Skills: {string.Join(", ", catalog.Skills.Select(s => s.Name))}."));
        return Task.FromResult(new ToolResult($"Skill {skill.Name} (folder: {skill.Folder})\n\n{skill.Body}"));
    }
}
