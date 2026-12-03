using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Events;
using Terminal.Gui.App;
using Terminal.Gui.Views;

namespace KitsuneCode.Tests.Ui;

[Collection("ui")]
public class UiSinkTests
{
    [Fact]
    public void Events_emitted_before_the_application_is_up_wait_for_the_window_instead_of_failing()
    {
        OnlyOn.Terminal();
        using IApplication app = Application.Create();
        var sink = new UiSink(app);
        sink.Emit(new Notice("interrupted run"));

        app.Init(null);
        var received = new List<SessionEvent>();
        sink.Target = received.Add;
        sink.Emit(new Notice("later"));
        app.AddTimeout(TimeSpan.FromMilliseconds(200), () =>
        {
            app.RequestStop();
            return false;
        });
        app.Run(new Window());

        Assert.Equal(["interrupted run", "later"], received.OfType<Notice>().Select(n => n.Message));
    }
}
