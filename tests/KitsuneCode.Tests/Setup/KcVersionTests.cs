using System.Diagnostics;

namespace KitsuneCode.Tests.Setup;

public class KcVersionTests
{
    [Fact]
    public void Version_on_a_fresh_profile_creates_the_config_folder()
    {
        using var profile = new TempDir();
        string kcDll = Path.Combine(AppContext.BaseDirectory, "kc.dll");
        var start = new ProcessStartInfo("dotnet", [kcDll, "--version"]) { RedirectStandardOutput = true, RedirectStandardError = true };
        KitsuneCode.Tests.KcProcess.Utf8(start);
        KitsuneCode.Tests.KcProcess.Isolate(start, profile.Path);

        using var process = Process.Start(start)!;
        string stdout = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(30000));

        Assert.Equal(0, process.ExitCode);
        Assert.StartsWith("kc ", stdout);
        string root = Path.Combine(profile.Path, ".config", "kitsunecode");
        Assert.True(File.Exists(Path.Combine(root, "config.json")));
        Assert.True(File.Exists(Path.Combine(root, "agents", "build.json")));
    }

    [Theory]
    [InlineData("--session")]
    [InlineData("--session", "--continue")]
    public void A_flag_without_its_value_is_a_usage_error(params string[] args)
    {
        using var profile = new TempDir();
        string kcDll = Path.Combine(AppContext.BaseDirectory, "kc.dll");
        var start = new ProcessStartInfo("dotnet", [kcDll, .. args]) { RedirectStandardOutput = true, RedirectStandardError = true };
        KitsuneCode.Tests.KcProcess.Utf8(start);
        KitsuneCode.Tests.KcProcess.Isolate(start, profile.Path);

        using var process = Process.Start(start)!;
        string stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30000));
        Assert.Equal(2, process.ExitCode);
        Assert.StartsWith("kc: --session needs a value.", stderr);
    }
}
