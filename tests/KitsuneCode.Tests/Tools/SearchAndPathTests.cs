using System.Diagnostics;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Tools;

/// <summary>glob, list and grep at their edges, links in paths, and a command whose output outgrows the memory kept for it.</summary>
public sealed class SearchAndPathTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    // ---- links
    [Fact]
    public void A_junction_to_a_folder_outside_makes_what_is_behind_it_outside()
    {
        OnlyOn.Windows();
        string outside = Path.Combine(_dir.Path, "outside");
        string work = Path.Combine(_dir.Path, "work");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "s");
        using var make = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", Path.Combine(work, "link"), outside]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
        make.WaitForExit();

        Assert.False(ToolPaths.IsInside(Path.Combine(work, "link", "secret.txt"), work));
        Assert.True(ToolPaths.IsInside(Path.Combine(work, "plain.txt"), work));
    }

    [Fact]
    public void A_junction_loop_is_not_inside_anything()
    {
        OnlyOn.Windows();
        string work = Path.Combine(_dir.Path, "work");
        Directory.CreateDirectory(work);
        string a = Path.Combine(work, "a"), b = Path.Combine(work, "b");

        // a points at b while b is still a folder; b is then replaced by a junction back to a.
        Directory.CreateDirectory(b);
        Junction(a, b);
        Directory.Delete(b);
        Junction(b, a);

        Assert.False(ToolPaths.IsInside(Path.Combine(a, "file.txt"), work));
    }

    [Fact]
    public void A_junction_to_the_git_folder_is_the_git_folder()
    {
        OnlyOn.Windows();
        string work = Path.Combine(_dir.Path, "work");
        string git = Path.Combine(work, ".git");
        Directory.CreateDirectory(Path.Combine(git, "hooks"));
        Junction(Path.Combine(work, "link"), git);

        Assert.True(ToolPaths.IsInGitFolder(Path.Combine(work, "link", "hooks", "pre-commit")));
        Assert.True(ToolPaths.IsInGitFolder(Path.Combine(git, "config")));
        Assert.False(ToolPaths.IsInGitFolder(Path.Combine(work, "src", "file.txt")));
    }

    [Fact]
    public void The_short_name_of_the_git_folder_is_the_git_folder()
    {
        OnlyOn.Windows();
        string work = Path.Combine(_dir.Path, "work");
        Directory.CreateDirectory(Path.Combine(work, ".git", "hooks"));
        string shortName = Path.Combine(work, "GIT~1");
        if (!Directory.Exists(shortName))
        {
            Assert.Skip("This volume keeps no 8.3 short names.");
        }

        Assert.True(ToolPaths.IsInGitFolder(Path.Combine(shortName, "hooks", "pre-commit")));
        Assert.True(ToolPaths.IsInside(Path.Combine(shortName, "config"), Path.Combine(work, ".git")));
    }

    [Fact]
    public void A_symbolic_link_loop_is_not_inside_anything()
    {
        string work = Path.Combine(_dir.Path, "work");
        Directory.CreateDirectory(work);
        string a = Path.Combine(work, "a"), b = Path.Combine(work, "b");
        try
        {
            File.CreateSymbolicLink(a, b);
            File.CreateSymbolicLink(b, a);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Assert.Skip("Symbolic links can't be created here.");
        }

        Assert.False(ToolPaths.IsInside(a, work));
    }

    [Fact]
    public void A_path_relative_to_a_drives_current_folder_is_refused()
    {
        OnlyOn.Windows();
        var error = Assert.Throws<ArgumentException>(() => ToolPaths.Resolve("C:secret.txt", _dir.Path));
        Assert.Contains("relative to a drive", error.Message);
        Assert.Equal(@"C:\secret.txt", ToolPaths.Resolve(@"C:\secret.txt", _dir.Path));
    }

    // ---- glob, list, grep
    [Fact]
    public async Task Only_a_leading_bang_negates_a_character_set_in_a_glob()
    {
        foreach (var name in new[] { "a.txt", "b.txt", "!.txt", "c.txt" })
        {
            _dir.File(name, "x");
        }

        var result = await new GlobTool().ExecuteAsync(Args(new { pattern = "[a!b].txt" }), Context(), CancellationToken.None);

        Assert.Contains("!.txt", result.Output);
        Assert.Contains("a.txt", result.Output);
        Assert.DoesNotContain("c.txt", result.Output);
        var negated = await new GlobTool().ExecuteAsync(Args(new { pattern = "[!a].txt" }), Context(), CancellationToken.None);
        Assert.DoesNotContain("a.txt", negated.Output);
        Assert.Contains("b.txt", negated.Output);
    }

    [Fact]
    public async Task A_cancelled_search_stops_instead_of_walking_the_tree()
    {
        for (int i = 0; i < 20; i++)
        {
            _dir.File($"d{i}/f.txt", "x");
        }

        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GlobTool().ExecuteAsync(Args(new { pattern = "**/*.txt" }), Context(), cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ListTool().ExecuteAsync(Args(new { }), Context(), cancel.Token));
    }

    [Fact]
    public async Task A_project_under_a_folder_called_build_does_not_make_every_build_folder_in_it_searched()
    {
        string root = Path.Combine(_dir.Path, "build", "app");
        _dir.File("build/app/src/y.txt", "y");
        _dir.File("build/app/build/x.txt", "x");

        var result = await new GlobTool().ExecuteAsync(Args(new { pattern = "**/*.txt" }), Context(root), CancellationToken.None);

        Assert.Contains("y.txt", result.Output);
        Assert.DoesNotContain("x.txt", result.Output);
        Assert.Contains("Skipped folders: build", result.Output);
    }

    [Fact]
    public async Task A_folder_the_pattern_names_is_searched_where_it_names_it()
    {
        _dir.File("public/vendor/a.js", "a");
        _dir.File("other/vendor/b.js", "b");

        var result = await new GlobTool().ExecuteAsync(Args(new { pattern = "public/vendor/*.js" }), Context(), CancellationToken.None);

        Assert.Contains("a.js", result.Output);
        Assert.DoesNotContain("b.js", result.Output);
        var anywhere = await new GlobTool().ExecuteAsync(Args(new { pattern = "**/vendor/*.js" }), Context(), CancellationToken.None);
        Assert.Contains("a.js", anywhere.Output);
        Assert.Contains("b.js", anywhere.Output);
    }

    [Fact]
    public async Task Grep_include_with_a_slash_matches_the_path_from_the_search_root()
    {
        _dir.File("src/a.cs", "needle");
        _dir.File("tests/b.cs", "needle");

        var result = await new GrepTool().ExecuteAsync(Args(new { pattern = "needle", include = "src/*.cs" }), Context(), CancellationToken.None);

        Assert.Contains("a.cs", result.Output);
        Assert.DoesNotContain("b.cs", result.Output);
    }

    [Fact]
    public async Task Grep_on_one_file_applies_an_include_with_a_slash_to_the_file()
    {
        string file = _dir.File("src/a.cs", "needle");

        var result = await new GrepTool().ExecuteAsync(Args(new { pattern = "needle", path = file, include = "**/*.cs" }), Context(), CancellationToken.None);

        Assert.Contains("a.cs", result.Output);
    }

    [Fact]
    public async Task Grep_stops_at_its_deadline_and_says_the_results_are_partial()
    {
        for (int i = 0; i < 20; i++)
        {
            _dir.File($"f{i}.txt", "needle");
        }

        var result = await new GrepTool(TimeSpan.Zero).ExecuteAsync(Args(new { pattern = "needle" }), Context(), CancellationToken.None);

        Assert.Contains("the results are partial", result.Output);
    }

    [Fact]
    public async Task Grep_counts_every_match_but_shows_and_keeps_only_a_page_of_them()
    {
        _dir.File("many.txt", string.Concat(Enumerable.Repeat("needle\n", 5000)));

        var result = await new GrepTool().ExecuteAsync(Args(new { pattern = "needle" }), Context(), CancellationToken.None);

        Assert.StartsWith("Found 5000 matches", result.Output);
        Assert.Contains("showing 100 of 5000", result.Output);
    }

    // ---- a command with more output than memory keeps
    [Fact]
    public async Task A_command_whose_output_cannot_be_saved_still_finishes_and_says_so()
    {
        string notAFolder = _dir.File("file.txt", "x");
        string spill = Path.Combine(notAFolder, "out.txt"); // a folder can't be made inside a file
        var shell = ShellDetector.Detect();
        string command = shell.Kind == ShellKind.Bash ? "head -c 3000000 /dev/zero | tr '\\0' x; echo" : "'x' * 3000000";

        var result = await ShellRunner.RunAsync(shell, command, _dir.Path, TimeSpan.FromSeconds(30), [], CancellationToken.None, spill);

        Assert.False(result.TimedOut);
        Assert.Contains("could not be saved", result.Output);
        Assert.Null(result.FullOutputPath);
    }

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static void Junction(string link, string target)
    {
        using var make = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", link, target]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
        make.WaitForExit();
    }

    private ToolContext Context(string? folder = null) => new() { SessionId = "s", WorkingFolder = folder ?? _dir.Path, SessionLogDir = _dir.Combine("log"), CallId = "c" };
}
