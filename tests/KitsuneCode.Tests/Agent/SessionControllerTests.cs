using KitsuneCode.Core.Agent;

namespace KitsuneCode.Tests.Agent;

public class SessionControllerTests
{
    [Fact]
    public async Task Commands_drive_a_session()
    {
        using var h = new SessionHarness();
        h.Provider.Hang().Text("ok");
        using var session = h.NewSession();
        var controller = new SessionController(session);

        controller.Execute(new SendMessage("hi"));
        var run = controller.CurrentRun!;
        Assert.Throws<SessionException>(() => controller.Execute(new SendMessage("again")));
        while (!h.Sink.Of<KitsuneCode.Core.Events.TextDelta>().Any())
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        controller.Execute(new CancelRun());
        Assert.Equal(130, (await run).ExitCode);

        controller.Execute(new SwitchAgent("plan"));
        controller.Execute(new SetEffort("high"));
        Assert.Equal(("plan", "high"), (session.Agent.Name, session.EffectiveEffort));
        Assert.Throws<SessionException>(() => controller.Execute(new SetEffort("extreme")));
        controller.Execute(new SendMessage("again"));
        Assert.Equal(0, (await controller.CurrentRun!).ExitCode);
        Assert.Equal("high", h.Provider.Requests[1].ReasoningEffort);
    }
}
