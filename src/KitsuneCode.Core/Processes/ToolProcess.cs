namespace KitsuneCode.Core.Processes;

/// <summary>
/// The environment of a process a tool, hook or MCP server starts: the variables the agent removes are gone, and the process is marked, so a <c>kc</c> it runs knows it is not the user and refuses to answer prompts or change the session.
/// </summary>
public static class ToolProcess
{
    public const string Variable = "KITSUNECODE_TOOL_PROCESS";

    public static bool IsToolProcess => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable));

    public static void Prepare(System.Diagnostics.ProcessStartInfo start, IEnumerable<string> envRemove)
    {
        foreach (var name in envRemove)
        {
            start.Environment.Remove(name);
        }

        start.Environment[Variable] = "1";
    }
}
