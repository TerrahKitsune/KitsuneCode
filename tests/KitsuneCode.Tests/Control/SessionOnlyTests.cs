using System.Text.Json.Nodes;
using KitsuneCode.Cli.Commands;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Tests.Agent;
using KitsuneCode.Tests.Mcp;

namespace KitsuneCode.Tests.Control;

/// <summary>What only a running session can answer or take: its MCP servers, its queue and images sent with a message.</summary>
public class SessionOnlyTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    // A 3x2 PNG.
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAEklEQVR4nGP4z8DAwMDAwMDAAAAZ/wH/2X1TjwAAAABJRU5ErkJggg==");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the command line
    [Fact]
    public async Task The_new_commands_and_the_image_option_are_parsed_and_misuse_is_a_usage_error()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h);
        string id = live.Id;

        var send = ControlCommands.Parse(["send", id, "look", "--image", "a.png", "--image", "b.png"]);
        var unqueue = ControlCommands.Parse(["unqueue", id, "q2"]);

        Assert.Equal(2, send.Images.Count);
        Assert.All(send.Images, i => Assert.True(Path.IsPathFullyQualified(i)));
        Assert.Equal(["q2"], unqueue.Positionals.Skip(1));
        string[][] misuse =
        [
            ["send", id, "x", "--image"],
            ["command", id, "undo", "--image", "a.png"],
            ["unqueue", id],
            ["queue", id, "q1"],
            ["mcp", id, "extra"],
        ];
        foreach (var args in misuse)
        {
            Assert.Equal(ExitCode.Usage, await ControlCommands.RunAsync(h.Paths, args));
        }
    }

    // ---- kc mcp
    [Fact]
    public async Task Mcp_lists_the_servers_with_their_state_and_error()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(
            paths.McpFile,
            """{ "servers": { "broken": { "type": "stdio", "command": "unused" }, "idle": { "type": "stdio", "command": "unused" } } }"""));
        using var live = new LiveSession(h);
        live.Session.Mcp.TransportFactory = _ => throw new InvalidOperationException("no server");
        var commands = new ConsoleCommands(live.Session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), null);
        await commands.RunAsync("mcp", "connect broken", Token);
        await commands.RunAsync("mcp", "disconnect idle", Token);

        var servers = await live.Control.McpServersAsync(live.Id, Token);

        var broken = servers.Single(s => s.Name == "broken");
        Assert.Equal(McpServerState.Failed, broken.State);
        Assert.Contains("no server", broken.Error);
        Assert.Equal(McpTransport.Stdio, broken.Transport);
        Assert.Equal(McpServerState.Disconnected, servers.Single(s => s.Name == "idle").State);
    }

    [Fact]
    public async Task Mcp_reports_a_server_waiting_for_a_sign_in_as_needsSignIn_and_in_words_in_the_plain_output()
    {
        await using var fake = new FakeOAuthServer();
        using var h = new SessionHarness(paths => File.WriteAllText(paths.McpFile, $$"""{ "servers": { "secure": { "type": "http", "url": "{{fake.McpUrl}}" } } }"""));
        using var live = new LiveSession(h);
        var commands = new ConsoleCommands(live.Session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), null);
        await commands.RunAsync("mcp", "connect secure", Token);

        var secure = Assert.Single(await live.Control.McpServersAsync(live.Id, Token));

        Assert.Equal(McpServerState.NeedsSignIn, secure.State);
        Assert.Equal("needsSignIn", (string?)McpServerJson.ToJson(secure)["state"]);
        Assert.Equal("secure  http  needs sign-in  0 tools  secure needs a sign-in, which can only be done in a kc window (c on secure in /mcp)", ControlCommands.McpRow(secure));
        Assert.Equal(0, fake.Browser.Opened);
    }

    [Fact]
    public void Every_state_of_a_server_survives_the_wire_in_lower_camel_case()
    {
        foreach (var state in Enum.GetValues<McpServerState>())
        {
            var status = new McpServerStatus("s", McpTransport.Http, state, 3, "oops", true);

            var json = McpServerJson.ToJson(status);

            Assert.Equal(char.ToLowerInvariant(state.ToString()[0]) + state.ToString()[1..], (string?)json["state"]);
            Assert.Equal(status, McpServerJson.FromJson(json));
        }
    }

    [Fact]
    public async Task Mcp_of_a_session_that_is_not_live_is_refused()
    {
        using var h = new SessionHarness();
        var control = new SessionControl(h.Paths, h.Store);

        await Assert.ThrowsAsync<UnknownSessionException>(() => control.McpServersAsync("ses_none", Token));
    }

    // ---- kc queue, kc unqueue
    [Fact]
    public async Task Two_queued_messages_are_listed_and_one_taken_back_leaves_the_other_for_the_turn()
    {
        using var h = new SessionHarness();
        var gate = new GateTool();
        h.Tools.Add(gate);
        h.Provider.ToolCall("gate", "{}").Text("done");
        using var live = new LiveSession(h);
        live.Controller.Execute(new SendMessage("go"));
        await gate.Entered.Task.WaitAsync(Patience, Token);
        var queuedInState = new List<int>();
        using var watching = live.Events.Subscribe(e =>
        {
            if (e is StateChanged state)
            {
                lock (queuedInState)
                {
                    queuedInState.Add(state.Status.Queued);
                }
            }
        });
        Assert.Equal(ControlTarget.Queued, await live.Control.SendAsync(live.Id, "drop this", Token));
        Assert.Equal(ControlTarget.Queued, await live.Control.SendAsync(live.Id, "keep this", Token));

        var queued = await live.Control.QueuedAsync(live.Id, Token);
        var removed = await live.Control.UnqueueAsync(live.Id, queued[0].Id, Token);
        var left = await live.Control.QueuedAsync(live.Id, Token);
        gate.Release.SetResult();
        await live.FinishRunAsync();

        Assert.Equal(["drop this", "keep this"], queued.Select(q => q.Text));
        Assert.Equal(("drop this", queued[0].Id), (removed.Text, removed.Id));
        Assert.Equal(["keep this"], left.Select(q => q.Text));
        string userText = string.Concat(live.Session.Messages.Where(m => m.Role == Role.User).Select(m => m.Text));
        Assert.Contains("keep this", userText);
        Assert.DoesNotContain("drop this", userText);
        Assert.Empty(await live.Control.QueuedAsync(live.Id, Token));

        // Every change of the queue is a state event: queued, queued, taken back, taken into the turn.
        List<int> changes = [];
        lock (queuedInState)
        {
            foreach (int count in queuedInState)
            {
                if (changes.Count == 0 || changes[^1] != count)
                {
                    changes.Add(count);
                }
            }
        }

        Assert.Equal([1, 2, 1, 0], changes);
    }

    [Fact]
    public async Task Taking_back_a_message_that_is_not_queued_is_refused_and_changes_nothing()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h);

        var refusal = await Assert.ThrowsAsync<SessionException>(() => live.Control.UnqueueAsync(live.Id, "q999", Token));

        Assert.Contains("q999", refusal.Message);
    }

    // ---- kc send --image
    [Fact]
    public async Task An_image_sent_with_a_message_is_stored_and_the_user_event_carries_it_live_and_replayed()
    {
        using var h = new SessionHarness();
        h.Provider.LoadedVision = true;
        h.Provider.Text("I see it");
        using var live = new LiveSession(h);
        using var files = new TempDir();
        string file = PngFile(files);
        var heard = new List<string>();

        await live.Control.SendAndFollowAsync(
            live.Id,
            "look",
            Patience,
            line =>
            {
                heard.Add(line);
                return Task.CompletedTask;
            },
            Token,
            [file]);

        var stored = h.Store.Messages(live.Id).First(m => m.Role == Role.User);
        var image = Assert.Single(stored.Parts.OfType<ImagePart>()).Image;
        Assert.Equal(Png, File.ReadAllBytes(image.Path));
        Assert.StartsWith(live.Session.LogDir, image.Path);
        var replayed = live.Control.Replay(live.Id, null).OfType<UserMessage>().Single();
        Assert.Equal(image, Assert.Single(replayed.Images));
        var liveEvent = heard.Select(l => JsonNode.Parse(l)!).Single(e => (string?)e["type"] == "user");
        Assert.Equal(image.Path, (string?)liveEvent["images"]![0]!["path"]);
    }

    [Fact]
    public async Task An_image_sent_to_a_model_that_cannot_see_is_refused_before_anything_starts()
    {
        using var h = new SessionHarness();
        h.Provider.LoadedVision = false;
        using var live = new LiveSession(h);
        using var files = new TempDir();

        var refusal = await Assert.ThrowsAsync<SessionException>(() => live.Control.SendAsync(live.Id, "look", Token, [PngFile(files)]));

        Assert.Contains("can't see images", refusal.Message);
        Assert.Empty(h.Store.Messages(live.Id));
    }

    [Fact]
    public async Task A_file_that_is_not_an_image_is_refused()
    {
        using var h = new SessionHarness();
        h.Provider.LoadedVision = true;
        using var live = new LiveSession(h);
        using var files = new TempDir();

        var refusal = await Assert.ThrowsAsync<SessionException>(() => live.Control.SendAsync(live.Id, "look", Token, [files.File("notes.txt", "text")]));

        Assert.Contains("not an image", refusal.Message);
    }

    private static string PngFile(TempDir dir)
    {
        string file = dir.Combine("pic.png");
        File.WriteAllBytes(file, Png);
        return file;
    }
}
