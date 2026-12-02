namespace KitsuneCode.Core.Skills;

/// <summary>A skill: a folder with a <c>SKILL.md</c> (Claude Code's format).</summary>
public sealed record Skill(string Name, string Description, string Folder, string Body);
