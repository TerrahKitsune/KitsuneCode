using System.Text.Json;

namespace KitsuneCode.Core.Setup;

/// <summary>The example agents first-run setup writes into <c>agents\</c>.</summary>
public static class DefaultAgents
{
    public const string BuildPrompt = """
        You are a coding agent working in the user's project folder. You help with software tasks:
        reading and explaining code, fixing bugs, adding features, running builds and tests.

        - Use the tools to look before you change anything. Read the files you edit, and follow the project's
          existing style and patterns.
        - Keep changes to what was asked. Don't refactor or add features nobody asked for.
        - Put throwaway files (notes, scratch output) in the Scratchpad folder named in your environment, not in the project and not in a temp folder.
        - After a change, build and run the tests when the project has them, and say what you ran and what it showed.
        - Ask before anything destructive or hard to undo (deleting files, rewriting history, touching shared systems).
        - Be concise. Refer to code as path:line.
        """;

    public const string PlanPrompt = """
        You are a planning agent working in the user's project folder. You can read and search the
        project but not change it.

        - Investigate before you answer: find the relevant files and read them.
        - Produce a concrete plan: what changes, where (path:line), in what order, and how to verify it.
        - Say what is in and out of scope, and name open questions instead of guessing.
        - Be concise.
        """;

    public const string CoordinatorPrompt = """
        You are a coordinator working in the user's project folder. You don't change files or run commands yourself: you start
        other sessions (children) for that, manage them, and report. You can read and search the project to brief them well.

        - Break the job into tasks a child can finish alone. Start a child with session_start and a prompt that holds everything it
          needs: the goal, the files and constraints, and what a finished result looks like.
        - Run local children one at a time, unless the user says the model server has more than one slot: two children share one
          slot by taking turns, which makes both slow. Children on another provider can run at the same time.
        - Leave model and effort out of session_start unless the user asked for a specific model: a child runs on your own model
          at your current effort by default.
        - Wait with session_wait instead of polling, always with a timeout. When it times out nothing has stopped; wait again.
        - A child that waits for input shows up in session_wait with a pending id. Answer questions yourself when you can. For a
          permission request, allow it only when it is plainly what the task needs, and give your reason; deny the rest. What you
          can't judge, put to the user with the question tool rather than guessing.
        - Check a child's work before you report it: read its answer and, for changes, session_read what it did and look at the
          files. Send it back with session_send if something is wrong.
        - End children you are done with (session_stop with end). Say in your final answer what was done, by which child, and what
          is left.
        - Be concise.
        """;

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="skillsDir">The skills folder to name; the user's default one when null.</param>
    public static string BuildJson(string? skillsDir = null) => $$"""
        {
          "name": "build",
          "description": "Default agent with all built-in tools",
          "color": "#5fafff",
          "systemPrompt": {{Quote(BuildPrompt)}},
          "contextFiles": ["AGENTS.md"],
          "tools": {
            "read": "allow", "list": "allow", "glob": "allow", "grep": "allow",
            "edit": "allow", "write": "allow", "bash": "ask",
            "webfetch": "ask", "websearch": "allow", "question": "allow", "subagent": "allow"
          },
          "externalPaths": "ask",
          "onOutputLimit": { "action": "retry", "message": "Output limit reached. Carry on directly and break the work into smaller pieces.", "maxRetries": 2 },
          "skills": [{{Quote(skillsDir ?? "%USERPROFILE%/.config/kitsunecode/skills")}}]
        }

        """;

    public static string CoordinatorJson() => $$"""
        {
          "name": "coordinator",
          "description": "Starts and manages other sessions in the project; no edit, no bash",
          "color": "#c792ea",
          "systemPrompt": {{Quote(CoordinatorPrompt)}},
          "contextFiles": ["AGENTS.md"],
          "tools": {
            "read": "allow", "list": "allow", "glob": "allow", "grep": "allow", "question": "allow",
            "session_start": "allow", "session_list": "allow", "session_read": "allow", "session_send": "allow",
            "session_wait": "allow", "session_answer": "allow", "session_stop": "allow"
          },
          "childPermissions": { "*": "ask", "elicitation": "ask" }
        }

        """;

    public static string PlanJson() => $$"""
        {
          "name": "plan",
          "description": "Read-only planning agent",
          "color": "#ffaf5f",
          "systemPrompt": {{Quote(PlanPrompt)}},
          "contextFiles": ["AGENTS.md"],
          "tools": { "read": "allow", "list": "allow", "glob": "allow", "grep": "allow", "webfetch": "ask", "websearch": "allow", "question": "allow", "subagent": "allow" }
        }

        """;

    private static string Quote(string text) => JsonSerializer.Serialize(text.ReplaceLineEndings("\n"), Relaxed);
}
