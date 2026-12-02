using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Setup;

namespace KitsuneCode.Tests.Config;

/// <summary>How kc writes the files it owns: whole or not at all, and never over a user's comments.</summary>
public class ConfigWriteTests
{
    [Fact]
    public void A_file_is_replaced_whole_and_no_temporary_file_stays()
    {
        using var dir = new TempDir();
        string path = dir.File("a.json", "old");

        AtomicFile.WriteAllText(path, "new");

        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task A_reader_never_sees_half_of_a_file_while_it_is_being_replaced()
    {
        using var dir = new TempDir();
        const int Size = 8_000_000;
        string path = dir.File("big.json", new string('a', Size));
        var reading = true;
        var torn = new List<int>();
        var reader = Task.Run(
            () =>
            {
                while (Volatile.Read(ref reading))
                {
                    try
                    {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var text = new StreamReader(stream);
                        int length = text.ReadToEnd().Length;
                        if (length != Size)
                        {
                            torn.Add(length);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the instant of the replacement
                    Thread.Sleep(3); // the replacement needs the file free for an instant
                }
            },
            TestContext.Current.CancellationToken);

        for (int i = 0; i < 6; i++)
        {
            string content = new string(i % 2 == 0 ? 'b' : 'a', Size);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    AtomicFile.WriteAllText(path, content);
                    break;
                }
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 2000)
                {
                    await Task.Delay(5, TestContext.Current.CancellationToken);
                } // a reader holds the file at this instant
            }
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Volatile.Write(ref reading, false);
        await reader;

        Assert.Empty(torn);
    }

    [Fact]
    public void A_write_that_fails_leaves_the_original_and_no_temporary_file()
    {
        OnlyOn.Windows();
        using var dir = new TempDir();
        string path = dir.File("a.json", "old");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) // replacing a file someone holds open fails
        {
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(path, "new"));
        }

        Assert.Equal("old", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void First_run_setup_builds_a_files_content_before_creating_it()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);

        Assert.Throws<InvalidOperationException>(() => FirstRunSetup.Ensure(paths, () => throw new InvalidOperationException("no shell")));

        Assert.False(File.Exists(Path.Combine(dir.Path, "config.json")));
    }

    [Fact]
    public void A_provider_file_with_comments_is_not_rewritten_by_the_provider_commands()
    {
        using var dir = new TempDir();
        string original = "{\n  // my notes\n  \"connection\": { \"type\": \"anthropic\" },\n  \"models\": {}\n}\n";
        dir.File("providers/hand.json", original);
        dir.File("config.json", "{}");
        var store = new ProviderStore(new KitsunePaths(dir.Path));

        var e = Assert.Throws<ProviderStoreException>(() => store.AddModel("hand", "m", new ModelEntry("x")));

        Assert.Contains("comments", e.Message);
        Assert.Equal(original, File.ReadAllText(dir.Combine("providers", "hand.json")));
    }

    [Fact]
    public void Logging_to_a_place_that_cannot_be_written_does_not_throw()
    {
        using var dir = new TempDir();
        string file = dir.File("not-a-folder", "x");

        new FileLog(Path.Combine(file, "session.log")).Write("lost");
    }
}
