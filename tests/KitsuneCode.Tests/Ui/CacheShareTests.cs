using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Tests.Ui;

/// <summary>The status bar's share of the last request that the provider read from its cache.</summary>
public class CacheShareTests
{
    [Theory]
    [InlineData(41487, 41452, 31L, " · cache 99%")]
    [InlineData(20732, 0, 20728L, " · cache 0%")] // a first request or an expired cache: nothing read, everything written
    [InlineData(1000, 1000, null, " · cache 100%")]
    [InlineData(1000, 500, null, " · cache 50%")] // a provider that reports only reads
    public void The_share_is_what_was_read_of_the_prompt_rounded_down(long prompt, long cached, long? written, string shown)
    {
        Assert.Equal(shown, ChatWindow.CacheShare(Usage(prompt, cached, written)));
    }

    [Fact]
    public void Nothing_is_shown_when_the_provider_said_nothing_about_a_cache_or_no_request_was_made()
    {
        Assert.Equal(string.Empty, ChatWindow.CacheShare(Usage(1000, 0, null)));
        Assert.Equal(string.Empty, ChatWindow.CacheShare(Usage(0, 0, null)));
        Assert.Equal(string.Empty, ChatWindow.CacheShare(null));
    }

    private static UsageRecord Usage(long prompt, long cached, long? written) => new()
    {
        SessionId = "s", Model = new ModelRef("a/m", "a", "m"), AgentHash = "h", Finish = "stop",
        PromptTokens = prompt, CachedTokens = cached, CacheWriteTokens = written,
    };
}
