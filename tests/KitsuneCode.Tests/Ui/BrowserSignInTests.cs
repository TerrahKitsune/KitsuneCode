using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Events;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Ui;

/// <summary>The window's sign-in: the link goes in a notice, for when no browser can be opened, and the browser is opened at it.</summary>
public class BrowserSignInTests
{
    [Fact]
    public async Task Signing_in_shows_the_link_in_a_notice_and_opens_the_browser_at_it()
    {
        var sink = new RecordingSink();
        var opened = new List<Uri>();
        var signIn = new BrowserSignIn(sink, opened.Add);
        var link = new Uri("https://auth.example/authorize?client_id=c&state=s");

        bool open = await signIn.OpenBrowserAsync("mimir", link, TestContext.Current.CancellationToken);

        Assert.True(open);
        Assert.Equal([link], opened);
        Assert.Equal("mimir: sign in in your browser: https://auth.example/authorize?client_id=c&state=s", Assert.Single(sink.Of<Notice>()).Message);
    }
}
