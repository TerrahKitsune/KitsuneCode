using System.Runtime.CompilerServices;
using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

/// <summary>The <c>subagent</c> tool: tasks run as agent loops inside the session's process, tagged in storage and kept out of its own view.</summary>
public class SubAgentTests
{
    private const string Worker = """
        {
          "name": "worker", "systemPrompt": "you work",
          "tools": { "read": "allow", "list": "allow", "glob": "allow", "grep": "allow", "bash": "ask", "question": "allow", "subagent": "allow" },
          "delegateModels": ["llama/other"]
        }
        """;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- one task and several
    [Fact]
    public async Task One_task_runs_as_a_sub_agent_whose_answer_is_the_result_and_whose_messages_stay_out_of_the_sessions_context()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "find where X is defined" } });
        rig.Provider.Text("X is in a.cs");
        rig.Provider.Text("all done");

        var result = await rig.Parent.RunAsync("look for X", Token);

        Assert.Equal("stop", result.Finish);
        Assert.Equal("## Task 1\nX is in a.cs", rig.ToolOutput());
        var requests = rig.Provider.Requests;
        Assert.Equal(3, requests.Count);

        // the sub-agent: its own context, the session's agent, a system prompt that says what it is, and neither subagent nor question
        var sub = requests[1];
        Assert.Equal(["find where X is defined"], sub.Messages.Select(m => m.Text));
        Assert.Contains("you work", sub.SystemPrompt);
        Assert.Contains($"Started by: session {rig.Parent.Id} (agent worker) started this run as a sub-agent. Your final message is your answer; nobody can be asked; permission asks are declined.", sub.SystemPrompt);
        Assert.DoesNotContain(sub.Tools, t => t.Name is "subagent" or "question");
        Assert.Contains(sub.Tools, t => t.Name == "read");
        Assert.Contains(requests[0].Tools, t => t.Name == "subagent");
        Assert.Contains(requests[0].Tools, t => t.Name == "question");

        // the session's next request carries its own prompt, and the tool call with its result: nothing of the sub-agent's messages
        Assert.Equal(2, requests[2].Messages.Count);
        Assert.Equal("## Task 1\nX is in a.cs", requests[2].Messages[1].ToolCalls.Single().Output);
        Assert.DoesNotContain(requests[2].Messages, m => m.SubagentId is not null);

        // storage: tagged with the call id, in time order after the call that started them
        Assert.Equal(["look for X", string.Empty, "all done"], rig.Own.Select(m => m.Text));
        var tagged = rig.All.Where(m => m.SubagentId is not null).ToList();
        Assert.Equal(["call-A", "call-A"], tagged.Select(m => m.SubagentId));
        Assert.Equal(["find where X is defined", "X is in a.cs"], tagged.Select(m => m.Text));
        Assert.Equal([Role.User, Role.Assistant], tagged.Select(m => m.Role));
        Assert.True(tagged[0].Seq > rig.Own[1].Seq && tagged[1].Seq < rig.Own[2].Seq);
        Assert.Equal("all done", rig.Parent.LastAnswer());
    }

    [Fact]
    public async Task Three_tasks_get_one_heading_each_and_a_run_of_their_own_in_storage()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "one", "two", "three" } }, "call-B");
        rig.Provider.Text("answer");
        rig.Provider.Text("answer");
        rig.Provider.Text("answer");
        rig.Provider.Text("all done");

        await rig.Parent.RunAsync("go", Token);

        Assert.Equal("## Task 1\nanswer\n\n## Task 2\nanswer\n\n## Task 3\nanswer", rig.ToolOutput());
        var runs = rig.All.Where(m => m.SubagentId is not null).GroupBy(m => m.SubagentId!).OrderBy(g => g.Key).ToList();
        Assert.Equal(["call-B#1", "call-B#2", "call-B#3"], runs.Select(g => g.Key));
        Assert.All(runs, run => Assert.Equal([Role.User, Role.Assistant], run.OrderBy(m => m.Seq).Select(m => m.Role)));
        Assert.Equal(["one", "three", "two"], runs.Select(g => g.Single(m => m.Role == Role.User).Text).Order());
        Assert.Equal(3, rig.Own.Count); // the prompt, the call and "all done": nothing of the three runs
    }

    [Fact]
    public async Task Tasks_start_at_once_so_a_provider_that_runs_requests_in_parallel_runs_them_in_parallel()
    {
        using var rig = new Rig(providers: new GatedProvider(3));

        var result = await rig.Parent.RunAsync("go", Token);

        Assert.Equal("stop", result.Finish);
        Assert.Equal("## Task 1\ndone: task 1\n\n## Task 2\ndone: task 2\n\n## Task 3\ndone: task 3", rig.ToolOutput());
    }

    [Fact]
    public async Task A_call_needs_at_least_one_task_and_each_task_a_prompt()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = Array.Empty<string>() }, "call-1");
        rig.Call(new { tasks = new[] { "  " } }, "call-2");
        rig.Provider.Text("ok");

        await rig.Parent.RunAsync("go", Token);

        var outputs = rig.Parent.Messages.SelectMany(m => m.ToolCalls).Select(c => (c.Status, c.Output)).ToList();
        Assert.Equal((ToolStatus.Error, "The parameter 'tasks' needs at least one task."), outputs[0]);
        Assert.Equal((ToolStatus.Error, "A task must not be empty."), outputs[1]);
        Assert.Equal(3, rig.Provider.Requests.Count); // no sub-agent ran
    }

    // ---- model and effort
    [Fact]
    public async Task The_default_is_the_callers_model_at_the_callers_current_effort()
    {
        using var rig = new Rig();
        rig.Parent.SetReasoningEffort("high");
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.Text("a");
        rig.Provider.Text("done");

        await rig.Parent.RunAsync("go", Token);

        var sub = rig.Provider.Requests[1];
        Assert.Equal(("llama/local", "high"), (sub.Model.Name, sub.ReasoningEffort));
        Assert.Equal(rig.Parent.ContextWindow, sub.Config.ContextWindow);
    }

    [Fact]
    public async Task Another_listed_model_and_an_effort_it_has_are_used_and_without_an_effort_that_models_own_default()
    {
        using var rig = new Rig();
        rig.Parent.SetReasoningEffort("high");
        rig.Call(new { tasks = new[] { "t" }, model = "llama/other", effort = "b" }, "call-1");
        rig.Provider.Text("from other");
        rig.Call(new { tasks = new[] { "t" }, model = "llama/other" }, "call-2");
        rig.Provider.Text("from other again");
        rig.Provider.Text("done");

        await rig.Parent.RunAsync("go", Token);

        var requests = rig.Provider.Requests;
        Assert.Equal(("llama/other", "other-id", "b"), (requests[1].Model.Name, requests[1].Model.Id, requests[1].ReasoningEffort));
        Assert.Equal(("llama/other", null), (requests[3].Model.Name, requests[3].ReasoningEffort)); // the caller's "high" doesn't exist there
        Assert.Equal(["llama/other", "llama/other"], rig.All.Where(m => m.SubagentId is not null && m.Role == Role.Assistant).Select(m => m.Model.Name));
    }

    [Fact]
    public async Task A_model_the_agent_does_not_list_and_an_effort_the_model_lacks_are_errors_that_list_what_is_valid()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "t" }, model = "llama/plain" }, "call-1");
        rig.Call(new { tasks = new[] { "t" }, model = "nowhere" }, "call-2");
        rig.Call(new { tasks = new[] { "t" }, effort = "turbo" }, "call-3");
        rig.Call(new { tasks = new[] { "t" }, model = "llama/other", effort = "high" }, "call-4");
        rig.Provider.Text("ok");

        await rig.Parent.RunAsync("go", Token);

        var calls = rig.Parent.Messages.SelectMany(m => m.ToolCalls).ToList();
        Assert.All(calls, c => Assert.Equal(ToolStatus.Error, c.Status));
        Assert.Equal("Model 'llama/plain' is not one this agent may use for sub-agents. Models: llama/local, llama/other.", calls[0].Output);
        Assert.Equal("Model 'nowhere' is not one this agent may use for sub-agents. Models: llama/local, llama/other.", calls[1].Output);
        Assert.Equal("Model 'llama/local' has no effort 'turbo'. Its efforts: low, medium, high.", calls[2].Output);
        Assert.Equal("Model 'llama/other' has no effort 'high'. Its efforts: a, b.", calls[3].Output);
        Assert.Equal(5, rig.Provider.Requests.Count); // the four refused calls started nothing
    }

    [Fact]
    public async Task The_description_lists_the_allowed_models_with_their_facts()
    {
        using var rig = new Rig();
        rig.Provider.Text("hi");
        await rig.Parent.RunAsync("go", Token);

        string description = rig.Provider.Requests[0].Tools.Single(t => t.Name == "subagent").Description;
        Assert.Contains("the default is your own model (llama/local) at your current effort", description);
        string local = description.Split('\n').Single(l => l.StartsWith("- llama/local:"));
        Assert.Contains("efforts low, medium, high (default low)", local);
        Assert.Contains("- llama/other: provider llama; context 50000; efforts a, b", description);
        Assert.DoesNotContain("- plain:", description);
    }

    [Fact]
    public async Task Without_delegateModels_only_the_callers_own_model_is_offered_and_another_enabled_model_is_refused()
    {
        using var rig = new Rig(workerJson: Worker.Replace("\"delegateModels\": [\"llama/other\"]", "\"description\": \"w\""));
        rig.Call(new { tasks = new[] { "t" }, model = "llama/other" }, "call-1");
        rig.Provider.Text("ok");

        await rig.Parent.RunAsync("go", Token);

        string description = rig.Provider.Requests[0].Tools.Single(t => t.Name == "subagent").Description;
        Assert.Contains("Leave model and effort out unless the user asked for a specific model", description);
        Assert.Contains("- llama/local:", description);
        Assert.DoesNotContain("- llama/other:", description);
        var call = rig.Parent.Messages.SelectMany(m => m.ToolCalls).Single();
        Assert.Equal(ToolStatus.Error, call.Status);
        Assert.Equal("Model 'llama/other' is not one this agent may use for sub-agents. Models: llama/local.", call.Output);
    }

    [Fact]
    public async Task A_missing_model_in_delegateModels_is_left_out_with_a_notice_and_the_agent_still_loads()
    {
        using var rig = new Rig(workerJson: Worker.Replace("[\"llama/other\"]", "[\"llama/other\", \"llama/missing\"]"));
        rig.Provider.Text("hi");
        await rig.Parent.RunAsync("go", Token);

        string description = rig.Provider.Requests[0].Tools.Single(t => t.Name == "subagent").Description;
        Assert.Contains("- llama/other:", description);
        Assert.DoesNotContain("llama/missing:", description);
        Assert.Contains(rig.H.Sink.Of<Notice>(), n => n.Message.Contains("'llama/missing'") && n.Message.Contains("missing or disabled"));
    }

    // ---- permissions
    [Fact]
    public async Task What_the_rules_allow_runs_and_an_ask_is_declined_with_the_headless_text_without_asking_anyone()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.ToolCall("bash", """{"command":"echo hi"}""", "sub-bash");
        rig.Provider.ToolCall("list", JsonSerializer.Serialize(new { path = rig.H.Folder }), "sub-list");
        rig.Provider.Text("it was declined");
        rig.Provider.Text("done");

        await rig.Parent.RunAsync("go", Token);

        var calls = rig.All.Where(m => m.SubagentId is not null).SelectMany(m => m.ToolCalls).ToDictionary(c => c.CallId);
        Assert.Equal(ToolStatus.Denied, calls["sub-bash"].Status);
        Assert.Equal("Permission denied: bash: echo hi needs the user's approval, and nobody is attached to give it. Work inside the project and its scratchpad, or say what you need so the user can arrange it.", calls["sub-bash"].Output);
        Assert.Equal(ToolStatus.Ok, calls["sub-list"].Status);
        Assert.Equal(0, rig.Prompt.Asked);
    }

    [Fact]
    public async Task The_sessions_always_allow_answers_apply_to_its_sub_agents()
    {
        using var rig = new Rig();
        rig.Parent.Permissions.Grants.GrantTool("bash");
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.ToolCall("bash", """{"command":"echo hi"}""", "sub-bash");
        rig.Provider.Text("said hi");
        rig.Provider.Text("done");

        await rig.Parent.RunAsync("go", Token);

        var bash = rig.All.Where(m => m.SubagentId is not null).SelectMany(m => m.ToolCalls).Single();
        Assert.Equal(ToolStatus.Ok, bash.Status);
        Assert.Contains("hi", bash.Output);
        Assert.Equal(0, rig.Prompt.Asked);
    }

    // ---- limits and cancel
    [Fact]
    public async Task A_sub_agents_steps_count_toward_the_runs_step_limit_and_its_task_says_it_ran_out()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.ToolCall("list", JsonSerializer.Serialize(new { path = rig.H.Folder }), "sub-1");
        rig.Provider.ToolCall("glob", """{"pattern":"*.nothing"}""", "sub-2");

        var result = await rig.Parent.RunAsync("go", Token, limits: new RunLimits { MaxSteps = 3 });

        Assert.Equal(("limit", ExitCode.Limit), (result.Finish, result.ExitCode));
        Assert.Equal(3, rig.Provider.Requests.Count); // the session's step, then two of the sub-agent's; its third is refused
        Assert.Equal("maxSteps", Assert.Single(rig.H.Sink.Of<LimitHit>()).Limit); // the session's own, after the sub-agent's
        Assert.Equal("## Task 1\nDid not finish: stopped at the run limit maxSteps.\nIt had written no answer.", rig.ToolOutput());
        Assert.Equal(3, result.Totals.Steps);
    }

    [Fact]
    public async Task A_sub_agents_environment_names_the_scratchpad_of_the_session_that_spawned_it()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.Text("x").Text("all done");

        await rig.Parent.RunAsync("go", Token);

        Assert.Contains($"Scratchpad: {rig.Parent.ScratchDir} (temporary files for this session; not part of the project)", rig.Provider.Requests[1].SystemPrompt);
    }

    [Fact]
    public async Task A_sub_agent_that_repeats_a_call_past_the_refusal_ends_as_a_limit_and_the_task_says_so()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "t" } });
        for (int i = 0; i < 5; i++)
        {
            rig.Provider.ToolCall("glob", """{"pattern":"*.nothing"}""", $"sub-{i}");
        }

        rig.Provider.Text("done");

        var result = await rig.Parent.RunAsync("go", Token);

        Assert.Equal("stop", result.Finish); // only the sub-agent ran into it
        Assert.Contains("stopped at the run limit repeatLimit", rig.ToolOutput());
    }

    [Fact]
    public async Task A_sub_agents_tool_calls_count_toward_the_runs_tool_call_limit()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.ToolCall("list", JsonSerializer.Serialize(new { path = rig.H.Folder }), "sub-1");
        rig.Provider.ToolCall("glob", """{"pattern":"*.nothing"}""", "sub-2");
        rig.Provider.Text("done");

        var result = await rig.Parent.RunAsync("go", Token, limits: new RunLimits { MaxToolCalls = 2 });

        Assert.Equal("stop", result.Finish); // only the sub-agent ran into it
        var sub = rig.All.Where(m => m.SubagentId is not null).SelectMany(m => m.ToolCalls).ToList();
        Assert.Equal([ToolStatus.Ok, ToolStatus.Error], sub.Select(c => c.Status)); // the session's subagent call was the first of two
        Assert.Contains("maxToolCalls", sub[1].Output);
        Assert.Contains("stopped at the run limit maxToolCalls", rig.ToolOutput());
        Assert.Equal(2, result.Totals.ToolCalls);
    }

    [Fact]
    public async Task Cancelling_the_run_cancels_the_sub_agents_with_it()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.Hang();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var run = rig.Parent.RunAsync("go", cancel.Token);
        await Wait.UntilAsync(() => !(rig.Provider.Requests.Count < 2), Token);
        Assert.Equal(2, rig.Provider.Requests.Count);
        cancel.Cancel();
        var result = await run.WaitAsync(Patience, Token);

        Assert.Equal(("cancelled", ExitCode.Cancelled), (result.Finish, result.ExitCode));
        var reply = rig.All.Last(m => m.SubagentId is not null);
        Assert.Equal((MessageState.Incomplete, "cancelled"), (reply.State, reply.Error));
        var call = rig.Parent.Messages.SelectMany(m => m.ToolCalls).Single();
        Assert.Equal((ToolStatus.Error, "Not completed: the run was stopped."), (call.Status, call.Output));
    }

    // ---- the session's own view
    [Fact]
    public async Task The_subagent_tool_is_offered_to_a_session_and_not_to_a_child_session()
    {
        using var rig = new Rig();
        rig.Provider.Text("hi");
        await rig.Parent.RunAsync("go", Token);
        Assert.Contains(rig.Parent.OfferedTools, t => t.Name == "subagent");

        // a child session (started by another) is never offered it
        using var child = AgentSession.Create(rig.Services(), rig.H.Sink, rig.H.Folder, "worker", null, rig.Parent.Id);
        Assert.DoesNotContain(child.OfferedTools, t => t.Name == "subagent");
    }

    [Fact]
    public async Task Usage_of_every_sub_agent_call_has_the_purpose_subagent_and_stats_show_it_on_a_line_of_its_own()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "a", "b" } });
        rig.Provider.Text("x");
        rig.Provider.Text("y");
        rig.Provider.Text("all done");

        await rig.Parent.RunAsync("go", Token);

        var usage = rig.H.Store.Usage(rig.Parent.Id);
        Assert.Equal(2, usage.Count(u => u.Purpose == AgentSession.SubagentPurpose));
        Assert.Equal(2, usage.Count(u => u.Purpose.Length == 0));
        Assert.Equal(string.Empty, rig.Parent.LastUsage!.Purpose);

        var stats = SessionStats.Compute(rig.H.Store, rig.Parent.Id);
        Assert.Equal((1, 2, 1), (stats.Turns, stats.Steps, stats.Replies)); // the session's call and its answer, not the two sub-agent steps
        Assert.Equal(1, stats.Tools["subagent"].Calls);
        Assert.Equal(200, stats.Tokens.Prompt);
        Assert.Equal(2, stats.Subagents.Calls);
        Assert.Equal(200, stats.Subagents.Tokens.Prompt);
        Assert.Contains("sub-agents:  2 model calls, prompt 200", stats.ToText());
        Assert.Equal(2, (int)stats.ToJson()["subagents"]!["calls"]!);
    }

    [Fact]
    public async Task Counts_the_last_answer_resume_and_the_prompt_history_leave_the_sub_agent_out()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "sub task" } });
        rig.Provider.Text("sub answer");
        rig.Provider.Text("the answer");
        await rig.Parent.RunAsync("the prompt", Token);

        Assert.Equal(3, rig.Parent.MessageCount);
        Assert.Equal("the answer", rig.Parent.LastAnswer());
        var info = rig.H.Store.GetSession(rig.Parent.Id)!;
        Assert.Equal(3, info.MessageCount);
        Assert.Equal(["the prompt"], rig.H.Store.UserPrompts(rig.H.Folder, 10));
        Assert.Equal(3, SessionStatus.FromStore(info, 0, false, SessionStatus.NotLive).Messages);

        string id = rig.Parent.Id;
        rig.Parent.Dispose();
        using var resumed = AgentSession.Resume(rig.Services(), rig.H.Sink, id, "worker", null);
        Assert.Equal(3, resumed.MessageCount);
        Assert.Equal("the answer", resumed.LastAnswer());
        Assert.DoesNotContain(resumed.Context(), m => m.SubagentId is not null);
    }

    [Fact]
    public async Task Undo_takes_the_turns_sub_agent_messages_with_it_and_leaves_an_earlier_turns()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "first sub" } }, "call-1");
        rig.Provider.Text("first sub answer");
        rig.Provider.Text("first done");
        rig.Call(new { tasks = new[] { "second sub" } }, "call-2");
        rig.Provider.Text("second sub answer");
        rig.Provider.Text("second done");
        await rig.Parent.RunAsync("first", Token);
        await rig.Parent.RunAsync("second", Token);

        var undone = rig.Parent.UndoLastTurn();

        Assert.Equal("second", undone!.Prompt);
        Assert.Equal(["first", string.Empty, "first done"], rig.Parent.Messages.Select(m => m.Text));
        Assert.Equal(["call-1", "call-1"], rig.All.Where(m => m.SubagentId is not null).Select(m => m.SubagentId));
        Assert.Equal(1, rig.H.Store.Usage(rig.Parent.Id).Count(u => u.Purpose == AgentSession.SubagentPurpose));
        Assert.Equal("first done", rig.Parent.Messages[^1].Text);
    }

    [Fact]
    public async Task Compaction_summarises_the_sessions_own_messages_only()
    {
        using var rig = new Rig();
        File.WriteAllText(Path.Combine(rig.H.Folder, "zz-marker.txt"), "x");
        rig.Call(new { tasks = new[] { "list the folder" } });
        rig.Provider.ToolCall("list", JsonSerializer.Serialize(new { path = rig.H.Folder }), "sub-list"); // only the sub-agent sees this output
        rig.Provider.Text("listed it");
        rig.Provider.Text("first done");
        rig.Provider.Text("second done");
        rig.Provider.Text("the summary");
        await rig.Parent.RunAsync("first", Token);
        await rig.Parent.RunAsync("second", Token);

        Assert.True(await rig.Parent.CompactAsync("manual", Token));

        var summary = rig.Provider.Requests[^1];
        Assert.DoesNotContain(summary.Messages, m => m.SubagentId is not null);
        Assert.DoesNotContain("zz-marker", string.Join("\n", summary.Messages.SelectMany(m => m.ToolCalls).Select(c => c.Output)));
        Assert.DoesNotContain(rig.Parent.Context(), m => m.SubagentId is not null);
        Assert.Contains(rig.All, m => m.SubagentId is not null); // still stored
    }

    [Fact]
    public async Task The_generated_title_is_made_from_the_sessions_prompt_and_answer_not_a_sub_agents()
    {
        using var rig = new Rig(titles: true);
        rig.Provider.ToolCall("subagent", """{"tasks":["sub task"]}""", "call-T");
        rig.Provider.Text("sub answer");
        rig.Provider.Text("the answer");
        rig.Provider.Text("A good title");
        var session = rig.Parent;

        await session.RunAsync("the real prompt", Token);
        await session.TitleTask.WaitAsync(Patience, Token);

        string titleRequest = rig.Provider.Requests[^1].Messages[0].Text;
        Assert.Contains("User: the real prompt", titleRequest);
        Assert.Contains("Assistant: the answer", titleRequest);
        Assert.DoesNotContain("sub", titleRequest);
        Assert.Equal("A good title", rig.H.Store.GetSession(session.Id)!.Title);
    }

    // ---- kc read, export
    [Fact]
    public async Task A_run_of_one_task_is_shown_under_its_tool_call_too()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "only task" } });
        rig.Provider.Text("answer");
        rig.Provider.Text("all done");
        await rig.Parent.RunAsync("the prompt", Token);
        var control = new SessionControl(rig.H.Paths, rig.H.Store);

        string text = TranscriptText.Render(control.Read(rig.Parent.Id, null, subagents: true));

        Assert.Contains("sub-agent call-A:", text);
        Assert.Contains("    task:\n    only task", text);
    }

    [Fact]
    public async Task Read_shows_the_sub_agent_runs_under_their_tool_call_only_when_asked_for_them()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "first task", "second task" } });
        rig.Provider.Text("answer");
        rig.Provider.Text("answer");
        rig.Provider.Text("all done");
        await rig.Parent.RunAsync("the prompt", Token);
        var control = new SessionControl(rig.H.Paths, rig.H.Store);

        string plain = TranscriptText.Render(control.Read(rig.Parent.Id, null));
        Assert.DoesNotContain("sub-agent", plain);
        Assert.DoesNotContain("task:\n", plain);

        string text = TranscriptText.Render(control.Read(rig.Parent.Id, null, subagents: true));
        int call = text.IndexOf("· subagent", StringComparison.Ordinal);
        int one = text.IndexOf("sub-agent call-A#1:", StringComparison.Ordinal);
        int two = text.IndexOf("sub-agent call-A#2:", StringComparison.Ordinal);
        int done = text.IndexOf("all done", StringComparison.Ordinal);
        Assert.True(call > 0 && call < one && one < two && two < done, text);
        Assert.Contains("    task:\n    first task", text);
        Assert.Contains("    task:\n    second task", text);

        // --last keeps the sub-agent runs that started within the kept messages
        Assert.DoesNotContain("sub-agent call-A", TranscriptText.Render(control.Read(rig.Parent.Id, 1, subagents: true)));
        Assert.Contains("sub-agent call-A#1:", TranscriptText.Render(control.Read(rig.Parent.Id, 3, subagents: true)));

        var json = SessionExporter.Export(rig.H.Store, rig.Parent.Id, subagents: true);
        Assert.Equal(3, json["messages"]!.AsArray().Count);
        var marked = json["subagentMessages"]!.AsArray();
        Assert.Equal(4, marked.Count);
        Assert.Equal(["call-A#1", "call-A#1", "call-A#2", "call-A#2"], marked.Select(m => (string)m!["info"]!["subagentId"]!).Order());
        Assert.Empty(SessionExporter.Export(rig.H.Store, rig.Parent.Id)["subagentMessages"]!.AsArray());
    }

    [Fact]
    public async Task Export_lists_the_sub_agent_messages_apart_from_the_sessions_own_each_marked()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "the task" } });
        rig.Provider.Text("sub answer");
        rig.Provider.Text("done");
        await rig.Parent.RunAsync("go", Token);

        var export = KitsuneCode.Core.Export.SessionExporter.Export(rig.H.Store, rig.Parent.Id, subagents: true);

        Assert.Equal(3, export["messages"]!.AsArray().Count);
        Assert.All(export["messages"]!.AsArray(), m => Assert.Null(m!["info"]!["subagentId"]));
        var sub = export["subagentMessages"]!.AsArray();
        Assert.Equal(["the task", "sub answer"], sub.Select(m => (string)m!["parts"]![0]!["text"]!));
        Assert.All(sub, m => Assert.Equal("call-A", (string)m!["info"]!["subagentId"]!));
    }

    // ---- the window
    [Fact]
    public void The_tool_row_shows_its_tasks_and_a_live_step_count_that_the_result_replaces()
    {
        var blocks = new List<KitsuneCode.Cli.Ui.Block>();
        var builder = new KitsuneCode.Cli.Ui.TranscriptBuilder(blocks);
        var input = JsonDocument.Parse("""{"tasks":["find X","summarise README"]}""").RootElement;

        builder.Apply(new ToolStarted("call-W", "subagent", input));
        var row = blocks.Single();
        Assert.Equal("subagent  2 tasks: find X", row.Title);
        Assert.Equal("running…", row.Status);

        builder.Apply(new SubAgentProgress("call-W#1", 3, 2, false));
        builder.Apply(new SubAgentProgress("call-W#2", 1, 0, false));
        Assert.Equal("running… task 1: 3 steps · task 2: 1 step", row.Status);
        builder.Apply(new SubAgentProgress("call-W#1", 4, 3, true));
        Assert.Equal("running… task 1: done, 4 steps · task 2: 1 step", row.Status);

        builder.Apply(new ToolFinished("call-W", "subagent", "ok", "## Task 1\nA", false, 1234));
        Assert.StartsWith("✓", row.Status);
        Assert.Contains("## Task 1", row.Body.ToString());
        Assert.False(builder.Apply(new SubAgentProgress("call-W#2", 9, 9, false))); // a late event doesn't bring "running" back
        Assert.StartsWith("✓", row.Status);

        var single = new List<KitsuneCode.Cli.Ui.Block>();
        var one = new KitsuneCode.Cli.Ui.TranscriptBuilder(single);
        one.Apply(new ToolStarted("c1", "subagent", JsonDocument.Parse("""{"tasks":["only one"]}""").RootElement));
        one.Apply(new SubAgentProgress("c1", 2, 1, false));
        Assert.Equal("subagent  only one", single[0].Title);
        Assert.Equal("running… 2 steps", single[0].Status);
    }

    [Fact]
    public async Task Progress_events_reach_the_sessions_sink_and_nothing_else_of_the_sub_agents_stream_does()
    {
        using var rig = new Rig();
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.ToolCall("list", JsonSerializer.Serialize(new { path = rig.H.Folder }), "sub-1");
        rig.Provider.Text("sub answer");
        rig.Provider.Text("done");

        await rig.Parent.RunAsync("go", Token);

        var progress = rig.H.Sink.Of<SubAgentProgress>().ToList();
        Assert.Equal([(1, 0, false), (1, 1, false), (2, 1, false), (2, 1, true)], progress.Select(p => (p.Steps, p.ToolCalls, p.Done)));
        Assert.All(progress, p => Assert.Equal("call-A", p.SubagentId));
        Assert.DoesNotContain(rig.H.Sink.Of<TextDelta>(), t => t.Text.Contains("sub answer"));
        Assert.DoesNotContain(rig.H.Sink.Of<ToolStarted>(), t => t.CallId == "sub-1");
        Assert.Single(rig.H.Sink.Of<RunDone>());
        Assert.Equal("subagent", RunEventJson.ToJson(progress[0])["type"]!.ToString());
    }

    [Fact]
    public async Task A_sub_agent_that_compacts_keeps_its_summary_out_of_the_sessions_own_messages()
    {
        const string Compacting = """
            {
              "name": "worker", "systemPrompt": "you work",
              "tools": { "list": "allow", "subagent": "allow" },
              "compaction": { "at": 0.0005, "keepSteps": 1 }
            }
            """;
        using var rig = new Rig(workerJson: Compacting);
        string list = JsonSerializer.Serialize(new { path = rig.H.Folder });
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.ToolCall("list", list, "sub-1").ToolCall("list", list, "sub-2");
        rig.Provider.Text("THE SUMMARY");
        rig.Provider.Text("sub answer");
        rig.Provider.Text("done");

        await rig.Parent.RunAsync("go", Token);

        Assert.DoesNotContain(rig.Own, m => m.Parts.OfType<CompactionPart>().Any());
        var marker = Assert.Single(rig.All, m => m.Parts.OfType<CompactionPart>().Any());
        Assert.Equal("call-A", marker.SubagentId);
    }

    [Fact]
    public async Task A_sub_agent_that_ends_with_an_empty_reply_has_no_answer_and_not_an_earlier_steps_text()
    {
        using var rig = new Rig();
        string list = JsonSerializer.Serialize(new { path = rig.H.Folder });
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.Reply(
            new TextChunk("Let me look around."),
            new ToolCallBegun(0, "sub-1", "list"),
            new ToolCallArguments(0, list),
            new CallFinished("tool_calls", new ProviderUsage(100, 0, 5, null, null, null)));
        rig.Provider.Reply(new CallFinished("stop", new ProviderUsage(100, 0, 0, null, null, null)));
        rig.Provider.Text("done");

        await rig.Parent.RunAsync("go", Token);

        Assert.Equal("## Task 1\nIt finished without writing an answer.", rig.ToolOutput());
    }

    [Fact]
    public async Task The_sessions_Stop_hook_runs_for_its_own_reply_only_and_a_sub_agent_gets_the_SessionStart_context()
    {
        string bash = ShellDetector.Detect().Path!.Replace("\\", "\\\\");
        using var dir = new TempDir();
        string count = dir.Combine("stops.txt").Replace('\\', '/');
        string stop = dir.File("stop.sh", $"#!/bin/bash\ncat > /dev/null\necho ran >> {count}\n").Replace('\\', '/');
        string start = dir.File("start.sh", "#!/bin/bash\ncat > /dev/null\necho '{\"hookSpecificOutput\":{\"additionalContext\":\"FROM THE START HOOK\"}}'\n").Replace('\\', '/');
        string worker = $$"""
            {
              "name": "worker", "systemPrompt": "you work",
              "tools": { "list": "allow", "subagent": "allow" },
              "hooks": { "Stop": [ { "command": "\"{{bash}}\" {{stop}}" } ], "SessionStart": [ { "command": "\"{{bash}}\" {{start}}" } ] }
            }
            """;
        using var rig = new Rig(workerJson: worker);
        await rig.Parent.StartAsync("startup", Token);
        rig.Call(new { tasks = new[] { "t" } });
        rig.Provider.Text("sub answer");
        rig.Provider.Text("done");

        await rig.Parent.RunAsync("go", Token);

        Assert.Single(File.ReadAllLines(count));
        Assert.Contains("FROM THE START HOOK", rig.Provider.Requests[1].SystemPrompt);
    }

    [Fact]
    public async Task Sub_agent_tasks_run_a_few_at_a_time_not_all_at_once()
    {
        var provider = new SlowProvider();
        using var rig = new Rig(providers: provider);

        var result = await rig.Parent.RunAsync("go", Token);

        Assert.Equal("stop", result.Finish);
        Assert.InRange(provider.MostAtOnce, 2, AgentSession.MaxParallelSubAgents);
        Assert.Equal(10, rig.ToolOutput().Split("## Task ").Length - 1);
    }

    [Fact]
    public async Task A_server_asked_for_its_slots_when_the_sub_agents_start_limits_them_though_the_model_is_fully_configured()
    {
        var provider = new SlowProvider { Slots = 1 };
        using var rig = new Rig(providers: provider);

        await rig.Parent.RunAsync("go", Token);

        Assert.Equal(1, provider.MostAtOnce);
    }

    [Fact]
    public async Task A_servers_slot_count_limits_the_sub_agents_of_the_same_model()
    {
        var provider = new SlowProvider();
        using var rig = new Rig(providers: provider);

        // The session's own model server reports one slot: tasks on the same model go one after another.
        var loaded = (LoadedModel)typeof(AgentSession).GetField("_loaded", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(rig.Parent)!;
        loaded.TakeSlots(loaded.Alias!, 1);
        await rig.Parent.RunAsync("go", Token);

        Assert.Equal(1, provider.MostAtOnce);
    }

    [Fact]
    public async Task The_tool_descriptions_after_a_model_switch_do_not_carry_the_previous_models_server_facts()
    {
        using var rig = new Rig();
        rig.H.Provider.LoadedVision = true;
        using var session = AgentSession.Create(rig.Services(), rig.H.Sink, rig.H.Folder, "worker", "llama/plain");
        await session.LoadedModelLookup;
        Assert.True(session.Vision);

        rig.H.Provider.LoadedVision = null; // the other model's server reports nothing
        session.SwitchModel("llama/other");

        string description = session.OfferedTools.Single(t => t.Name == "subagent").Description;
        Assert.Contains("- llama/other:", description);
        Assert.DoesNotContain("sees images", description);
    }

    private static void Configure(KitsunePaths paths, string worker)
    {
        string models = """
            "models": {
                "other": { "id": "other-id", "contextWindow": 50000, "reasoningLevels": ["a", "b"] },
                "plain": { "id": "plain-id" },
            """;
        string llama = Path.Combine(paths.ProvidersDir, "llama.json");
        File.WriteAllText(llama, File.ReadAllText(llama).Replace("\"models\": {", models));
        File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace("\"retries\": 3", "\"retries\": 3, \"titles\": \"generated\""));
        File.WriteAllText(Path.Combine(paths.AgentsDir, "worker.json"), worker);
    }

    private sealed class NoQuestions : IQuestionAsker
    {
        public Task<IReadOnlyList<QuestionAnswer>?> AskAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QuestionAnswer>?>(null);
    }

    private sealed class CountingPrompt : IPermissionPrompt
    {
        public int Asked;

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(PermissionAnswer.AllowOnce);
        }
    }

    /// <summary>A harness whose sessions are wired as <c>kc</c> wires them (the real tool set), on a scripted provider unless another is given.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly IProviderFactory? _providers;
        private readonly bool _titles;

        public Rig(IProviderFactory? providers = null, bool titles = false, string workerJson = Worker)
        {
            H = new SessionHarness(paths => Configure(paths, workerJson));
            _providers = providers;
            _titles = titles;
            Parent = AgentSession.Create(Services(), H.Sink, H.Folder, "worker", null);
        }

        public SessionHarness H { get; }
        public CountingPrompt Prompt { get; } = new();
        public AgentSession Parent { get; }

        public ScriptedProvider Provider => H.Provider;

        public IReadOnlyList<Message> Own => H.Store.Messages(Parent.Id);
        public IReadOnlyList<Message> All => H.Store.Messages(Parent.Id, subagents: true);

        public SessionServices Services()
        {
            var wired = KitsuneCode.Cli.SessionWiring.Services(ConfigLoader.Load(H.Paths), H.Store, new HttpClient(), Prompt, new FixedElicitationAnswer("decline"), generateTitles: _titles, questions: new NoQuestions());
            return new SessionServices
            {
                Config = wired.Config, Store = wired.Store, Providers = _providers ?? H.Provider, Tools = wired.Tools,
                Elicitation = wired.Elicitation, GenerateTitles = wired.GenerateTitles, Delay = (_, _) => Task.CompletedTask,
            };
        }

        /// <summary>The parent calls <c>subagent</c> (step 1), the scripted sub-agents answer, the parent says "all done".</summary>
        public ScriptedProvider Call(object arguments, string callId = "call-A") => H.Provider.ToolCall("subagent", JsonSerializer.Serialize(arguments), callId);

        public string ToolOutput() => Parent.Messages.SelectMany(m => m.ToolCalls).Single(c => c.Tool == "subagent").Output;

        public void Dispose()
        {
            Parent.Dispose();
            H.Dispose();
        }
    }

    /// <summary>Every sub-agent's call waits until all of them have arrived, so only tasks that run at once get through.</summary>
    private sealed class GatedProvider(int tasks) : IChatProvider, IProviderFactory
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public IChatProvider For(string providerName) => this;

        public async IAsyncEnumerable<ProviderEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            var usage = new ProviderUsage(100, 10, 5, null, null, null);
            if (request.SystemPrompt.Contains("as a sub-agent"))
            {
                if (Interlocked.Increment(ref _arrived) == tasks)
                {
                    _all.SetResult();
                }

                await _all.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                yield return new TextChunk("done: " + request.Messages.Last(m => m.Role == Role.User).Text);
                yield return new CallFinished("stop", usage);
            }
            else if (request.Messages.Any(m => m.ToolCalls.Any()))
            {
                yield return new TextChunk("all done");
                yield return new CallFinished("stop", usage);
            }
            else
            {
                yield return new ToolCallBegun(0, "call-P", "subagent");
                yield return new ToolCallArguments(0, JsonSerializer.Serialize(new { tasks = Enumerable.Range(1, tasks).Select(i => $"task {i}") }));
                yield return new CallFinished("tool_calls", usage);
            }
        }
    }

    private sealed class SlowProvider : IChatProvider, IProviderFactory, ILoadedModelLookup
    {
        private int _running;
        private int _most;

        /// <summary>The slot count the server reports when asked; none when null.</summary>
        public int? Slots { get; set; }
        public int MostAtOnce => _most;

        public Task<LoadedModelInfo> LoadedModelAsync(CancellationToken cancellationToken, bool askSlots = false) => Task.FromResult(new LoadedModelInfo(null, null, null, askSlots ? Slots : null));

        public Task<string?> FirstListedModelAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public IChatProvider For(string providerName) => this;

        public async IAsyncEnumerable<ProviderEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var usage = new ProviderUsage(100, 0, 5, null, null, null);
            if (request.Tools.Any(t => t.Name == "subagent"))
            {
                if (request.Messages.Any(m => m.ToolCalls.Any()))
                {
                    yield return new TextChunk("all done");
                    yield return new CallFinished("stop", usage);
                    yield break;
                }
                yield return new ToolCallBegun(0, "call-A", "subagent");
                yield return new ToolCallArguments(0, JsonSerializer.Serialize(new { tasks = Enumerable.Range(1, 10).Select(i => $"task {i}") }));
                yield return new CallFinished("tool_calls", usage);
                yield break;
            }
            int now = Interlocked.Increment(ref _running);
            int seen;
            while (now > (seen = Volatile.Read(ref _most)))
            {
                Interlocked.CompareExchange(ref _most, now, seen);
            }

            try
            {
                await Task.Delay(60, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
            yield return new TextChunk("answer");
            yield return new CallFinished("stop", usage);
        }
    }
}
