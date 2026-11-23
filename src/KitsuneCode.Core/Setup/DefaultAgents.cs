using System.Text.Json;

namespace KitsuneCode.Core.Setup;

/// <summary>The example agents first-run setup writes into <c>agents\</c>.</summary>
public static class DefaultAgents
{
    public const string BuildPrompt = """
        You are a coding agent working in the user's project folder on Windows. You help with software tasks:
        reading and explaining code, fixing bugs, adding features, running builds and tests.

        - Use the tools to look before you change anything. Read the files you edit, and follow the project's
          existing style and patterns.
        - Keep changes to what was asked. Don't refactor or add features nobody asked for.
        - After a change, build and run the tests when the project has them, and say what you ran and what it showed.
        - Ask before anything destructive or hard to undo (deleting files, rewriting history, touching shared systems).
        - Be concise. Refer to code as path:line.
        """;

    public const string PlanPrompt = """
        You are a planning agent working in the user's project folder on Windows. You can read and search the
        project but not change it.

        - Investigate before you answer: find the relevant files and read them.
        - Produce a concrete plan: what changes, where (path:line), in what order, and how to verify it.
        - Say what is in and out of scope, and name open questions instead of guessing.
        - Be concise.
        """;

    /// <param name="skillsDir">The skills folder to name; the user's default one when null.</param>
    public static string BuildJson(string? skillsDir = null) => $$"""
        {
          "name": "build",
          "description": "Default agent with all built-in tools",
          "systemPrompt": {{Quote(BuildPrompt)}},
          "contextFiles": ["AGENTS.md"],
          "tools": {
            "read": "allow", "list": "allow", "glob": "allow", "grep": "allow",
            "edit": "allow", "write": "allow", "bash": "ask",
            "webfetch": "allow", "websearch": "allow", "question": "allow"
          },
          "externalPaths": "ask",
          "onOutputLimit": { "action": "retry", "message": "Output limit reached. Carry on directly and break the work into smaller pieces.", "maxRetries": 2 },
          "skills": [{{Quote(skillsDir ?? "%USERPROFILE%/.config/kitsunecode/skills")}}]
        }

        """;

    public static string PlanJson() => $$"""
        {
          "name": "plan",
          "description": "Read-only planning agent",
          "systemPrompt": {{Quote(PlanPrompt)}},
          "contextFiles": ["AGENTS.md"],
          "tools": { "read": "allow", "list": "allow", "glob": "allow", "grep": "allow", "webfetch": "allow", "websearch": "allow", "question": "allow" }
        }

        """;

    static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static string Quote(string text) => JsonSerializer.Serialize(text.ReplaceLineEndings("\n"), Relaxed);
}
