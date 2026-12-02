using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Tools;

public class PermissionTextTests
{
    private const string Work = @"C:\proj";

    [Fact]
    public void A_write_shows_the_path_where_it_is_and_the_content_with_real_characters_and_line_breaks()
    {
        OnlyOn.Windows();
        string text = PermissionText.Describe("write", Json(new { filePath = @"C:\proj\notes.md", content = "# Title `code` — a + b <tag>\nsecond line" }), Work);

        Assert.StartsWith(@"C:\proj\notes.md" + "\n(inside the working folder)\n\n", text);
        Assert.Contains("# Title `code` — a + b <tag>\nsecond line", text);
        Assert.DoesNotContain(@"\u", text);
        Assert.Equal(5, text.Split((char)10).Length); // path, note, blank line, and the two content lines
    }

    [Fact]
    public void A_long_write_is_cut_after_fifteen_lines_with_the_rest_counted()
    {
        OnlyOn.Windows();
        string content = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"line {i}"));
        string text = PermissionText.Describe("write", Json(new { filePath = "a.txt", content }), Work);

        Assert.Contains("line 15", text);
        Assert.DoesNotContain("line 16", text);
        Assert.EndsWith("… 25 more lines", text);
        Assert.StartsWith(@"C:\proj\a.txt" + "\n(inside", text);
    }

    [Fact]
    public void A_path_outside_the_working_folder_says_so()
    {
        OnlyOn.Windows();
        Assert.Contains("(OUTSIDE the working folder)", PermissionText.Describe("write", Json(new { filePath = @"C:\other\x.txt", content = "x" }), Work));
        Assert.Contains("(OUTSIDE the working folder)", PermissionText.Describe("write", Json(new { filePath = @"..\x.txt", content = "x" }), Work));
        Assert.Contains("(inside the working folder)", PermissionText.Describe("edit", Json(new { filePath = @"src\a.cs", oldString = "a", newString = "b" }), Work));
    }

    [Fact]
    public void An_edit_shows_the_old_and_the_new_text_trimmed_the_same_way()
    {
        string old = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"old {i}"));
        string text = PermissionText.Describe("edit", Json(new { filePath = "a.cs", oldString = old, newString = "new `x`\nnext" }), Work);

        Assert.Contains("Replace:\nold 1\n", text);
        Assert.Contains("… 5 more lines\n\nwith:\nnew `x`\nnext", text);
        Assert.DoesNotContain("old 16", text);
    }

    [Fact]
    public void An_edit_with_an_empty_old_string_creates_a_file_and_replace_all_is_mentioned()
    {
        Assert.Contains("New file with:\nhello", PermissionText.Describe("edit", Json(new { filePath = "n.txt", oldString = string.Empty, newString = "hello" }), Work));
        Assert.Contains("(every match)", PermissionText.Describe("edit", Json(new { filePath = "n.txt", oldString = "a", newString = "b", replaceAll = true }), Work));
    }

    [Fact]
    public void A_bash_command_is_shown_as_it_is()
    {
        string command = "git commit -m \"it's `fine` — ok\" && echo <done>";
        Assert.Equal(command, PermissionText.Describe("bash", Json(new { command }), Work));
    }

    [Fact]
    public void Other_tools_get_unescaped_indented_json_with_the_path_note_for_file_tools()
    {
        OnlyOn.Windows();
        string text = PermissionText.Describe("mcp__x__do", Json(new { note = "a `b` — c <d>", n = 1 }), Work);
        Assert.Contains("\"note\": \"a `b` — c <d>\"", text);
        Assert.Contains("\n  ", text);

        string read = PermissionText.Describe("read", Json(new { filePath = @"C:\elsewhere\f.txt" }), Work);
        Assert.StartsWith(@"C:\elsewhere\f.txt" + "\n(OUTSIDE the working folder)", read);
        Assert.Contains("\"filePath\"", read);
    }

    [Fact]
    public void No_input_gives_no_text() => Assert.Equal(string.Empty, PermissionText.Describe("x", default, Work));

    [Fact]
    public void The_first_run_build_agent_allows_edit_and_write_but_asks_for_bash_and_outside_paths()
    {
        using var h = new Agent.SessionHarness();
        var build = h.Services().Config.Agent("build");

        Assert.Equal(Permission.Allow, build.Tools["edit"]);
        Assert.Equal(Permission.Allow, build.Tools["write"]);
        Assert.Equal(Permission.Ask, build.Tools["bash"]);
        Assert.Equal(Permission.Ask, build.ExternalPaths);
    }

    [Fact]
    public void A_bash_command_names_the_folder_it_runs_in_and_whether_that_is_inside()
    {
        OnlyOn.Windows();
        string inside = PermissionText.Describe("bash", Json(new { command = "ls", workdir = @"C:\proj\src" }), Work);
        string outside = PermissionText.Describe("bash", Json(new { command = "rm -rf *", workdir = @"C:\Users" }), Work);

        Assert.Equal("In C:\\proj\\src (inside the working folder):\nls", inside);
        Assert.Equal("In C:\\Users (OUTSIDE the working folder):\nrm -rf *", outside);
        Assert.Equal("ls", PermissionText.Describe("bash", Json(new { command = "ls" }), Work));
    }

    [Fact]
    public void A_text_too_long_for_the_dialog_keeps_its_start_and_its_end_and_says_what_it_left_out()
    {
        string text = new string('a', 2000) + "MIDDLE" + new string('z', 2000);

        string fitted = PermissionText.Fit(text, 100);

        Assert.StartsWith(new string('a', 50), fitted);
        Assert.EndsWith(new string('z', 50), fitted);
        Assert.Contains("characters not shown", fitted);
        Assert.DoesNotContain("MIDDLE", fitted);
        Assert.Equal("short", PermissionText.Fit("short"));
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
}
