namespace KitsuneCode.Core.Processes;

/// <summary>
/// The environment of a process a tool, hook or MCP server starts: the variables the agent removes are gone, its temp folder is
/// the session's own, and the process is marked, so a <c>kc</c> it runs knows it is not the user and refuses to answer prompts or switch the session.
/// </summary>
public static class ToolProcess
{
    public const string Variable = "KITSUNECODE_TOOL_PROCESS";

    /// <summary>Where a process writes its temporary files: the process's own temp folder, which is free, not the system's shared one.</summary>
    public static readonly string[] TempVariables = ["TEMP", "TMP", "TMPDIR"];

    public static bool IsToolProcess => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable));

    public static void Prepare(System.Diagnostics.ProcessStartInfo start, IEnumerable<string> envRemove)
    {
        foreach (var name in envRemove) start.Environment.Remove(name);
        start.Environment[Variable] = "1";
        foreach (var name in TempVariables) start.Environment[name] = Tools.BuiltIn.ToolPaths.TempFolder;
    }
}
