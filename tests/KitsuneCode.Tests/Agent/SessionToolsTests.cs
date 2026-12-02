using System.Text.Json;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Sessions;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using KitsuneCode.Core.Tools.Sessions;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Tests.Agent;

/// <summary>The session tools of a coordinator, against children that run in this process on a scripted model.</summary>
public class SessionToolsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Start_gives_the_child_its_first_message_and_wait_returns_its_final_answer()
    {
        using var rig = new Rig();
        rig.H.Provider.Text("child answer");
        var tools = rig.Tools();

        string id = await rig.StartAsync(tools, "write the file");
        Assert.Equal(rig.Parent.Id, rig.H.Store.GetSession(id)!.ParentId);

        var waited = await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        Assert.Contains($"{id} finished its turn", waited.Output);
        Assert.Contains("child answer", waited.Output);
        Assert.Equal("write the file", rig.H.Store.Messages(id).First(m => m.Role == KitsuneCode.Core.Conversation.Role.User).Text);
        Assert.Contains("Started by:", rig.H.Provider.Requests[0].SystemPrompt);
    }

    [Fact]
    public async Task The_start_description_lists_the_agents_the_models_with_their_facts_and_the_defaults()
    {
        using var rig = new Rig();
        var tools = rig.Tools(detected: name => name == "llama/local" ? (null, true, null) : (null, null, null));
        string description = tools.Single(t => t.Name == "session_start").Description;

        Assert.Contains("Agents (default: build):", description);
        Assert.Contains("- build: Default agent with all built-in tools", description);
        Assert.Contains("- plan: Read-only planning agent", description);
        Assert.Contains("- coordinator: Starts and manages other sessions", description);
        Assert.Contains("the default is your own model (llama/local) at your current effort", description);
        Assert.Contains("Models:\n- llama/local:", description);
        string local = description.Split('\n').Single(l => l.StartsWith("- llama/local:"));
        Assert.Contains("provider llama", local);
        Assert.Contains("context 131072", local);
        Assert.Contains("sees images", local); // not in the config; what kc had detected
        Assert.Contains("efforts low, medium, high (default low)", local);
    }

    [Fact]
    public void The_description_offers_only_the_callers_model_unless_delegateModels_lists_others_which_are_then_offered_too()
    {
        using var rig = new Rig();
        AddOtherModel(rig);

        string plain = rig.Tools().Single(t => t.Name == "session_start").Description;
        Assert.Contains("- llama/local:", plain);
        Assert.DoesNotContain("- llama/other:", plain);

        string listed = rig.Tools(delegateModels: """["llama/other", "llama/gone"]""").Single(t => t.Name == "session_start").Description;
        Assert.Contains("- llama/local:", listed);
        Assert.Contains("- llama/other: provider llama; efforts a, b", listed);
        Assert.DoesNotContain("gone:", listed);
    }

    [Fact]
    public async Task A_model_that_is_enabled_but_not_in_delegateModels_is_refused_and_a_listed_one_starts_a_child_on_it()
    {
        using var rig = new Rig();
        AddOtherModel(rig);
        rig.H.Provider.Text("ok");

        var refused = await rig.CallAsync(rig.Tools(), "session_start", new { prompt = "go", model = "llama/other" });
        Assert.True(refused.IsError);
        Assert.Equal("Model 'llama/other' is not one this agent may use for a child. Models: llama/local.", refused.Output);
        Assert.Equal(0, rig.Launcher.Starts);

        var started = await rig.CallAsync(rig.Tools(delegateModels: """["llama/other"]"""), "session_start", new { prompt = "go", model = "llama/other" });
        Assert.False(started.IsError, started.Output);
        Assert.Contains("model llama/other", started.Output);
    }

    [Fact]
    public async Task Without_a_model_the_child_runs_on_the_callers_own_model_at_its_effort()
    {
        using var rig = new Rig();
        AddOtherModel(rig);
        rig.Parent.SetReasoningEffort("medium");
        rig.H.Provider.Text("ok");

        var started = await rig.CallAsync(rig.Tools(), "session_start", new { prompt = "go" });

        Assert.False(started.IsError, started.Output);
        string id = started.Output.Split(' ')[2];
        var status = await rig.Control.StatusAsync(id, Token);
        Assert.Equal(("llama/local", "medium"), (status.Model, status.Effort));
    }

    [Fact]
    public async Task An_effort_of_the_callers_own_model_is_checked_against_the_levels_the_server_reported_when_the_entry_has_none()
    {
        using var rig = new Rig();
        SessionHarness.EditLlama(rig.H.Paths, text => text.Replace(", \"reasoningLevels\": [\"low\", \"medium\", \"high\"], \"reasoningEffort\": \"low\"", string.Empty));
        var tools = rig.Tools(detected: name => (null, null, name == "llama/local" ? ["low", "max"] : null));

        var bad = await rig.CallAsync(tools, "session_start", new { prompt = "go", effort = "high" });
        Assert.True(bad.IsError);
        Assert.Contains("Its efforts: low, max.", bad.Output);
        Assert.Contains("efforts low, max", tools.Single(t => t.Name == "session_start").Description);
    }

    [Fact]
    public async Task An_effort_the_model_does_not_have_is_an_error_that_lists_its_efforts_and_no_child_is_started()
    {
        using var rig = new Rig();
        var tools = rig.Tools();

        var effort = await rig.CallAsync(tools, "session_start", new { prompt = "go", effort = "turbo" });
        Assert.True(effort.IsError);
        Assert.Contains("'turbo'", effort.Output);
        Assert.Contains("low, medium, high", effort.Output);

        var agent = await rig.CallAsync(tools, "session_start", new { prompt = "go", agent = "nope" });
        Assert.True(agent.IsError);
        Assert.Contains("build, coordinator, plan", agent.Output);

        var model = await rig.CallAsync(tools, "session_start", new { prompt = "go", model = "nope" });
        Assert.True(model.IsError);
        Assert.Contains("Models: llama/local", model.Output);
        Assert.Equal(0, rig.Launcher.Starts);
    }

    [Fact]
    public async Task Start_can_name_the_child_and_set_its_effort_first()
    {
        using var rig = new Rig();
        rig.H.Provider.Text("ok");
        var tools = rig.Tools();
        var started = await rig.CallAsync(tools, "session_start", new { prompt = "go", title = "Build the thing", effort = "low" });
        Assert.False(started.IsError, started.Output);
        string id = started.Output.Split(' ')[2];
        Assert.Equal("Build the thing", rig.H.Store.GetSession(id)!.Title);
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        Assert.Equal("low", (await rig.Control.StatusAsync(id, Token)).Effort);
    }

    [Fact]
    public async Task List_shows_the_children_with_their_state_and_what_they_ask_and_ended_ones_as_ended()
    {
        using var rig = new Rig();
        rig.H.Provider.ToolCall("ask", """{"kind":"permission","command":"npm install"}""").Text("done");
        var tools = rig.Tools();
        string id = await rig.StartAsync(tools);
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });

        var listed = (await rig.CallAsync(tools, "session_list", new { })).Output;
        Assert.Contains(id, listed);
        Assert.Contains("waiting for permission", listed);
        Assert.Contains("p1 (permission): bash: npm install", listed);

        await rig.CallAsync(tools, "session_answer", new { id, pending = "p1", answer = "deny" });
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        await rig.CallAsync(tools, "session_stop", new { id, end = true });
        Assert.Contains("ended", (await rig.CallAsync(tools, "session_list", new { })).Output);
        Assert.Equal("You have no children.", (await new Rig().CallAsync(new Rig().Tools(), "session_list", new { })).Output);
    }

    [Fact]
    public async Task Read_returns_the_childs_transcript()
    {
        using var rig = new Rig();
        rig.H.Provider.Text("child answer");
        var tools = rig.Tools();
        string id = await rig.StartAsync(tools, "say it");
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        var read = (await rig.CallAsync(tools, "session_read", new { id })).Output;
        Assert.Contains("say it", read);
        Assert.Contains("child answer", read);
        Assert.DoesNotContain("say it", (await rig.CallAsync(tools, "session_read", new { id, last = 1 })).Output);
    }

    [Fact]
    public async Task Send_steers_a_running_turn_and_starts_a_turn_on_an_idle_child()
    {
        using var rig = new Rig();
        rig.H.Provider.ToolCall("gate", "{}").Text("first done").Text("second done");
        var tools = rig.Tools();
        string id = await rig.StartAsync(tools);
        await rig.Gate.Entered.Task.WaitAsync(Patience, Token);

        var steered = await rig.CallAsync(tools, "session_send", new { id, text = "also this" });
        Assert.Contains("joins the turn that is running", steered.Output);
        rig.Gate.Release.SetResult();
        var first = await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        Assert.Contains("first done", first.Output);

        var started = await rig.CallAsync(tools, "session_send", new { id, text = "next task" });
        Assert.Contains("started a turn", started.Output);
        var second = await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        Assert.Contains("second done", second.Output);
    }

    [Fact]
    public async Task Wait_on_several_children_returns_the_first_to_stop_and_a_timeout_is_honoured()
    {
        using var rig = new Rig();
        rig.H.Provider.ToolCall("gate", "{}"); // the first child blocks in the gate
        var tools = rig.Tools();
        string slow = await rig.StartAsync(tools, "slow");
        await rig.Gate.Entered.Task.WaitAsync(Patience, Token);
        rig.H.Provider.Text("quick answer");
        string quick = await rig.StartAsync(tools, "quick");

        var first = await rig.CallAsync(tools, "session_wait", new { ids = new[] { slow, quick }, timeout = 20 });
        Assert.Contains($"{quick} finished", first.Output);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var timedOut = await rig.CallAsync(tools, "session_wait", new { ids = new[] { slow }, timeout = 1 });
        Assert.Contains("Timed out after 1 s", timedOut.Output);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.8, 8);
        rig.H.Provider.Text("slow done");
        rig.Gate.Release.SetResult();
    }

    [Fact]
    public async Task Wait_needs_a_timeout_and_ids()
    {
        using var rig = new Rig();
        var tools = rig.Tools();
        Assert.True((await rig.CallAsync(tools, "session_wait", new { ids = new[] { "x" } })).IsError);
        Assert.True((await rig.CallAsync(tools, "session_wait", new { ids = Array.Empty<string>(), timeout = 5 })).IsError);
        Assert.True((await rig.CallAsync(tools, "session_wait", new { ids = new[] { "x" }, timeout = 0 })).IsError);
    }

    [Fact]
    public async Task Sessions_that_are_not_the_callers_children_are_refused_by_every_tool()
    {
        using var rig = new Rig();
        rig.H.Provider.Text("hi");
        using var other = rig.H.NewSession();
        await other.RunAsync("hello", CancellationToken.None);
        var tools = rig.Tools();

        foreach (var (tool, args) in new (string, object)[]
        {
            ("session_read", new { id = other.Id }), ("session_send", new { id = other.Id, text = "x" }),
            ("session_wait", new { ids = new[] { other.Id }, timeout = 1 }), ("session_stop", new { id = other.Id }),
            ("session_answer", new { id = other.Id, pending = "p1", answer = "deny" }),
            ("session_read", new { id = rig.Parent.Id }), ("session_send", new { id = rig.Parent.Id, text = "x" }),
        })
        {
            var result = await rig.CallAsync(tools, tool, args);
            Assert.True(result.IsError, $"{tool}: {result.Output}");
            Assert.Contains("not one of your children", result.Output);
        }
        Assert.Contains("No session", (await rig.CallAsync(tools, "session_read", new { id = "ses_nope" })).Output);
    }

    [Fact]
    public async Task Send_to_an_ended_child_starts_it_again_and_a_child_a_person_has_open_is_refused()
    {
        using var rig = new Rig();
        rig.H.Provider.Text("first").Text("after revival");
        var tools = rig.Tools();
        string id = await rig.StartAsync(tools);
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        await rig.CallAsync(tools, "session_stop", new { id, end = true });
        Assert.False((await rig.Control.StatusAsync(id, Token)).Live);

        var revived = await rig.CallAsync(tools, "session_send", new { id, text = "again" });
        Assert.False(revived.IsError, revived.Output);
        Assert.Contains("had ended and was started again", revived.Output);
        Assert.Equal(2, rig.Launcher.Starts);
        Assert.Contains("after revival", (await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 })).Output);
        Assert.Equal(rig.Parent.Id, rig.H.Store.GetSession(id)!.ParentId);

        // A person opens the ended child in a window: the coordinator is refused, as with any session.
        await rig.CallAsync(tools, "session_stop", new { id, end = true });
        using var window = AgentSession.Resume(rig.H.Services(), rig.H.Sink, id, null, null);
        var refused = await rig.CallAsync(tools, "session_send", new { id, text = "hello?" });
        Assert.True(refused.IsError);
        Assert.Contains("open in another kc", refused.Output);
        Assert.Equal(2, rig.Launcher.Starts);
    }

    [Fact]
    public async Task A_question_is_answered_and_a_deny_goes_through_unchecked()
    {
        using var rig = new Rig();
        var tools = rig.Tools("""{ "bash": "deny", "elicitation": "deny" }""");
        var (id, _) = await ChildAskingAsync(rig, tools, """{"kind":"question"}""");
        var answered = await rig.CallAsync(tools, "session_answer", new { id, pending = "p1", answer = "Blue" });
        Assert.False(answered.IsError, answered.Output);
        Assert.Contains("child done", (await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 })).Output);
        Assert.Equal("Blue", ChildResultOf(rig));

        var (id2, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","command":"rm -rf build"}""");
        Assert.False((await rig.CallAsync(tools, "session_answer", new { id = id2, pending = "p1", answer = "deny" })).IsError);
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { id2 }, timeout = 20 });
        Assert.Equal("Deny", ChildResultOf(rig));
    }

    [Fact]
    public async Task Allowing_follows_childPermissions_allow_and_deny()
    {
        using var rig = new Rig();
        var tools = rig.Tools("""{ "bash": "allow" }""");

        var (allowed, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","command":"npm install left-pad"}""");
        Assert.False((await rig.CallAsync(tools, "session_answer", new { id = allowed, pending = "p1", answer = "allow", reason = "needed" })).IsError);
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { allowed }, timeout = 20 });
        Assert.Equal("AllowOnce", ChildResultOf(rig));

        var denyingTools = rig.Tools("""{ "bash": "deny" }""");
        var (refused, pending) = await ChildAskingAsync(rig, denyingTools, """{"kind":"permission","command":"rm -rf build"}""");
        var result = await rig.CallAsync(denyingTools, "session_answer", new { id = refused, pending = "p1", answer = "allow" });
        Assert.True(result.Denied);
        Assert.Contains("childPermissions", result.Output);
        Assert.Single(pending.List()); // the child is still waiting
        await rig.CallAsync(denyingTools, "session_answer", new { id = refused, pending = "p1", answer = "deny" });
    }

    [Fact]
    public async Task Ask_puts_the_choice_to_the_user_and_always_allow_is_remembered_for_the_tool_for_every_child()
    {
        using var rig = new Rig();
        var prompt = new ScriptedPrompt(PermissionAnswer.AllowOnce, PermissionAnswer.AlwaysAllow, PermissionAnswer.Deny);
        var tools = rig.Tools("""{ "bash": "ask" }""", prompt);

        var (once, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","command":"npm install a"}""");
        await rig.CallAsync(tools, "session_answer", new { id = once, pending = "p1", answer = "allow", reason = "needed for the build" });
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { once }, timeout = 20 });
        Assert.Equal("AllowOnce", ChildResultOf(rig));
        var asked = Assert.Single(prompt.Asked);
        Assert.Equal("session_answer", asked.Tool);
        Assert.Equal("session_answer", asked.Reason);
        Assert.Equal("the bash tool, for all of this session's children", asked.Remembers);
        Assert.Contains(once, asked.Input.GetProperty("child").GetString());
        Assert.Equal("bash: npm install a", asked.Input.GetProperty("asked").GetString());
        Assert.Equal("needed for the build", asked.Input.GetProperty("reason").GetString());

        var (always, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","command":"npm install b"}""");
        await rig.CallAsync(tools, "session_answer", new { id = always, pending = "p1", answer = "allow" });
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { always }, timeout = 20 });
        Assert.Equal(2, prompt.Asked.Count);

        // Remembered for the tool and for any child: no dialog this time.
        var (later, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","command":"npm install c"}""");
        await rig.CallAsync(tools, "session_answer", new { id = later, pending = "p1", answer = "allow" });
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { later }, timeout = 20 });
        Assert.Equal(2, prompt.Asked.Count);
        Assert.Equal("AllowOnce", ChildResultOf(rig));

        // The tool is granted, whatever the command: nothing more is asked.
        var (other, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","command":"git push"}""");
        await rig.CallAsync(tools, "session_answer", new { id = other, pending = "p1", answer = "allow" });
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { other }, timeout = 20 });
        Assert.Equal(2, prompt.Asked.Count);
    }

    [Fact]
    public async Task Always_allow_for_a_place_outside_covers_that_place_and_no_other()
    {
        using var rig = new Rig();
        var prompt = new ScriptedPrompt(PermissionAnswer.AlwaysAllow, PermissionAnswer.AllowOnce);
        var tools = rig.Tools("""{ "read": "allow" }""", prompt);

        var (first, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","tool":"read","places":["C:/Windows/win.ini"]}""");
        await rig.CallAsync(tools, "session_answer", new { id = first, pending = "p1", answer = "allow" });
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { first }, timeout = 20 });
        Assert.Equal("the folder C:/Windows/win.ini (and everything below it), for every tool, for all of this session's children", Assert.Single(prompt.Asked).Remembers);

        var (same, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","tool":"read","places":["C:/Windows/win.ini"]}""");
        await rig.CallAsync(tools, "session_answer", new { id = same, pending = "p1", answer = "allow" });
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { same }, timeout = 20 });
        Assert.Single(prompt.Asked);

        var (other, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","tool":"read","places":["C:/Windows/system.ini"]}""");
        await rig.CallAsync(tools, "session_answer", new { id = other, pending = "p1", answer = "allow" });
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { other }, timeout = 20 });
        Assert.Equal(2, prompt.Asked.Count);
        Assert.Contains("C:/Windows/system.ini", prompt.Asked[1].Remembers);
    }

    [Fact]
    public void The_coordinators_dialog_text_says_the_request_once_and_adds_no_second_period()
    {
        var input = JsonDocument.Parse(JsonSerializer.Serialize(new { child = "ses_x", agent = "build", asked = "read (outside)", coordinatorChose = "allow", reason = "no risk." })).RootElement;
        string text = PermissionText.Describe("session_answer", input, "C:/work");
        Assert.Equal("Child ses_x (build) asked:\nread (outside)\n\nThe coordinator chose: allow\nIts reason: no risk.", text);
    }

    [Fact]
    public async Task Without_a_table_everything_asks_and_a_headless_coordinator_cannot_so_the_child_is_told_no()
    {
        using var rig = new Rig();
        var tools = rig.Tools(); // no childPermissions, and the prompt is the headless one
        var (id, _) = await ChildAskingAsync(rig, tools, """{"kind":"permission","command":"npm install"}""");
        var result = await rig.CallAsync(tools, "session_answer", new { id, pending = "p1", answer = "allow" });
        Assert.Contains("user did not allow", result.Output);
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        Assert.Equal("Deny", ChildResultOf(rig));
    }

    [Fact]
    public async Task Accepting_an_elicitation_is_checked_under_the_elicitation_key_and_declining_is_not()
    {
        using var rig = new Rig();
        var tools = rig.Tools("""{ "elicitation": "allow", "bash": "deny" }""");
        var (accepted, _) = await ChildAskingAsync(rig, tools, """{"kind":"elicitation"}""");
        Assert.False((await rig.CallAsync(tools, "session_answer", new { id = accepted, pending = "p1", answer = """{"name":"Robin"}""" })).IsError);
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { accepted }, timeout = 20 });
        Assert.Equal("accept:Robin", ChildResultOf(rig));

        var denying = rig.Tools("""{ "elicitation": "deny" }""");
        var (refused, pending) = await ChildAskingAsync(rig, denying, """{"kind":"elicitation"}""");
        Assert.True((await rig.CallAsync(denying, "session_answer", new { id = refused, pending = "p1", answer = """{"name":"Robin"}""" })).Denied);
        Assert.Single(pending.List());
        Assert.False((await rig.CallAsync(denying, "session_answer", new { id = refused, pending = "p1", answer = "decline" })).IsError);
        await rig.CallAsync(denying, "session_wait", new { ids = new[] { refused }, timeout = 20 });
        Assert.Equal("decline:", ChildResultOf(rig));
    }

    [Fact]
    public async Task An_answer_from_the_user_wins_over_a_later_one_from_the_coordinator()
    {
        using var rig = new Rig();
        var tools = rig.Tools("""{ "bash": "allow" }""");
        var (id, pending) = await ChildAskingAsync(rig, tools, """{"kind":"permission","command":"npm install"}""");
        await rig.Control.AnswerAsync(id, "p1", PendingAnswers.Permission("deny"), Token); // kc answer
        var late = await rig.CallAsync(tools, "session_answer", new { id, pending = "p1", answer = "allow" });
        Assert.True(late.IsError);
        Assert.Contains("p1", late.Output);
        await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        Assert.Equal("Deny", ChildResultOf(rig));
        Assert.Empty(pending.List());
    }

    // ---- who is offered the tools
    [Fact]
    public async Task A_coordinator_is_offered_the_session_tools_and_a_child_session_is_not()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "coordinator.json"),
            """{ "name": "coordinator", "systemPrompt": "p", "environment": false, "tools": { "session_*": "allow", "read": "allow" } }"""));
        var services = KitsuneCode.Cli.SessionWiring.Services(ConfigLoader.Load(h.Paths), h.Store, new HttpClient(), new DenyingPermissionPrompt(), new FixedElicitationAnswer("decline"));
        using var coordinator = AgentSession.Create(services, h.Sink, h.Folder, "coordinator", null);
        Assert.Equal(new[] { "session_answer", "session_list", "session_read", "session_send", "session_start", "session_stop", "session_wait" }, coordinator.OfferedTools.Select(t => t.Name).Where(n => n.StartsWith("session_")).Order());

        using var child = AgentSession.Create(services, h.Sink, h.Folder, "coordinator", null, coordinator.Id);
        Assert.DoesNotContain(child.OfferedTools, t => t.Name.StartsWith("session_"));
        Assert.Contains(child.OfferedTools, t => t.Name == "read");
    }

    [Fact]
    public async Task The_real_launcher_starts_a_child_process_and_a_send_to_the_ended_child_starts_it_again()
    {
        using var h = new SessionHarness();
        var launcher = new KcChildLauncher(info => RunKcDll(info, h));
        h.ChildLauncher = launcher;
        using var parent = h.NewSession();
        var children = parent.Children!;
        var control = new SessionControl(h.Paths, h.Store);

        string id = await children.StartAsync(null, null, "Real child", Token);
        Assert.Equal(parent.Id, h.Store.GetSession(id)!.ParentId);
        Assert.True((await control.StatusAsync(id, Token)).Live);

        // A session nobody wrote to is not kept; session_start always sends a prompt, so this one gets one too (the model server is not there, and that is fine).
        await control.SendAsync(id, "hello", Token);
        await Wait.UntilAsync(() => h.Store.GetSession(id)!.Started, Token);
        Assert.True(h.Store.GetSession(id)!.Started);
        Assert.Equal("Real child", h.Store.GetSession(id)!.Title); // the first message doesn't replace a title the parent chose

        await control.EndAsync(id, Token);
        Assert.False((await control.StatusAsync(id, Token)).Live);

        await children.EnsureRunningAsync(id, Token);
        Assert.True((await control.StatusAsync(id, Token)).Live);
        await control.EndAsync(id, Token);
    }

    [Fact]
    public async Task The_real_launcher_reports_why_a_child_could_not_start()
    {
        using var h = new SessionHarness();
        h.ChildLauncher = new KcChildLauncher(info => RunKcDll(info, h));
        using var parent = h.NewSession();
        var error = await Assert.ThrowsAsync<SessionException>(() => parent.Children!.StartAsync("no-such-agent", null, null, Token));
        Assert.Contains("no-such-agent", error.Message);
    }

    [Fact]
    public async Task The_real_launcher_gives_a_child_an_idle_timeout_and_stops_tracking_it_when_it_ends()
    {
        using var h = new SessionHarness();
        List<string> arguments = [];
        var launcher = new KcChildLauncher(info =>
        {
            RunKcDll(info, h);
            arguments = [.. info.ArgumentList];
        });
        h.ChildLauncher = launcher;
        using var parent = h.NewSession();
        var control = new SessionControl(h.Paths, h.Store);

        string id = await parent.Children!.StartAsync(null, null, "Idle child", Token);

        Assert.Equal("30m", arguments[arguments.IndexOf("--idle-timeout") + 1]);
        Assert.True(launcher.IsRunning(id));
        await control.EndAsync(id, Token);
        var tracked = (System.Collections.IDictionary)typeof(KcChildLauncher).GetField("_children", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(launcher)!;
        await Wait.UntilAsync(() => !(tracked.Count > 0), Token);
        Assert.Empty(tracked);
    }

    /// <summary>An enabled second model next to llama/local, as a user's paid model would be.</summary>
    private static void AddOtherModel(Rig rig)
    {
        string llama = Path.Combine(rig.H.Paths.ProvidersDir, "llama.json");
        File.WriteAllText(llama, File.ReadAllText(llama).Replace("\"models\": {", "\"models\": { \"other\": { \"id\": \"other-id\", \"reasoningLevels\": [\"a\", \"b\"] },"));
    }

    // ---- answers
    private static async Task<(string Id, PendingInput Pending)> ChildAskingAsync(Rig rig, IReadOnlyList<ITool> tools, string ask)
    {
        rig.H.Provider.ToolCall("ask", ask).Text("child done");
        string id = await rig.StartAsync(tools);
        var waited = await rig.CallAsync(tools, "session_wait", new { ids = new[] { id }, timeout = 20 });
        Assert.Contains("waiting for input", waited.Output);
        return (id, rig.Launcher.PendingOf(id));
    }

    private static string ChildResultOf(Rig rig) => rig.H.Provider.Requests[^1].Messages.SelectMany(m => m.ToolCalls).Last().Output;

    // ---- the real launcher

    /// <summary>The test host is not <c>dotnet</c>, so the launcher is pointed at kc.dll and the harness's config folder.</summary>
    private static void RunKcDll(System.Diagnostics.ProcessStartInfo info, SessionHarness h)
    {
        info.ArgumentList.Insert(0, Path.Combine(AppContext.BaseDirectory, "kc.dll"));
        info.FileName = "dotnet";
        info.Environment[KitsunePaths.HomeVariable] = h.Paths.Root;
    }

    /// <summary>Starts children in this process, each with its own pending input, the way <c>kc run --cli-interactive --parent</c> does in another one.</summary>
    private sealed class InProcessLauncher(SessionHarness h) : IChildLauncher, IDisposable
    {
        private readonly List<(AgentSession Session, Task Run)> _runs = [];
        private readonly Dictionary<string, Task> _byId = [];

        public Dictionary<string, PendingInput> Pending { get; } = [];
        public int Starts { get; private set; }

        public bool IsRunning(string sessionId) => _byId.TryGetValue(sessionId, out var run) && !run.IsCompleted;

        public async Task<string> StartAsync(ChildStart start, CancellationToken cancellationToken)
        {
            Starts++;
            var events = new EventBroadcaster(h.Sink);
            var pending = new PendingInput();
            var session = start.ResumeId is { } resume
                ? AgentSession.Resume(h.Services(), events, resume, start.Agent, start.Model, start.ParentId)
                : AgentSession.Create(h.Services(), events, start.Folder, start.Agent, start.Model, start.ParentId);
            if (start.Title is { } title)
            {
                session.Info.Title = title;
                h.Store.UpdateSession(session.Info);
            }
            lock (Pending)
            {
                Pending[session.Id] = pending;
            }

            var run = new InteractiveRun(session, events, pending, new RunLimits(), null, () => true);

            // The session closes when its run ends, as the process's `using` does, so its lock is released.
            var running = run.RunAsync(string.Empty, start.ResumeId is null ? "startup" : "resume").ContinueWith(_ => session.Dispose(), TaskScheduler.Default);
            _runs.Add((session, running));
            _byId[session.Id] = running;
            var control = new SessionControl(h.Paths, h.Store);
            for (int i = 0; i < 200; i++)
            {
                try
                {
                    if ((await control.StatusAsync(session.Id, cancellationToken)).State != SessionStatus.Ending)
                    {
                        return session.Id;
                    }
                }
                catch (SessionException) { }
                await Task.Delay(25, cancellationToken);
            }
            throw new SessionException("the in-process child never answered on its pipe");
        }

        public PendingInput PendingOf(string id)
        {
            lock (Pending)
            {
                return Pending[id];
            }
        }

        public void Dispose()
        {
            var control = new SessionControl(h.Paths, h.Store);
            foreach (var (session, run) in _runs)
            {
                try
                {
                    control.EndAsync(session.Id, CancellationToken.None).Wait(Patience, Token);
                }
                catch (Exception) { /* already ended */ }
                try
                {
                    run.Wait(Patience, Token);
                }
                catch (Exception) { /* ended */ }
            }
        }
    }

    /// <summary>A tool of the child that asks something through the child's pending input: <c>{"kind":"permission","command":…}</c>, <c>elicitation</c> or <c>question</c>.</summary>
    private sealed class ChildAskTool(InProcessLauncher launcher) : ITool
    {
        public string Name => "ask";
        public string Description => "Asks the coordinator.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
        {
            var pending = launcher.PendingOf(context.SessionId);
            switch (input.GetProperty("kind").GetString())
            {
                case "permission":
                    string? command = input.TryGetProperty("command", out var c) ? c.GetString() : null;
                    string tool = input.TryGetProperty("tool", out var t) ? t.GetString()! : "bash";
                    List<string> places = input.TryGetProperty("places", out var p) ? [.. p.EnumerateArray().Select(x => x.GetString()!)] : [];
                    object arguments = command is null ? new { filePath = places[0] } : new { command };
                    var request = new PermissionRequest(
                        tool,
                        JsonDocument.Parse(JsonSerializer.Serialize(arguments)).RootElement,
                        command is null ? $"{tool} (outside the working folder: {string.Join(", ", places)})" : $"bash: {command}",
                        $"the {tool} tool",
                        places);
                    return new ToolResult((await pending.WrapPermission(null).AskAsync(request, cancellationToken)).ToString());
                case "elicitation":
                    var form = new ElicitRequestParams
                    {
                        Message = "Who are you?",
                        RequestedSchema = new ElicitRequestParams.RequestSchema { Properties = { ["name"] = new ElicitRequestParams.StringSchema { Title = "Name" } }, Required = ["name"] },
                    };
                    var result = await pending.WrapElicitation(null).ElicitAsync("who", form, cancellationToken);
                    return new ToolResult($"{result.Action}:{(result.Content?.TryGetValue("name", out var v) == true ? v.GetString() : string.Empty)}");
                default:
                    var answers = await pending.WrapQuestions(null).AskAsync([new Question("Which colour?", "Colour", [new QuestionOption("Red", "warm"), new QuestionOption("Blue", "cold")], false)], cancellationToken);
                    return new ToolResult(answers is null ? "declined" : string.Join(",", answers[0].Chosen));
            }
        }
    }

    private sealed class ScriptedPrompt(params PermissionAnswer[] answers) : IPermissionPrompt
    {
        private readonly Queue<PermissionAnswer> _answers = new(answers);

        public List<PermissionRequest> Asked { get; } = [];

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Task.FromResult(_answers.Dequeue());
        }
    }

    private sealed class Rig : IDisposable
    {
        public Rig()
        {
            Launcher = new InProcessLauncher(H);
            H.ChildLauncher = Launcher;
            H.Tools.Add(new ChildAskTool(Launcher));
            H.Tools.Add(Gate);
            Parent = H.NewSession();
        }

        public SessionHarness H { get; } = new();
        public InProcessLauncher Launcher { get; }
        public AgentSession Parent { get; }
        public GateTool Gate { get; } = new();
        public SessionControl Control => new(H.Paths, H.Store);

        public IReadOnlyList<ITool> Tools(string childPermissions = "{}", IPermissionPrompt? prompt = null, Func<string, (int? Context, bool? Vision, IReadOnlyList<string>? Levels)>? detected = null, string delegateModels = "[]") =>
            SessionTools.Create(
                Parent.Children!,
                JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "coordinator", "childPermissions": {{childPermissions}}, "delegateModels": {{delegateModels}} }""", ConfigLoader.JsonOptions)!,
                prompt ?? new DenyingPermissionPrompt(),
                Parent.Permissions,
                ConfigLoader.Load(H.Paths),
                Parent.Model.Name,
                () => Parent.ReasoningEffort,
                detected);

        public async Task<ToolResult> CallAsync(IReadOnlyList<ITool> tools, string tool, object args) =>
            await tools.Single(t => t.Name == tool).ExecuteAsync(
                JsonSerializer.SerializeToElement(args),
                new ToolContext { WorkingFolder = H.Folder, SessionLogDir = H.Dir, CallId = "c" },
                Token);

        public async Task<string> StartAsync(IReadOnlyList<ITool> tools, string prompt = "do it")
        {
            var started = await CallAsync(tools, "session_start", new { prompt });
            Assert.False(started.IsError, started.Output);
            return started.Output.Split(' ')[2];
        }

        public void Dispose()
        {
            Launcher.Dispose();
            Parent.Dispose();
            H.Dispose();
        }
    }
}
