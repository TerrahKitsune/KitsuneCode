using KitsuneCode.Core.Processes;

namespace KitsuneCode.Tests.Tools;

/// <summary>The file a command's output spills to once it outgrows memory, and when it may be called the whole output.</summary>
public class OutputSpillTests
{
    [Fact]
    public void A_spill_file_that_was_given_up_is_not_offered_as_the_whole_output()
    {
        using var dir = new TempDir();
        string spill = dir.Combine("spill.txt");
        using var output = new ShellRunner.InterleavedOutput(spill, spillLimit: 1_500_000);
        var chunk = new string('x', 100_000).AsSpan();

        for (int i = 0; i < 30; i++)
        {
            output.Append(chunk); // 3 million characters: past memory, then past the file's limit
        }

        Assert.Null(output.SpilledTo);
        Assert.Contains("the start of the output is in " + spill, output.ToString());
    }

    [Fact]
    public void A_spill_file_that_holds_everything_is_the_whole_output()
    {
        using var dir = new TempDir();
        string spill = dir.Combine("spill.txt");
        using var output = new ShellRunner.InterleavedOutput(spill);
        var chunk = new string('x', 100_000).AsSpan();

        for (int i = 0; i < 12; i++)
        {
            output.Append(chunk);
        }

        Assert.Equal(spill, output.SpilledTo);
    }
}
