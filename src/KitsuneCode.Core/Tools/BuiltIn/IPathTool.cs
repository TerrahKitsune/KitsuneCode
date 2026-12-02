// Tool names, parameters and descriptions follow opencode's (MIT, https://github.com/anomalyco/opencode); the texts
// they were adapted from are in docs/opencode-tools-reference.md.
using System.Text.Json;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>A tool that touches paths, so <c>externalPaths</c> applies to it.</summary>
public interface IPathTool
{
    IEnumerable<string> Paths(JsonElement input, string workingFolder);
}
