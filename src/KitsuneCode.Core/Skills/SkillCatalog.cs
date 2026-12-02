using System.Text;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Skills;

/// <summary>The skills an agent can use, from the folders its <c>skills</c> setting lists. The first folder wins on a name clash.</summary>
public sealed class SkillCatalog
{
    public static readonly SkillCatalog Empty = new([], []);

    private SkillCatalog(IReadOnlyList<Skill> skills, IReadOnlyList<string> folders)
    {
        Skills = skills;
        Folders = folders;
    }

    public IReadOnlyList<Skill> Skills { get; }

    /// <summary>The configured skills folders, readable by the file tools even when outside paths are denied.</summary>
    public IReadOnlyList<string> Folders { get; }

    public static SkillCatalog Load(IEnumerable<SkillSource> sources)
    {
        var skills = new List<Skill>();
        var folders = new List<string>();
        foreach (var source in sources)
        {
            string root = Path.GetFullPath(KitsunePaths.Expand(source.Folder));
            folders.Add(root);
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
            {
                string file = Path.Combine(dir, "SKILL.md");
                if (!File.Exists(file))
                {
                    continue;
                }

                Skill skill;
                try
                {
                    skill = Parse(file);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    continue;
                } // one unreadable skill is not a reason to load none
                if (source.Names is { } names && !names.Contains(skill.Name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (skills.Any(s => s.Name.Equals(skill.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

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
                    if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line.TrimStart().StartsWith('#'))
                    {
                        continue;
                    }

                    int colon = line.IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }

                    string key = line[..colon].Trim();
                    string value = line[(colon + 1)..].Trim();
                    if (value is "|" or ">" or "|-" or ">-")
                    {
                        var block = new List<string>();
                        while (i + 1 < end && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                        {
                            block.Add(lines[++i].Trim());
                        }

                        value = string.Join(value.StartsWith('|') ? "\n" : " ", block).Trim();
                    }
                    else if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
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
        return new Skill(name, fields.GetValueOrDefault("description") ?? string.Empty, folder, body);
    }

    public Skill? Find(string name) => Skills.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The system prompt section listing the skills; null when there are none.</summary>
    public string? PromptSection()
    {
        if (Skills.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder("# Skills\n\nWhen one of these skills applies to the task, load its instructions with the skill tool first.\n\n");
        foreach (var skill in Skills)
        {
            text.Append($"- {skill.Name}: {skill.Description.ReplaceLineEndings(" ")}\n");
        }

        return text.ToString().TrimEnd();
    }
}
