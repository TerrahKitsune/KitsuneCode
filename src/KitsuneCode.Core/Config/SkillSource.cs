using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

/// <summary>A skills folder an agent uses: a path, or <c>{ "folder": "...", "names": [...] }</c> to take only some skills.</summary>
[JsonConverter(typeof(SkillSourceJsonConverter))]
public sealed class SkillSource
{
    public string Folder { get; set; } = string.Empty;
    public List<string>? Names { get; set; }
}
