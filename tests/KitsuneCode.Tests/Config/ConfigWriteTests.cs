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
    public void A_write_that_fails_leaves_the_original_and_no_temporary_file()
    {
        OnlyOn.Windows();
        using var dir = new TempDir();
        string path = dir.File("a.json", "old");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) // replacing a file someone holds open fails
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(path, "new"));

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
