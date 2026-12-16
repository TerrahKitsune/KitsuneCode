using System.Text.Json;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using KitsuneCode.Tests.Agent;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;
using Terminal.Gui.Views;

namespace KitsuneCode.Tests.Ui;

/// <summary>The full-screen window driven with Terminal.Gui's input injection, on a scripted model.</summary>
[Collection("ui")]
public class ChatWindowTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAEklEQVR4nGP4z8DAwMDAwMDAAAAZ/wH/2X1TjwAAAABJRU5ErkJggg==");

    private static readonly AccountBalance Rich = new(true, [new BalanceAmount("USD", "8.42")]);

    [Fact]
    public void A_turn_streams_into_blocks_and_a_block_toggles()
    {
        using var h = new SessionHarness();
        h.Provider.Reply(
            new ReasoningChunk("let me echo"),
            new ToolCallBegun(0, "c1", "echo"),
            new ToolCallArguments(0, """{"text":"hi"}"""),
            new CallFinished("tool_calls", new ProviderUsage(1200, 0, 5, null, null, null)))
            .Text("done");
        Drive(h, async (app, window) =>
        {
            await Type(app, "say hi");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");
            var kinds = window.Transcript.Blocks.Select(b => b.Kind).ToList();
            Assert.Equal([BlockKind.Notice, BlockKind.User, BlockKind.Reasoning, BlockKind.Tool, BlockKind.Answer], kinds);
            var tool = window.Transcript.Blocks.Single(b => b.Kind == BlockKind.Tool);
            Assert.Equal("echo", tool.Title);
            Assert.StartsWith("✓", tool.Status);
            Assert.Contains("echo: hi", tool.Body.ToString());
            Assert.False(tool.Expanded);

            // Ctrl+T into the transcript, pick the last collapsible block (the tool), toggle it.
            await OnUi(app, () =>
            {
                app.InjectKey(Key.T.WithCtrl);
                app.InjectKey(Key.CursorDown);
                app.InjectKey(Key.CursorDown);
                app.InjectKey(Key.Enter);
            });
            await Until(app, () => tool.Expanded, "the tool block to expand");
        });
    }

    [Fact]
    public void The_arrow_keys_in_the_transcript_start_at_the_blocks_on_screen_not_at_the_top_of_a_long_session()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            Block first = null!;
            Block last = null!;
            await OnUi(app, () =>
            {
                for (int i = 0; i < 300; i++)
                {
                    var block = new Block(BlockKind.Tool, $"tool {i}") { Status = "✓" };
                    block.Body.Append("output");
                    first ??= block;
                    last = block;
                    window.Transcript.Blocks.Add(block);
                }

                window.Transcript.ScrollToEnd();
            });
            await OnUi(app, () =>
            {
                app.InjectKey(Key.T.WithCtrl);
                app.InjectKey(Key.CursorUp);
                app.InjectKey(Key.Enter);
            });
            await Until(app, () => last.Expanded, "the block at the bottom to expand");
            Assert.False(first.Expanded);
        });
    }

    [Fact]
    public void An_answer_shows_as_markdown_and_dragging_across_it_copies_the_displayed_text()
    {
        using var h = new SessionHarness();
        h.Provider.Text("# Title\n\nSome **bold** text\n\n- one\n- two");
        string? copied = null;
        Drive(h, async (app, window) =>
        {
            await OnUi(app, () => window.Transcript.Copied = text => copied = text);
            await Type(app, "go");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");
            IReadOnlyList<string> rows = [];
            await OnUi(app, () =>
            {
                window.Transcript.Changed();
                rows = window.Transcript.Rows;
            });
            int title = rows.ToList().IndexOf("Title");
            Assert.True(title >= 0, string.Join("|", rows));
            Assert.Contains("Some bold text", rows);
            Assert.Contains("• one", rows);
            await OnUi(app, () =>
            {
                var t = window.Transcript;
                t.NewMouseEvent(new Mouse { Position = new System.Drawing.Point(0, title), Flags = MouseFlags.LeftButtonPressed });
                t.NewMouseEvent(new Mouse { Position = new System.Drawing.Point(30, title + 5), Flags = MouseFlags.LeftButtonReleased });
            });
            Assert.Equal("Title\n\nSome bold text\n\n• one\n• two", copied);
        });
    }

    [Fact]
    public void The_copy_note_takes_the_place_of_the_state_only_for_a_moment()
    {
        using var h = new SessionHarness();
        h.Provider.Text("an answer");
        Drive(h, async (app, window) =>
        {
            await Type(app, "go");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");

            await OnUi(app, () => window.Transcript.Copied!("abc"));
            Assert.True(window.State is "Copied 3 chars" or "Copy failed", window.State);
            await Until(app, () => window.State == "Ready", "the state after the note");
        });
    }

    [Fact]
    public void Copy_command_puts_the_raw_markdown_of_the_last_answer_on_the_clipboard()
    {
        using var h = new SessionHarness();
        const string Raw = "# Title\n\nSome **bold** text";
        h.Provider.Text(Raw);
        Drive(h, async (app, window) =>
        {
            await Type(app, "go");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");
            await Type(app, "/copy");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("Copied the last answer.") || b.Body.ToString() == "Nothing to copy."), "the copy notice");
            Assert.Contains(window.Transcript.Blocks, b => b.Body.ToString().StartsWith("Copied the last answer."));
            string? onClipboard = null;
            await OnUi(app, () => app.Clipboard!.TryGetClipboardData(out onClipboard));
            Assert.Equal(Raw, onClipboard);
        });
    }

    [Fact]
    public async Task Resume_without_an_id_opens_the_most_recently_used_other_session_of_the_folder()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a").Text("b");
        foreach (var prompt in new[] { "first", "second" })
        {
            using var earlier = h.NewSession();
            await earlier.RunAsync(prompt, CancellationToken.None);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Drive(h, async (app, window) =>
        {
            await Type(app, "/resume");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.User && b.Body.ToString() == "second"), "the newer earlier session");
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Kind == BlockKind.User && b.Body.ToString() == "first");
        });
    }

    [Fact]
    public void The_control_pipe_drives_the_window_like_the_keyboard()
    {
        using var h = new SessionHarness();
        var gate = new GateTool();
        h.Tools.Add(gate);
        h.Provider.Text("first answer").ToolCall("gate", "{}").Text("second answer");
        Drive(
            h,
            async (app, window) =>
            {
                var control = new SessionControl(h.Paths, h.Store);
                string id = h.Store.ListRecordedLive(null).Single().Id;
                var token = TestContext.Current.CancellationToken;

                // Idle: send starts a turn, drawn as a typed message.
                Assert.Equal(SessionStatus.Idle, (await control.StatusAsync(id, token)).State);
                Assert.Equal(ControlTarget.Started, await control.SendAsync(id, "hello", token));
                await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the first answer");
                Assert.Contains(window.Transcript.Blocks, b => b.Kind == BlockKind.User && b.Body.ToString() == "hello");

                // Running: send queues, shown as queued, and joins at the next step; status says running.
                Assert.Equal(ControlTarget.Started, await control.SendAsync(id, "use the gate", token));
                await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.Equal(SessionStatus.Running, (await control.StatusAsync(id, token)).State);
                Assert.Equal(ControlTarget.Queued, await control.SendAsync(id, "and then this", token));
                await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.User && b.Body.ToString() == "and then this"), "the queued message");
                gate.Release.SetResult();
                await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Count(b => b.Kind == BlockKind.Answer) == 2, "the second answer");
                Assert.Equal("and then this", h.Provider.Requests[^1].Messages.Last(m => m.Role == Role.User).Text);
            },
            control: true);
    }

    [Fact]
    public void Cancel_over_the_control_pipe_stops_the_run_like_Esc_Esc()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        Drive(
            h,
            async (app, window) =>
            {
                var control = new SessionControl(h.Paths, h.Store);
                string id = h.Store.ListRecordedLive(null).Single().Id;
                var token = TestContext.Current.CancellationToken;
                await control.SendAsync(id, "go", token);
                await Until(app, () => h.Provider.Requests.Count == 1, "the request");
                Assert.Equal(ControlTarget.Cancelled, await control.CancelAsync(id, token));
                await Until(app, () => window.State == "Cancelled", "the run to be cancelled");
                Assert.Equal(ControlTarget.NothingRunning, await control.CancelAsync(id, token));
            },
            control: true);
    }

    [Fact]
    public void A_console_command_over_the_control_pipe_runs_in_the_window_and_redraws_it()
    {
        using var h = new SessionHarness();
        h.Provider.Text("first answer");
        Drive(
            h,
            async (app, window) =>
            {
                var control = new SessionControl(h.Paths, h.Store);
                string id = h.Store.ListRecordedLive(null).Single().Id;
                var token = TestContext.Current.CancellationToken;
                await control.SendAsync(id, "hello", token);
                await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the first answer");

                var renamed = await control.CommandAsync(id, "title", "from outside", token);
                Assert.Equal(("from outside", "Renamed the session to \"from outside\"."), (renamed.Status.Title, renamed.Result.Text));
                await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Notice && b.Body.ToString() == "Renamed the session to \"from outside\"."), "the notice");

                var undone = await control.CommandAsync(id, "undo", string.Empty, token);
                Assert.Equal("hello", undone.Result.Undone!.Prompt);
                await Until(app, () => window.Input.Text == "hello" && window.Transcript.Blocks.All(b => b.Kind != BlockKind.Answer), "the transcript redrawn without the turn, and the prompt in the input box");

                var unknown = await Assert.ThrowsAsync<SessionException>(() => control.CommandAsync(id, "nosuch", string.Empty, token));
                Assert.Equal("Unknown command nosuch.", unknown.Message);
            },
            control: true);
    }

    [Fact]
    public void A_console_command_is_refused_while_a_turn_runs_except_the_title()
    {
        using var h = new SessionHarness();
        var gate = new GateTool();
        h.Tools.Add(gate);
        h.Provider.ToolCall("gate", "{}").Text("done");
        Drive(
            h,
            async (app, window) =>
            {
                var control = new SessionControl(h.Paths, h.Store);
                string id = h.Store.ListRecordedLive(null).Single().Id;
                var token = TestContext.Current.CancellationToken;
                await control.SendAsync(id, "use the gate", token);
                await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

                var refused = await Assert.ThrowsAsync<SessionException>(() => control.CommandAsync(id, "undo", string.Empty, token));
                Assert.Equal(ConsoleCommands.RunInProgress, refused.Message);
                Assert.Equal("During", (await control.CommandAsync(id, "title", "During", token)).Status.Title);
                gate.Release.SetResult();
                await Until(app, () => window.State == "Ready", "the turn to end");
            },
            control: true);
    }

    [Fact]
    public void A_console_command_is_refused_while_a_dialog_is_open_in_the_window()
    {
        using var h = new SessionHarness();
        h.Provider.ToolCall("ask", "{}").Text("never");
        Drive(
            h,
            async (app, window) =>
            {
                var control = new SessionControl(h.Paths, h.Store);
                string id = h.Store.ListRecordedLive(null).Single().Id;
                var token = TestContext.Current.CancellationToken;
                await control.SendAndWaitAsync(id, "go", null, token);
                await PollAsync(() => app.TopRunnableView is Dialog, "the permission dialog to show");

                var refused = await Assert.ThrowsAsync<SessionException>(() => control.CommandAsync(id, "title", "x", token).WaitAsync(TimeSpan.FromSeconds(10), token));
                Assert.Contains("A dialog is open in the window", refused.Message);
                await control.CancelAsync(id, token);
                await PollAsync(() => app.TopRunnableView is not Dialog, "the dialog to close");
            },
            control: true,
            setup: (app, pending) =>
            {
                var prompt = pending.WrapPermission(new DialogPermissionPrompt(app));
                h.Tools.Add(new AskTool(ct => prompt.AskAsync(new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool"), ct).ContinueWith(t => t.Result.ToString(), TaskScheduler.Default)));
            });
    }

    [Fact]
    public void Kc_answer_closes_the_permission_dialog_and_the_turn_goes_on()
    {
        using var h = new SessionHarness();
        h.Provider.ToolCall("ask", "{}").Text("all done");
        Drive(
            h,
            async (app, window) =>
            {
                var control = new SessionControl(h.Paths, h.Store);
                string id = h.Store.ListRecordedLive(null).Single().Id;
                var token = TestContext.Current.CancellationToken;
                var outcome = await control.SendAndWaitAsync(id, "go", null, token);
                Assert.Equal(ExitCode.InputPending, outcome.ExitCode);

                // The dialog is on screen, running its own loop: it is looked at without going through the UI loop.
                await PollAsync(() => app.TopRunnableView is Dialog, "the permission dialog to show");
                Assert.Equal(PendingInput.WaitingForPermission, (await control.StatusAsync(id, token)).State);
                await control.AnswerAsync(id, outcome.Pending.Single().Id, PendingAnswers.Permission("allow"), token);
                await PollAsync(() => app.TopRunnableView is not Dialog, "the dialog to close");
                var done = await control.WaitAsync(id, null, token);
                Assert.Equal(("all done", 0), (done.Answer, done.ExitCode));
                Assert.Equal("AllowOnce", h.Provider.Requests[1].Messages.SelectMany(m => m.ToolCalls).Single().Output);
            },
            control: true,
            setup: (app, pending) =>
            {
                var prompt = pending.WrapPermission(new DialogPermissionPrompt(app));
                h.Tools.Add(new AskTool(ct => prompt.AskAsync(new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool"), ct).ContinueWith(t => t.Result.ToString(), TaskScheduler.Default)));
            });
    }

    [Fact]
    public void Kc_cancel_and_kc_send_work_while_a_permission_dialog_is_open()
    {
        using var h = new SessionHarness();
        h.Provider.ToolCall("ask", "{}").Text("never");
        Drive(
            h,
            async (app, window) =>
            {
                var control = new SessionControl(h.Paths, h.Store);
                string id = h.Store.ListRecordedLive(null).Single().Id;
                var token = TestContext.Current.CancellationToken;
                await control.SendAndWaitAsync(id, "go", null, token);
                await PollAsync(() => app.TopRunnableView is Dialog, "the permission dialog to show");

                Assert.Equal(ControlTarget.Queued, await control.SendAsync(id, "one more thing", token).WaitAsync(TimeSpan.FromSeconds(10), token));
                Assert.Equal(ControlTarget.Cancelled, await control.CancelAsync(id, token).WaitAsync(TimeSpan.FromSeconds(10), token));
                await PollAsync(() => app.TopRunnableView is not Dialog, "the dialog to close");
                var done = await control.WaitAsync(id, null, token);
                Assert.Equal(ExitCode.Cancelled, done.ExitCode);
            },
            control: true,
            setup: (app, pending) =>
            {
                var prompt = pending.WrapPermission(new DialogPermissionPrompt(app));
                h.Tools.Add(new AskTool(ct => prompt.AskAsync(new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool"), ct).ContinueWith(t => t.Result.ToString(), TaskScheduler.Default)));
            });
    }

    [Fact]
    public void An_event_emitted_while_a_dialog_is_open_does_not_hold_up_whoever_emits_it()
    {
        using var h = new SessionHarness();
        h.Provider.ToolCall("ask", "{}").Text("all done");
        Drive(
            h,
            async (app, window) =>
            {
                var control = new SessionControl(h.Paths, h.Store);
                string id = h.Store.ListRecordedLive(null).Single().Id;
                var token = TestContext.Current.CancellationToken;
                var outcome = await control.SendAndWaitAsync(id, "go", null, token);
                await PollAsync(() => app.TopRunnableView is Dialog, "the permission dialog to show");

                // Queueing changes the status, so each of these emits a state event on the pipe's thread while the dialog holds the UI thread.
                Assert.Equal(ControlTarget.Queued, await control.SendAsync(id, "first", token).WaitAsync(TimeSpan.FromSeconds(10), token));
                Assert.Equal(ControlTarget.Queued, await control.SendAsync(id, "second", token).WaitAsync(TimeSpan.FromSeconds(10), token));
                Assert.Equal(2, (await control.StatusAsync(id, token)).Queued);

                await control.AnswerAsync(id, outcome.Pending.Single().Id, PendingAnswers.Permission("allow"), token);
                await PollAsync(() => app.TopRunnableView is not Dialog, "the dialog to close");
            },
            control: true,
            setup: (app, pending) =>
            {
                var prompt = pending.WrapPermission(new DialogPermissionPrompt(app));
                h.Tools.Add(new AskTool(ct => prompt.AskAsync(new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool"), ct).ContinueWith(t => t.Result.ToString(), TaskScheduler.Default)));
            });
    }

    [Fact]
    public async Task Resume_of_a_session_open_in_another_kc_is_refused_and_the_current_session_stays()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a");
        using var other = h.NewSession();
        await other.RunAsync("theirs", CancellationToken.None);
        Drive(h, async (app, window) =>
        {
            await Type(app, "/resume " + other.Id);
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().Contains("is open in another kc")), "the refusal");
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Kind == BlockKind.User && b.Body.ToString() == "theirs");
        });
    }

    [Fact]
    public void A_resume_with_an_unknown_id_from_a_fresh_session_keeps_that_session_and_later_commands_work()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            await Type(app, "/resume nosuchid");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().Contains("nosuchid")), "the notice");
            await Type(app, "/undo");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString() == "Nothing to undo."), "/undo to answer on the session that stayed open");
        });
    }

    [Fact]
    public void Resume_without_an_id_says_so_when_the_folder_has_no_other_session()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            await Type(app, "/resume");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("No other session in")), "the notice");
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Kind == BlockKind.User);
        });
    }

    [Fact]
    public async Task Resume_with_an_id_opens_that_session()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a").Text("b");
        string firstId = string.Empty;
        foreach (var prompt in new[] { "first", "second" })
        {
            using var earlier = h.NewSession();
            if (prompt == "first")
            {
                firstId = earlier.Id;
            }

            await earlier.RunAsync(prompt, CancellationToken.None);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Drive(h, async (app, window) =>
        {
            await Type(app, "/resume " + firstId);
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.User && b.Body.ToString() == "first"), "the named session");
        });
    }

    [Fact]
    public void Undo_asks_first_naming_the_prompt_and_the_messages_then_returns_the_prompt_to_the_input_box()
    {
        using var h = new SessionHarness();
        h.Provider.Text("first answer").Text("second answer");
        Drive(h, async (app, window) =>
        {
            await Type(app, "first prompt");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Count(b => b.Kind == BlockKind.Answer) == 1, "the first answer");
            await Type(app, "second prompt");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Count(b => b.Kind == BlockKind.Answer) == 2, "the second answer");

            int Answers() => window.Transcript.Blocks.Count(b => b.Kind == BlockKind.Answer);
            void Retype(string text)
            {
                window.Input.Text = text;
                Press(app, Key.Enter);
            }
            Step[] steps =
            [
                On(() => app.TopRunnableView is not Dialog, () => Press(app, Typed("/undo"))),

                // Declined: nothing is taken back.
                On(() => DialogTitled(app, "Undo"), () =>
                {
                    Expect(DialogShows(app, "second prompt") && DialogShows(app, "removing 2 messages"), "the prompt and the count in the confirmation");
                    Press(app, Key.Esc);
                }),
                On(() => app.TopRunnableView is not Dialog, () =>
                {
                    Expect(Answers() == 2, "nothing undone");
                    Press(app, Typed("/undo"));
                }),

                // The confirmation's focus starts on Cancel, so the answer is moved to Undo first.
                On(() => DialogTitled(app, "Undo"), () => Press(app, Key.CursorLeft, Key.Enter)),
                On(() => app.TopRunnableView is not Dialog && window.Input.Text == "second prompt", () =>
                {
                    Expect(Answers() == 1, "one answer left");
                    Expect(!window.Transcript.Blocks.Any(b => b.Kind == BlockKind.User && b.Body.ToString() == "second prompt"), "the prompt gone from the transcript");
                    Expect(window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("Undid the last turn") && b.Body.ToString().Contains("not reverted")), "the notice");
                    Retype("/undo");
                }),
                On(() => DialogTitled(app, "Undo"), () =>
                {
                    Expect(DialogShows(app, "first prompt"), "the first prompt in the confirmation");
                    Press(app, Key.CursorLeft, Key.Enter);
                }),
                On(() => app.TopRunnableView is not Dialog && window.Input.Text == "first prompt", () => Retype("/undo")),
                On(() => window.Transcript.Blocks.Any(b => b.Body.ToString() == "Nothing to undo."), () => Expect(app.TopRunnableView is not Dialog, "no confirmation with nothing to undo")),
            ];
            await RunSteps(app, steps);
        });
    }

    [Fact]
    public void Slash_commands_in_the_window_give_command_events_on_the_stream_with_lastSeq()
    {
        using var h = new SessionHarness();
        h.Provider.Text("first answer");
        Drive(
            h,
            async (app, window) =>
            {
                var control = new SessionControl(h.Paths, h.Store);
                string id = h.Store.ListRecordedLive(null).Single().Id;
                var token = TestContext.Current.CancellationToken;
                var heard = new System.Collections.Concurrent.ConcurrentQueue<string>();
                _ = Task.Run(
                    () => control.FollowAsync(
                        id,
                        new FollowOptions(),
                        line =>
                        {
                            heard.Enqueue(line);
                            return Task.CompletedTask;
                        },
                        token),
                    token);

                // A command over the pipe is heard once the follower is attached.
                for (int i = 0; i < 100 && !heard.Any(l => l.Contains("\"argument\":\"ping\"")); i++)
                {
                    await control.CommandAsync(id, "title", "ping", token);
                    await Task.Delay(50, token);
                }

                await Type(app, "first");
                await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Count(b => b.Kind == BlockKind.Answer) == 1, "the answer");
                await Type(app, "/title Slash title");
                await PollAsync(() => heard.Any(l => l.Contains("\"argument\":\"Slash title\"")), "the title command event");
                await RunSteps(
                    app,
                    On(() => app.TopRunnableView is not Dialog, () => Press(app, Typed("/undo"))),
                    On(() => DialogTitled(app, "Undo"), () => Press(app, Key.CursorLeft, Key.Enter)),
                    On(() => app.TopRunnableView is not Dialog && heard.Any(l => l.Contains("\"name\":\"undo\"")), () => { }));

                var commands = heard.Select(l => System.Text.Json.Nodes.JsonNode.Parse(l)!.AsObject()).Where(n => n["type"]!.GetValue<string>() == "command").ToList();
                var title = commands.Single(n => n["argument"]!.GetValue<string>() == "Slash title");
                var undo = commands.Single(n => n["name"]!.GetValue<string>() == "undo");
                Assert.Equal(2, title["lastSeq"]!.GetValue<int>());
                Assert.Equal(0, undo["lastSeq"]!.GetValue<int>());
            },
            control: true);
    }

    [Fact]
    public void Continue_carries_on_a_failed_turn_without_a_new_prompt_and_refuses_once_it_is_answered()
    {
        using var h = new SessionHarness();
        h.Provider.Fail(new ProviderException(ProviderErrorKind.Auth, "dropped")).Text("the answer");
        Drive(h, async (app, window) =>
        {
            await Type(app, "question");
            await Until(app, () => window.State == "Failed", "the failed turn");
            await Type(app, "/continue");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer && b.Body.ToString() == "the answer"), "the answer");
            Assert.Equal(["question"], window.Transcript.Blocks.Where(b => b.Kind == BlockKind.User).Select(b => b.Body.ToString()));

            await Type(app, "/continue");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("Nothing to continue")), "the refusal");
        });
    }

    [Fact]
    public void Review_runs_a_reviewer_and_shows_its_verdict_and_reason()
    {
        using var h = new SessionHarness();
        h.ToolBoxFactory = (_, session) => new ToolBox(session.IsReview ? [new ReviewAnswerTool(session)] : []);
        h.Provider.Text("built it").ToolCall("review_answer", """{"verdict":"complete","reason":"the tests pass"}""");
        Drive(h, async (app, window) =>
        {
            await Type(app, "build X");
            await Until(app, () => window.State == "Ready" && Answers(window) == 1, "the answer");

            await Type(app, "/review X works");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Title == "review  X works" && b.Status == "complete"), "the verdict");
            await Until(app, () => window.State == "Ready", "the review to end");
            var block = window.Transcript.Blocks.Single(b => b.Title == "review  X works");
            Assert.Equal("X works\n── result ──\nthe tests pass", block.Body.ToString());
            Assert.Equal(1, Answers(window));
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Kind is BlockKind.Notice && b.Body.ToString().Contains("Review"));
        });
    }

    [Fact]
    public void Goal_works_in_rounds_until_the_reviewer_says_it_holds_and_the_window_shows_it_and_then_drops_it()
    {
        using var h = new SessionHarness();
        h.ToolBoxFactory = (_, session) => new ToolBox(session.IsReview ? [new ReviewAnswerTool(session)] : [new EchoTool()]);
        h.Provider.ToolCall("echo", """{"text":"x"}""").Text("done").ToolCall("review_answer", """{"verdict":"incomplete","reason":"one fails"}""", "call-r1");
        h.Provider.Text("fixed").ToolCall("review_answer", """{"verdict":"complete","reason":"all pass"}""", "call-r2");
        Drive(h, async (app, window) =>
        {
            await Type(app, "/goal X works");
            await Until(app, () => window.Title.Contains("goal: X works"), "the goal in the title");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Body.ToString() == "goal complete"), "the goal to complete");

            Assert.Equal(["X works"], window.Transcript.Blocks.Where(b => b.Kind == BlockKind.User).Select(b => b.Body.ToString()));
            Assert.Equal(["incomplete", "complete"], window.Transcript.Blocks.Where(b => b.Title == "review  X works").Select(b => b.Status));
            Assert.Contains(window.Transcript.Blocks, b => b.Kind == BlockKind.Notice && b.Body.ToString() == "goal: X works");
            Assert.DoesNotContain("goal:", window.Title);
        });
    }

    [Fact]
    public void The_window_fires_a_wake_up_that_comes_due_while_it_is_idle()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        AgentSession? opened = null;
        h.ToolBoxFactory = (_, session) =>
        {
            opened = session;
            return new ToolBox(h.Tools);
        };
        h.Provider.Text("the build passed");
        Drive(h, async (app, window) =>
        {
            await OnUi(app, () => opened!.ScheduleWakeUp(TimeSpan.FromSeconds(30), "check the build", "the build to finish"));
            h.Time.Advance(TimeSpan.FromSeconds(30));
            await Until(app, () => window.State == "Ready" && Answers(window) == 1, "the scheduled turn to run");

            Assert.Contains("check the build", h.Provider.Requests.Single().Messages[^1].Text);
            Assert.Empty(opened!.Schedule);
        });
    }

    [Fact]
    public void Loop_counts_down_in_the_status_area_runs_a_marked_turn_and_alone_clears_the_schedule()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        h.Provider.Text("it is noon");
        Drive(h, async (app, window) =>
        {
            await Type(app, "/loop 1m say the time");
            await Until(app, () => window.State == "loop: say the time · 1:00", "the countdown");
            Assert.Contains("  next: ", window.Title);
            Assert.Contains(window.Transcript.Blocks, b => b.Body.ToString() == "Loop: \"say the time\" in 1m, then 1m after each turn it starts.");

            h.Time.Advance(TimeSpan.FromMinutes(1));
            await Until(app, () => Answers(window) == 1 && window.State == "loop: say the time · 1:00", "the loop's turn and the next countdown");
            Assert.Contains(window.Transcript.Blocks, b => b.Kind == BlockKind.User && b.Body.ToString() == "⏰ loop: say the time");

            await Type(app, "/loop");
            await Until(app, () => window.State == "Ready", "the plain idle look");
            Assert.Contains(window.Transcript.Blocks, b => b.Body.ToString() == "Removed from the schedule: loop every 1m: say the time.");
            Assert.DoesNotContain("next:", window.Title);
        });
    }

    [Fact]
    public void Goal_alone_says_there_is_none_and_is_refused_with_text_while_a_run_is_going()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        Drive(h, async (app, window) =>
        {
            await Type(app, "/goal");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString() == "no goal set"), "the answer");

            await Type(app, "go");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the run to start streaming");
            await Type(app, "/goal X works");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("A run is in progress")), "the refusal");
            Assert.Equal("/goal X works", await Read(app, () => window.Input.Text));
        });
    }

    [Fact]
    public void Review_waits_for_its_text_in_the_input_and_is_refused_while_a_run_is_going()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        Drive(h, async (app, window) =>
        {
            await Type(app, "/rev", enter: false);
            await OnUi(app, () => app.InjectKey(Key.Enter));
            await Until(app, () => window.Input.Text == "/review ", "/review to be filled in");
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Body.ToString().Contains("needs an argument"));
            await OnUi(app, () => window.Input.Text = string.Empty);

            await Type(app, "go");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the run to start streaming");
            await Type(app, "/review X works");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("A run is in progress")), "the refusal");
            Assert.Equal("/review X works", await Read(app, () => window.Input.Text));
        });
    }

    [Fact]
    public void Clear_and_undo_are_refused_while_a_run_is_going()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        Drive(h, async (app, window) =>
        {
            await Type(app, "go");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the run to start streaming");
            await Type(app, "/clear");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("A run is in progress")), "the first refusal");
            Assert.Equal("/clear", await Read(app, () => window.Input.Text));
            await OnUi(app, () => window.Input.Text = string.Empty);
            await Type(app, "/undo");
            await Until(app, () => window.Transcript.Blocks.Count(b => b.Body.ToString().StartsWith("A run is in progress")) == 2, "both refusals");
            Assert.Contains(window.Transcript.Blocks, b => b.Kind == BlockKind.User && b.Body.ToString() == "go");
        });
    }

    [Fact]
    public void Enter_on_the_completion_list_runs_the_highlighted_command_or_fills_in_one_that_needs_an_argument()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            await Type(app, "/se", enter: false);
            await OnUi(app, () => app.InjectKey(Key.Enter));
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("No sessions in")), "/sessions to run");
            await Until(app, () => window.Input.Text == string.Empty, "the input to be cleared");
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Body.ToString().StartsWith("Unknown command"));

            await Type(app, "/he", enter: false);
            await OnUi(app, () => app.InjectKey(Key.Enter));
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().Contains("/compact")), "/help to run");

            await Type(app, "/ti", enter: false);
            await OnUi(app, () => app.InjectKey(Key.Enter));
            await Until(app, () => window.Input.Text == "/title ", "/title to be filled in");
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Body.ToString().Contains("needs an argument"));
        });
    }

    [Fact]
    public void A_pasted_image_gets_a_marker_and_goes_with_the_next_message_and_into_the_store()
    {
        using var h = VisionHarness();
        h.Provider.Text("a cat");
        Drive(h, async (app, window) =>
        {
            window.ClipboardImages = new FakeClipboard(Png);
            await window.PasteImageAsync();
            await Until(app, () => window.Input.Text == "[image 1] ", "the marker");
            await Type(app, "what is this?", enter: false);
            await OnUi(app, () => app.InjectKey(Key.Enter));
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");
        });
        var message = h.Store.Messages(h.Store.ListSessions(h.Folder).Single().Id).First(m => m.Role == Role.User);
        Assert.Equal("[image 1] what is this?", message.Text);
        var image = Assert.Single(message.Parts.OfType<ImagePart>()).Image;
        Assert.Equal(Png, File.ReadAllBytes(image.Path));
        Assert.Contains(h.Provider.Requests[0].Messages, m => m.Parts.OfType<ImagePart>().Any());
        var exported = KitsuneCode.Core.Export.SessionExporter.Export(h.Store, message.SessionId)["messages"]!.AsArray()[0]!["parts"]!.AsArray();
        Assert.Equal("image", exported[1]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void The_children_line_shows_under_the_status_bar_only_while_the_session_has_children()
    {
        using var h = new SessionHarness();
        h.ChildLauncher = new NoLauncher();
        Drive(h, async (app, window) =>
        {
            await Task.Delay(2500, TestContext.Current.CancellationToken);
            Assert.Null(await Read(app, () => window.ChildrenLine));

            string parent = h.Store.ListRecordedLive(null).Single().Id;
            h.Store.CreateSession(new KitsuneCode.Core.Storage.SessionInfo { Id = "ses_0123456789abcdef", Folder = h.Folder, ParentId = parent, LastAgent = "build" });
            await Until(app, () => window.ChildrenLine is not null, "the children line");
            Assert.Equal("children: 1 ended", await Read(app, () => window.ChildrenLine));

            // The state, the agent name and the model text sit on the row above the children line, so nothing of them is overdrawn by it.
            await Until(app, () => window.StatusRows is var r && r.State == r.Agent && r.Agent == r.Info && r.Info == r.Children - 1, "the status items above the children line");
        });
    }

    [Fact]
    public void A_state_that_does_not_fit_beside_the_model_takes_a_row_of_its_own_above_it()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            await Until(app, () => window.StatusRows is var r && r.State == r.Info, "one status row");
            await OnUi(app, () => window.Width = 30);
            await Until(app, () => window.StatusRows is var r && r.State == r.Info - 1, "the state above the model");
            await OnUi(app, () => window.Width = Terminal.Gui.ViewBase.Dim.Fill());
            await Until(app, () => window.StatusRows is var r && r.State == r.Info, "one status row again");
        });
    }

    [Fact]
    public void A_label_with_the_hotkey_off_keeps_its_underscore_and_has_no_hotkey()
    {
        var plain = new Terminal.Gui.Views.Label { Text = "ses_01a20d9f build", HotKeySpecifier = NoHotKey.Specifier };
        var marked = new Terminal.Gui.Views.Label { Text = "ses_01a20d9f build" };
        Assert.Equal(Terminal.Gui.Input.Key.Empty, plain.HotKey);
        Assert.NotEqual(Terminal.Gui.Input.Key.Empty, marked.HotKey);
    }

    [Fact]
    public void The_children_line_lists_each_child_with_its_agent_and_state_and_nothing_without_children()
    {
        Assert.Null(ChatWindow.FormatChildren([]));
        Assert.Equal("children: ses_a build running · ses_b plan waiting", ChatWindow.FormatChildren([("ses_a", "build", "running"), ("ses_b", "plan", "waiting")]));
        Assert.Equal("children: 1 ended", ChatWindow.FormatChildren([("ses_0123456789abcdef", null, "ended")]));
        Assert.Equal("children: ses_a plan running · 2 ended",
            ChatWindow.FormatChildren([("ses_x", "build", "ended"), ("ses_a", "plan", "running"), ("ses_y", "plan", "ended")]));
        Assert.Equal("children: ses_01234567 ? idle", ChatWindow.FormatChildren([("ses_0123456789abcdef", null, "idle")]));
    }

    [Fact]
    public void Backspace_over_a_marker_removes_it_and_drops_the_image()
    {
        using var h = VisionHarness();
        h.Provider.Text("ok");
        Drive(h, async (app, window) =>
        {
            window.ClipboardImages = new FakeClipboard(Png);
            await window.PasteImageAsync();
            await Until(app, () => window.Input.Text == "[image 1] ", "the marker");
            await OnUi(app, () => app.InjectKey(Key.Backspace));
            await Until(app, () => window.Input.Text == string.Empty, "the marker to be removed");
            await Type(app, "just text");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");
        });
        var message = h.Store.Messages(h.Store.ListSessions(h.Folder).Single().Id).First(m => m.Role == Role.User);
        Assert.Empty(message.Parts.OfType<ImagePart>());
    }

    [Fact]
    public void A_message_from_outside_does_not_use_up_the_pasted_images_and_a_queued_one_takes_its_images_back()
    {
        using var h = VisionHarness();
        Drive(h, async (app, window) =>
        {
            window.ClipboardImages = new FakeClipboard(Png);
            await window.PasteImageAsync();
            await Until(app, () => window.Input.Text == "[image 1] ", "the marker");
            using var other = h.NewSession();
            await OnUi(app, () =>
            {
                Assert.Empty(window.CollectImages("[image 1]", other, fromInputBox: false));
                var queued = new AgentSession.QueuedMessage("see [image 3] and [image 3] [image 7] [image 9]", [.. window.CollectImages("[image 1]", other)]);
                Assert.Empty(window.CollectImages("[image 1]", other));
                var two = ToolImage.Save(Png, "image/png", other.LogDir, "second", 1);
                queued = queued with { Images = [.. queued.Images!, two] };

                // Old 3 is the first image, old 7 the second; 9 has none left and goes. The pasted list had been emptied by the send.
                Assert.Equal("see [image 1] and [image 1] [image 2] ", window.RestoreImages(queued));
                Assert.Equal(2, window.CollectImages("[image 1] [image 2]", other).Count);
            });
        });
    }

    [Fact]
    public void At_path_attaches_an_image_file_for_a_vision_model()
    {
        using var h = VisionHarness();
        h.Provider.Text("ok");
        File.WriteAllBytes(Path.Combine(h.Folder, "pic.png"), Png);
        Drive(h, async (app, window) =>
        {
            await Type(app, "look at @pic.png please");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");
        });
        var message = h.Store.Messages(h.Store.ListSessions(h.Folder).Single().Id).First(m => m.Role == Role.User);
        Assert.Equal("look at @pic.png please", message.Text);
        Assert.Equal(Png, File.ReadAllBytes(Assert.Single(message.Parts.OfType<ImagePart>()).Image.Path));
    }

    [Fact]
    public void Dropped_image_files_are_attached_with_a_marker_each()
    {
        using var h = VisionHarness();
        h.Provider.Text("ok");
        string plain = Path.Combine(h.Folder, "pic.png"), spaced = Path.Combine(h.Folder, "my pic.png");
        File.WriteAllBytes(plain, Png);
        File.WriteAllBytes(spaced, Png);
        Drive(h, async (app, window) =>
        {
            await OnUi(app, () => window.TerminalPaste($"{plain} \"{spaced}\""));
            await Until(app, () => window.Input.Text == "[image 1] [image 2] ", "the markers");
            await Type(app, "compare");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");
        });
        var message = h.Store.Messages(h.Store.ListSessions(h.Folder).Single().Id).First(m => m.Role == Role.User);
        Assert.Equal(2, message.Parts.OfType<ImagePart>().Count());
    }

    [Fact]
    public void A_paste_that_is_not_only_image_files_stays_text()
    {
        using var h = VisionHarness();
        string pic = Path.Combine(h.Folder, "pic.png");
        File.WriteAllBytes(pic, Png);
        File.WriteAllText(Path.Combine(h.Folder, "notes.txt"), "x");
        string mixed = $"{pic} {Path.Combine(h.Folder, "notes.txt")}", missing = Path.Combine(h.Folder, "gone.png");
        Drive(h, async (app, window) =>
        {
            await OnUi(app, () => window.TerminalPaste(mixed));
            await Until(app, () => window.Input.Text == mixed, "the mixed paste as text");
            await OnUi(app, () =>
            {
                window.Input.Text = string.Empty;
                window.TerminalPaste(missing);
            });
            await Until(app, () => window.Input.Text == missing, "the missing file as text");
            await OnUi(app, () =>
            {
                window.Input.Text = string.Empty;
                window.TerminalPaste("look at pic.png");
            });
            await Until(app, () => window.Input.Text == "look at pic.png", "the sentence as text");
        });
    }

    [Fact]
    public void A_model_without_vision_gets_a_dropped_image_as_its_path()
    {
        using var h = new SessionHarness();
        string pic = Path.Combine(h.Folder, "pic.png");
        File.WriteAllBytes(pic, Png);
        Drive(h, async (app, window) =>
        {
            await OnUi(app, () => window.TerminalPaste(pic));
            await Until(app, () => window.Input.Text == pic, "the path as text");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().Contains("can't see images")), "the notice");
        });
    }

    [Fact]
    public void A_model_without_vision_refuses_pasted_images_and_does_not_attach_at_path()
    {
        using var h = new SessionHarness();
        h.Provider.Text("ok");
        File.WriteAllBytes(Path.Combine(h.Folder, "pic.png"), Png);
        Drive(h, async (app, window) =>
        {
            window.ClipboardImages = new FakeClipboard(Png);
            await window.PasteImageAsync();
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().Contains("can't see images")), "the refusal");
            await Until(app, () => window.Input.Text == string.Empty, "an empty input");
            await Type(app, "look at @pic.png");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");
        });
        var message = h.Store.Messages(h.Store.ListSessions(h.Folder).Single().Id).First(m => m.Role == Role.User);
        Assert.Empty(message.Parts.OfType<ImagePart>());
    }

    [Fact]
    public void Model_with_a_name_says_whether_the_model_sees_images_and_where_that_came_from()
    {
        using var h = VisionHarness();
        Drive(h, async (app, window) =>
        {
            await Type(app, "/model llama/local");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString() == "Model: llama/local. Sees images: yes (server)."), "the model line");
        });
    }

    [Fact]
    public void Model_reads_the_provider_files_again_so_a_hand_edit_applies()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            SessionHarness.AddModel(h.Paths, "added", """{ "id": "added" }""");
            await Type(app, "/model llama/added");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("Model: llama/added.")), "the model line");
        });
    }

    [Fact]
    public void Switching_models_waits_for_the_servers_levels_before_it_asks_for_one()
    {
        var answer = new TaskCompletionSource();
        using var h = new SessionHarness(paths =>
        {
            SessionHarness.EditLlama(paths, text => text.Replace(", \"reasoningLevels\": [\"low\", \"medium\", \"high\"], \"reasoningEffort\": \"low\"", string.Empty));
            SessionHarness.AddModel(paths, "zzz", """{ "id": "zzz" }""");
        });
        h.Provider.LoadedLevels = ["low", "high"];
        h.Provider.LookupWait = answer.Task;
        Drive(h, async (app, window) =>
        {
            Step[] steps =
            [
                On(() => app.TopRunnableView is not Dialog, () => Press(app, Typed("/model"))),
                On(() => DialogTitled(app, "Model") && ((Dialog)app.TopRunnableView!).SubViews.OfType<ListView>().Any(), () => Press(app, Key.CursorDown, Key.Enter)),

                // The model is switched and the server has not answered: the list of levels is not asked for yet.
                On(() => DialogTitled(app, "Model") && !((Dialog)app.TopRunnableView!).SubViews.OfType<ListView>().Any(), () => answer.SetResult()),
                On(() => DialogTitled(app, "Reasoning effort"), () => Press(app, Key.Esc)),
                On(() => app.TopRunnableView is not Dialog, () => { }),
            ];
            await RunSteps(app, steps);
        });
    }

    [Fact]
    public async Task The_session_list_stays_up_after_a_delete_with_the_selection_kept_and_after_a_declined_one()
    {
        using var h = await HarnessWithSessions();
        Drive(h, async (app, window) =>
        {
            Step[] steps =
            [
                On(() => app.TopRunnableView is not Dialog, () => Press(app, Typed("/sessions"))),
                On(() => DialogTitled(app, "Sessions in"), () =>
                {
                    Expect(ListOf(app).Source!.Count == 3, "three rows");
                    Press(app, Key.CursorDown, new Key('d'));
                }),

                // Declined: the list comes back with the same row selected.
                On(() => DialogTitled(app, "Delete session"), () => Press(app, Key.Esc)),
                On(() => DialogTitled(app, "Sessions in"), () =>
                {
                    Expect(ListOf(app).SelectedItem == 1 && ListOf(app).Source!.Count == 3, "row 1 of 3 kept");
                    Press(app, new Key('d'));
                }),

                // Confirmed: the session is gone and the list comes back with one row fewer and the selection kept.
                // The confirmation's focus starts on Cancel, so the answer is moved to Delete first.
                On(() => DialogTitled(app, "Delete session"), () => Press(app, Key.CursorLeft, Key.Enter)),
                On(() => DialogTitled(app, "Sessions in") && ListOf(app).Source!.Count == 2, () =>
                {
                    Expect(ListOf(app).SelectedItem == 1, "row 1 kept after the delete");
                    Expect(!h.Store.ListSessions(h.Folder).Any(s => s.DisplayTitle == "beta") && h.Store.ListSessions(h.Folder).Count == 2, "beta deleted, two left");
                    Press(app, Key.Esc);
                }),
                On(() => app.TopRunnableView is not Dialog, () => Expect(window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("Deleted session")), "the notice")),
            ];
            await RunSteps(app, steps);
        });
    }

    [Fact]
    public async Task Choosing_to_delete_the_open_session_says_so_and_keeps_the_list_and_enter_opens_a_session_and_closes_it()
    {
        using var h = await HarnessWithSessions();
        h.Provider.Text("ok");
        Drive(h, async (app, window) =>
        {
            await Type(app, "hello");
            await Until(app, () => window.State == "Ready" && window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the answer");
            Step[] steps =
            [
                On(() => app.TopRunnableView is not Dialog, () => Press(app, Typed("/sessions"))),

                // The open session is the newest, so it is the first row.
                On(() => DialogTitled(app, "Sessions in"), () => Press(app, new Key('d'))),
                On(() => DialogTitled(app, "Sessions in") && window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("This session is open")),
                    () =>
                    {
                        Expect(h.Store.ListSessions(h.Folder).Count == 4, "nothing deleted");
                        Press(app, Key.CursorDown, Key.Enter);
                    }),
                On(() => app.TopRunnableView is not Dialog, () => { }),
            ];
            await RunSteps(app, steps);
        });
    }

    [Fact]
    public void Esc_twice_cancels_a_run()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        Drive(h, async (app, window) =>
        {
            await Type(app, "slow one");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the run to start streaming");
            await OnUi(app, () => app.InjectKey(Key.Esc));
            await Until(app, () => window.State == "Press Esc again to cancel", "the first Esc warning");
            await OnUi(app, () => app.InjectKey(Key.Esc));
            await Until(app, () => window.State == "Cancelled", "the run to be cancelled");
            Assert.Contains(window.Transcript.Blocks, b => b.Body.ToString() == "⨯ Cancelled");
        });
    }

    [Fact]
    public void Shift_enter_and_paste_edit_the_input_and_slash_commands_never_reach_the_model()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            await Type(app, "ab", enter: false);
            await OnUi(app, () =>
            {
                app.InjectKey(Key.Enter.WithShift);
                app.RaisePasteEvent("x\r\ny");
            });
            await Until(app, () => window.Input.Text.Replace("\r", string.Empty) == "ab\nx\ny", "the input to hold three lines");

            await OnUi(app, () => window.Input.Text = string.Empty);
            await Type(app, "/nonsense");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("Unknown command /nonsense")), "the unknown-command notice");
            await Type(app, "/help");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().Contains("/compact")), "the help text");
            Assert.Empty(h.Provider.Requests);
        });
    }

    [Fact]
    public void A_skill_command_sends_the_skill_then_the_text()
    {
        using var skills = new TempDir();
        skills.File("skills/fox-facts/SKILL.md", "---\nname: fox-facts\ndescription: Fox answers\n---\nUse fox facts.");
        string folder = skills.Combine("skills").Replace('\\', '/');
        using var h = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "build.json"),
            "{ \"name\": \"build\", \"systemPrompt\": \"p\", \"skills\": [\"" + folder + "\"] }"));
        h.Provider.Text("ok");
        Drive(h, async (app, window) =>
        {
            await Type(app, "/fox", enter: false);
            await OnUi(app, () => app.InjectKey(Key.Tab));
            await Until(app, () => window.Input.Text == "/fox-facts ", "the skill to complete");
            await Type(app, "are they canids?");
            await Until(app, () => h.Provider.Requests.Count == 1 && window.State == "Ready", "the run");
            Assert.Equal("Use fox facts.\n\nare they canids?", h.Provider.Requests[0].Messages[0].Text);
        });
    }

    [Fact]
    public void Cd_changes_the_folder_shown_in_the_title()
    {
        string processFolder = AppContext.BaseDirectory;
        using var h = new SessionHarness();
        string repo = Path.Combine(h.Dir, "repo");
        Directory.CreateDirectory(repo);
        try
        {
            Drive(h, async (app, window) =>
            {
                await Type(app, "/cd");
                await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString() == $"Working folder: {h.Folder}"), "the current folder");
                await Type(app, "/cd ../repo");
                await Until(app, () => window.Title.Contains(repo), "the title to show the new folder");
                Assert.Contains(window.Transcript.Blocks, b => b.Body.ToString().StartsWith($"Working folder: {repo} (was {h.Folder})"));
            });
        }
        finally
        {
            Directory.SetCurrentDirectory(processFolder);
        }
    }

    [Fact]
    public void Typing_a_slash_shows_matching_commands_and_tab_completes()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            await Type(app, "/co", enter: false);
            await OnUi(app, () => app.InjectKey(Key.Tab));
            await Until(app, () => window.Input.Text is "/continue " or "/compact " or "/collapse " or "/copy ", "tab completion");
        });
    }

    [Fact]
    public void The_bar_names_the_loaded_model_of_a_single_provider_and_shows_it_offline_in_red()
    {
        using var h = new SessionHarness(paths => SessionHarness.EditLlama(paths, _ => """{ "connection": { "type": "single", "baseUrl": "http://127.0.0.1:1/v1" } }"""));
        h.Provider.ListedModel = "qwen3.8";
        Drive(h, async (app, window) =>
        {
            await Until(app, () => window.ShownModel == (" · llama/qwen3.8", false), "the loaded model in the bar");

            h.Provider.LookupFails = true;
            await Type(app, "anyone there?");
            await Until(app, () => window.ShownModel == (" · llama/(offline)", true), "the offline model in red");
        });
    }

    [Fact]
    public void The_bar_shows_the_balance_after_the_output_count_on_a_deepseek_model_and_red_when_not_enough_for_calls()
    {
        using var h = DeepSeekHarness();
        h.Provider.Text("ok");
        var account = new FakeAccount(read => read == 1 ? Rich : new AccountBalance(false, [new BalanceAmount("USD", "0.00"), new BalanceAmount("CNY", "0.00")]));
        Drive(
            h,
            async (app, window) =>
            {
                await Until(app, () => window.ShownBalance == (" · balance $8.42 ", false), "the balance in the bar");
                await Type(app, "hello");
                await Until(app, () => window.ShownBalance == (" · balance $0.00, ¥0.00 ", true), "the balance in red after the turn");
            },
            accounts: (_, _) => account);
    }

    [Fact]
    public void A_balance_that_cannot_be_read_shows_as_unknown_in_the_normal_colour()
    {
        using var h = DeepSeekHarness();
        Drive(
            h,
            async (app, window) =>
                await Until(app, () => window.ShownBalance == (" · balance ? ", false), "an unknown balance"),
            accounts: (_, _) => new FakeAccount(_ => throw new AccountException("deepseek: the balance request failed with HTTP 401")));
    }

    [Fact]
    public void A_provider_without_an_account_reader_shows_no_balance()
    {
        using var h = new SessionHarness();
        int asked = 0;
        Drive(
            h,
            async (app, window) =>
            {
                await Until(app, () => window.Input.Text is not null, "the window");
                await OnUi(app, () => Assert.Equal((" ", false), window.ShownBalance));
                Assert.Equal(1, asked);
            },
            accounts: (_, _) =>
            {
                asked++;
                return null;
            });
    }

    [Fact]
    public void The_balance_is_read_at_start_after_each_turn_and_on_a_model_switch_and_not_again_otherwise()
    {
        using var h = DeepSeekHarness();
        h.Provider.Text("one").Text("two");
        var account = new FakeAccount(_ => Rich);
        Drive(
            h,
            async (app, window) =>
            {
                await Until(app, () => account.Reads == 1, "the read at start");
                await Type(app, "hello");
                await Until(app, () => account.Reads == 2, "the read after the first turn");
                await Type(app, "/model deepseek/pro");
                await Until(app, () => account.Reads == 3, "the read after the switch");
                await Type(app, "again");
                await Until(app, () => account.Reads == 4, "the read after the second turn");
                await Type(app, "/model llama/local");
                await Until(app, () => window.ShownBalance == (" ", false), "no balance on an openai model");
                await Task.Delay(300, TestContext.Current.CancellationToken);
                Assert.Equal(4, account.Reads);
                Assert.Equal(2, h.Provider.Requests.Count);
            },
            accounts: (_, provider) => provider.Type == KitsuneCode.Core.Config.ProviderType.DeepSeek ? account : null);
    }

    [Fact]
    public void A_new_session_on_the_same_deepseek_model_reads_the_balance_again()
    {
        using var h = DeepSeekHarness();
        var account = new FakeAccount(read => read == 1 ? Rich : new AccountBalance(true, [new BalanceAmount("USD", "7.00")]));
        Drive(
            h,
            async (app, window) =>
            {
                await Until(app, () => window.ShownBalance == (" · balance $8.42 ", false), "the balance at start");
                await Type(app, "/new");
                await Until(app, () => window.ShownBalance == (" · balance $7.00 ", false), "the balance read again for the new session");
                Assert.Equal(2, account.Reads);
            },
            accounts: (_, provider) => provider.Type == KitsuneCode.Core.Config.ProviderType.DeepSeek ? account : null);
    }

    // ---- Tab switches agents, and the agent's colour
    [Fact]
    public void Tab_and_Shift_Tab_cycle_the_agents_in_picker_order_keep_the_input_focused_and_recolour_the_window()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            Assert.Equal("build", window.AgentName);
            await OnUi(app, () => Assert.Equal(((byte)95, (byte)175, (byte)255), window.AppliedColor)); // build: sky blue

            await Key_(app, Key.Tab);
            Assert.Equal("coordinator", window.AgentName);
            await OnUi(app, () =>
            {
                Assert.Equal(((byte)199, (byte)146, (byte)234), window.AppliedColor);
                Assert.Equal(new Terminal.Gui.Drawing.Color(199, 146, 234), window.Border!.View!.GetAttributeForRole(Terminal.Gui.Drawing.VisualRole.Normal).Foreground);
                Assert.True(window.Input.HasFocus, "the input keeps the focus");
            });
            await Key_(app, Key.Tab);
            Assert.Equal("plan", window.AgentName);
            await OnUi(app, () => Assert.Equal(((byte)255, (byte)175, (byte)95), window.AppliedColor));
            await Key_(app, Key.Tab);
            Assert.Equal("build", window.AgentName); // wraps round
            await Key_(app, Key.Tab.WithShift);
            Assert.Equal("plan", window.AgentName);
            await Key_(app, Key.Tab.WithShift);
            Assert.Equal("coordinator", window.AgentName);
        });
    }

    [Fact]
    public void An_agent_without_a_colour_gets_the_plain_look_again()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "aaa.json"), """{ "name": "aaa", "systemPrompt": "p" }"""));
        Drive(h, async (app, window) =>
        {
            await Key_(app, Key.Tab.WithShift); // build is after aaa in the order: the previous one is aaa
            Assert.Equal("aaa", window.AgentName);
            await OnUi(app, () => Assert.Null(window.AppliedColor));
            await Key_(app, Key.Tab);
            Assert.Equal("build", window.AgentName);
            await OnUi(app, () => Assert.NotNull(window.AppliedColor));
        });
    }

    [Fact]
    public void Tab_onto_an_agent_whose_prompt_file_cannot_be_read_is_a_notice_and_the_session_stays_as_it_was()
    {
        OnlyOn.Windows();
        using var h = new SessionHarness(paths =>
        {
            string prompt = Path.Combine(paths.Root, "locked.md");
            File.WriteAllText(prompt, "secret prompt");
            if (OperatingSystem.IsWindows())
            {
                DenyRead(prompt);
            }

            File.WriteAllText(Path.Combine(paths.AgentsDir, "aaa.json"), $$"""{ "name": "aaa", "systemPromptFile": "{{prompt.Replace(Path.DirectorySeparatorChar, '/')}}" }""");
        });
        Drive(h, async (app, window) =>
        {
            await Key_(app, Key.Tab.WithShift);

            Assert.Equal("build", window.AgentName);
            await OnUi(app, () => Assert.Contains(window.Transcript.Blocks, b => b.Kind == BlockKind.Error && b.Body.ToString().Contains("Can't switch to agent aaa")));
        });
    }

    [Fact]
    public void Tab_while_a_turn_runs_says_so_and_changes_nothing()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        Drive(h, async (app, window) =>
        {
            await Type(app, "go");
            await Until(app, () => window.State == "Working…", "the run to start");

            await Key_(app, Key.Tab);

            Assert.Equal("build", window.AgentName);
            await OnUi(app, () => Assert.Contains(window.Transcript.Blocks, b => b.Kind == BlockKind.Notice && b.Body.ToString().Contains("A run is in progress")));
            await Key_(app, Key.Esc);
            await Key_(app, Key.Esc);
            await Until(app, () => window.State is "Cancelled" or "Ready", "the run to be cancelled");
        });
    }

    [Fact]
    public void Ctrl_T_moves_into_the_transcript_and_Esc_or_Ctrl_T_comes_back()
    {
        using var h = new SessionHarness();
        Drive(h, async (app, window) =>
        {
            await OnUi(app, () => Assert.True(window.Input.HasFocus));
            await Key_(app, Key.T.WithCtrl);
            await OnUi(app, () => Assert.True(window.Transcript.HasFocus));
            await Key_(app, Key.Esc);
            await OnUi(app, () => Assert.True(window.Input.HasFocus));
            await Key_(app, Key.T.WithCtrl);
            await Key_(app, Key.T.WithCtrl);
            await OnUi(app, () => Assert.True(window.Input.HasFocus));
        });
    }

    [Fact]
    public void Up_and_down_step_through_history_at_the_line_boundaries_and_the_draft_comes_back()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a").Text("b");
        Drive(h, async (app, window) =>
        {
            await Type(app, "first");
            await Until(app, () => Answers(window) == 1, "the first answer");
            await Type(app, "second");
            await Until(app, () => Answers(window) == 2, "the second answer");
            await Type(app, "/help");
            await Type(app, "draft", enter: false);

            await Key_(app, Key.CursorUp);
            await Until(app, () => window.Input.Text == "/help", "the newest entry, a command");
            await Key_(app, Key.CursorUp);
            await Until(app, () => window.Input.Text == "second", "the message before it");
            await Key_(app, Key.CursorUp);
            await Until(app, () => window.Input.Text == "first", "the oldest");
            await Key_(app, Key.CursorUp);
            await Task.Delay(100);
            Assert.Equal("first", await Read(app, () => window.Input.Text));
            await Key_(app, Key.CursorDown);
            await Until(app, () => window.Input.Text == "second", "down to the newer one");
            await Key_(app, Key.CursorDown);
            await Key_(app, Key.CursorDown);
            await Until(app, () => window.Input.Text == "draft", "the draft back");
        });
    }

    [Fact]
    public async Task History_comes_from_the_stored_messages_of_the_folder()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a");
        using (var earlier = h.NewSession())
        {
            await earlier.RunAsync("from an earlier session", CancellationToken.None);
        }

        Drive(h, async (app, window) =>
        {
            await Key_(app, Key.CursorUp);
            await Until(app, () => window.Input.Text == "from an earlier session", "the stored prompt");
        });
    }

    [Fact]
    public void Multi_line_input_moves_between_lines_before_it_steps_through_history()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a");
        Drive(h, async (app, window) =>
        {
            await Type(app, "old one");
            await Until(app, () => Answers(window) == 1, "the answer");
            await Type(app, "top", enter: false);
            await OnUi(app, () => app.InjectKey(Key.Enter.WithShift));
            await Type(app, "bottom", enter: false);
            await Key_(app, Key.CursorUp);
            await Task.Delay(100);
            Assert.Equal("top\nbottom", (await Read(app, () => window.Input.Text)).Replace("\r", string.Empty));
            await Key_(app, Key.CursorUp);
            await Until(app, () => window.Input.Text == "old one", "history from the first line");
        });
    }

    [Fact]
    public void A_command_refused_during_a_run_keeps_its_text()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        Drive(h, async (app, window) =>
        {
            await Type(app, "slow one");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the run to start streaming");
            await Type(app, "/new");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().StartsWith("A run is in progress")), "the refusal");
            Assert.Equal("/new", await Read(app, () => window.Input.Text));
            await OnUi(app, () => window.Input.Text = string.Empty);
            await Key_(app, Key.Esc);
            await Key_(app, Key.Esc);
            await Until(app, () => window.State == "Cancelled", "the run to be cancelled");
        });
    }

    [Fact]
    public void A_message_sent_during_a_run_is_queued_and_joins_at_the_next_step()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new SlowTool());
        h.Provider.ToolCall("slow", "{}").Text("done");
        Drive(h, async (app, window) =>
        {
            await Type(app, "go");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Tool), "the tool call");
            await Type(app, "also this");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.User && b.Status == "queued" && b.Body.ToString() == "also this"), "the queued mark");
            Assert.Equal(string.Empty, await Read(app, () => window.Input.Text));
            SlowTool.Release.Set();
            await Until(app, () => Answers(window) == 1 && window.State == "Ready", "the run to finish");
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Status == "queued");
            Assert.Equal(["go", "also this"], h.Provider.Requests[1].Messages.Where(m => m.Role == Core.Conversation.Role.User).Select(m => m.Text));
        });
    }

    [Fact]
    public void Up_in_an_empty_box_pulls_a_queued_message_back_and_cancelling_returns_the_rest()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        Drive(h, async (app, window) =>
        {
            await Type(app, "slow one");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the run to start streaming");
            await Type(app, "later");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Status == "queued"), "the queued mark");
            await Key_(app, Key.CursorUp);
            await Until(app, () => window.Input.Text == "later", "the queued message back in the box");
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Status == "queued");

            await Key_(app, Key.Enter);
            await Type(app, "and this");
            await Until(app, () => window.Transcript.Blocks.Count(b => b.Status == "queued") == 2, "two queued messages");
            await Key_(app, Key.Esc);
            await Key_(app, Key.Esc);
            await Until(app, () => window.State == "Cancelled", "the run to be cancelled");
            Assert.Equal("later\n\nand this", (await Read(app, () => window.Input.Text)).Replace("\r", string.Empty));
            Assert.DoesNotContain(window.Transcript.Blocks, b => b.Status == "queued");
        });
    }

    [Fact]
    public void Tab_onto_an_agent_that_cannot_be_loaded_is_a_notice_and_the_session_stays_where_it_was()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "coordinator.json"),
            """{ "name": "coordinator", "systemPromptFile": "C:/no/such/prompt.md" }"""));
        Drive(h, async (app, window) =>
        {
            Assert.Equal("build", window.AgentName);

            await Key_(app, Key.Tab);

            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().Contains("Can't switch to agent coordinator")), "the notice");
            Assert.Equal("build", window.AgentName);
        });
    }

    [Fact]
    public void An_at_path_to_an_image_file_that_cannot_be_read_is_a_notice_not_a_crash()
    {
        OnlyOn.Windows();
        using var h = VisionHarness();
        File.WriteAllBytes(Path.Combine(h.Folder, "shot.png"), Png);
        Drive(h, async (app, window) =>
        {
            using var other = h.NewSession();
            using var held = new FileStream(Path.Combine(h.Folder, "shot.png"), FileMode.Open, FileAccess.Read, FileShare.None);
            await OnUi(app, () => Assert.Empty(window.CollectImages("look at @shot.png", other)));
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Body.ToString().Contains("Can't read shot.png")), "the notice");
        });
    }

    [Fact]
    public void Cancelling_returns_a_queued_message_with_its_images()
    {
        using var h = VisionHarness();
        h.Provider.Hang().Text("ok");
        Drive(h, async (app, window) =>
        {
            await Type(app, "slow one");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Kind == BlockKind.Answer), "the run to start streaming");
            window.ClipboardImages = new FakeClipboard(Png);
            await window.PasteImageAsync();
            await Until(app, () => window.Input.Text == "[image 1] ", "the marker");
            await Type(app, "and look");
            await Until(app, () => window.Transcript.Blocks.Any(b => b.Status == "queued"), "the queued mark");

            await Key_(app, Key.Esc);
            await Key_(app, Key.Esc);
            await Until(app, () => window.State == "Cancelled", "the run to be cancelled");
            Assert.Equal("[image 1] and look", (await Read(app, () => window.Input.Text)).Replace("\r", string.Empty));

            await Key_(app, Key.Enter);
            await Until(app, () => h.Provider.Requests.Count == 2 && window.State == "Ready", "the second run");
        });
        var sent = h.Provider.Requests[1].Messages.Last(m => m.Role == Role.User);
        Assert.Single(sent.Parts.OfType<ImagePart>());
    }

    [Fact]
    public void An_at_path_in_a_message_from_outside_does_not_attach_a_file_on_this_machine()
    {
        using var h = VisionHarness();
        File.WriteAllBytes(Path.Combine(h.Folder, "shot.png"), Png);
        Drive(h, async (app, window) =>
        {
            using var other = h.NewSession();
            await OnUi(app, () =>
            {
                Assert.Empty(window.CollectImages("look at @shot.png", other, fromInputBox: false));
                Assert.Single(window.CollectImages("look at @shot.png", other));
            });
        });
    }

    /// <summary>Runs the window and <paramref name="script"/> (off the UI thread) against it, then stops the app.</summary>
    private static void Drive(
        SessionHarness h,
        Func<IApplication, ChatWindow, Task> script,
        bool control = false,
        Action<IApplication, PendingInput>? setup = null,
        Func<string, KitsuneCode.Core.Config.ProviderConfig, IAccountReader?>? accounts = null)
    {
        string processFolder = AppContext.BaseDirectory;
        try
        {
            DriveIn(h, script, control, setup, accounts);
        }
        finally
        {
            Directory.SetCurrentDirectory(processFolder);
        }
    }

    private static void DriveIn(
        SessionHarness h,
        Func<IApplication, ChatWindow, Task> script,
        bool control,
        Action<IApplication, PendingInput>? setup,
        Func<string, KitsuneCode.Core.Config.ProviderConfig, IAccountReader?>? accounts)
    {
        OnlyOn.Terminal();
        using IApplication app = Application.Create();
        app.Init(null);
        var sink = new UiSink(app);
        h.Tools.Add(new EchoTool());
        var pending = new PendingInput();
        setup?.Invoke(app, pending);
        var events = new KitsuneCode.Core.Control.EventBroadcaster(sink);
        using var host = new SessionHost(h.Services(), events) { AccountReaderFor = accounts };
        host.OpenNew(h.Folder);
        using var window = new ChatWindow(app, host, sink);
        if (control)
        {
            host.EnableControl(session => window.ControlTargetFor(session, pending), events);
        }

        window.ShowSession();
        Exception? failure = null;
        app.AddTimeout(TimeSpan.FromMilliseconds(100), () =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await script(app, window);
                }
                catch (Exception e)
                {
                    failure = e;
                }
                finally
                {
                    // A failed script may leave a dialog open, which would keep the app running.
                    app.Invoke(() =>
                    {
                        if (app.TopRunnableView is Dialog dialog)
                        {
                            dialog.RequestStop();
                        }
                    });
                    app.Invoke(() => app.RequestStop());
                }
            });
            return false;
        });
        app.Run(window);
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException("UI script failed: " + failure);
        }
    }

    private static Task OnUi(IApplication app, Action action)
    {
        var done = new TaskCompletionSource();
        app.Invoke(() =>
        {
            try
            {
                action();
                done.SetResult();
            }
catch (Exception e)
{
    done.SetException(e);
}
});
        return done.Task;
    }

    private static async Task Type(IApplication app, string text, bool enter = true)
    {
        await OnUi(app, () =>
        {
            foreach (var c in text)
            {
                app.InjectKey(new Key(c));
            }

            if (enter)
            {
                app.InjectKey(Key.Enter);
            }
        });
    }

    private static async Task Until(IApplication app, Func<bool> condition, string what)
    {
        for (int i = 0; i < 200; i++)
        {
            bool met = false;
            await OnUi(app, () => met = condition());
            if (met)
            {
                return;
            }

            await Task.Delay(25);
        }
        throw new TimeoutException("waited for " + what);
    }

    private static async Task PollAsync(Func<bool> condition, string what)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        if (!condition())
        {
            throw new TimeoutException("waited for " + what);
        }
    }

    /// <summary>A harness whose llama.cpp server says the model takes images; the config sets nothing.</summary>
    private static SessionHarness VisionHarness()
    {
        var h = new SessionHarness();
        h.Provider.LoadedVision = true;
        return h;
    }

    private static Step On(Func<bool> when, Action then) => new(when, then);

    private static void Press(IApplication app, params Key[] keys) =>
        app.AddTimeout(TimeSpan.FromMilliseconds(1), () =>
        {
            foreach (var key in keys)
            {
                app.InjectKey(key);
            }
            return false;
        });

    private static Key[] Typed(string text) => [.. text.Select(c => new Key(c)), Key.Enter];

    /// <summary>Runs the steps in order on the UI thread; completes when the last has run, and throws when one fails or its condition does not come about.</summary>
    private static async Task RunSteps(IApplication app, params Step[] steps)
    {
        var done = new TaskCompletionSource();
        int next = 0, ticks = 0;
        app.Invoke(() => app.AddTimeout(TimeSpan.FromMilliseconds(50), () =>
        {
            try
            {
                if (++ticks > 400)
                {
                    throw new TimeoutException($"step {next + 1} never came about; on screen: {Describe(app)}");
                }

                if (next < steps.Length && steps[next].When())
                {
                    steps[next++].Then();
                }

                if (next < steps.Length)
                {
                    return true;
                }

                done.TrySetResult();
            }
            catch (Exception e)
            {
                done.TrySetException(e);

                // Invoke does not reach a dialog that opened inside a timeout, so the open dialogs are closed from here.
                app.AddTimeout(TimeSpan.FromMilliseconds(20), () =>
                {
                    if (app.TopRunnableView is not Dialog open)
                    {
                        return false;
                    }
                    open.RequestStop();
                    return true;
                });
            }
            return false;
        }));
        await done.Task;
    }

    private static string Describe(IApplication app) => app.TopRunnableView is Dialog dialog
        ? $"dialog \"{dialog.Title}\" with {dialog.SubViews.OfType<ListView>().FirstOrDefault()?.Source?.Count} rows, selected {dialog.SubViews.OfType<ListView>().FirstOrDefault()?.SelectedItem}, buttons {string.Join("/", dialog.SubViews.OfType<Button>().Select(b => b.Text))}"
        : app.TopRunnableView?.GetType().Name ?? "nothing";

    private static ListView ListOf(IApplication app) => ((Dialog)app.TopRunnableView!).SubViews.OfType<ListView>().Single();

    private static bool DialogTitled(IApplication app, string title) => app.TopRunnableView is Dialog dialog && dialog.Title.StartsWith(title);

    private static bool DialogShows(IApplication app, string text) =>
        app.TopRunnableView is Dialog dialog && (dialog.Text.Contains(text) || dialog.SubViews.Any(v => v.Text.Contains(text)));

    /// <summary>Three stored sessions in the harness's folder, the newest last created (listed first): alpha, beta, gamma.</summary>
    private static async Task<SessionHarness> HarnessWithSessions()
    {
        var h = new SessionHarness();
        foreach (var prompt in new[] { "alpha", "beta", "gamma" })
        {
            h.Provider.Text("ok");
            using var session = h.NewSession();
            await session.RunAsync(prompt, TestContext.Current.CancellationToken);
            await Task.Delay(1100, TestContext.Current.CancellationToken);
        }
        return h;
    }

    private static void Expect(bool condition, string what)
    {
        if (!condition)
        {
            throw new Xunit.Sdk.XunitException(what);
        }
    }

    private static Task Key_(IApplication app, Key key) => OnUi(app, () => app.InjectKey(key));

    /// <summary>A harness whose default model is on a <c>deepseek</c> provider, beside the openai <c>llama</c> one.</summary>
    private static SessionHarness DeepSeekHarness() => new(paths =>
    {
        SessionHarness.AddProviderFile(paths, "deepseek", """{ "connection": { "type": "deepseek", "apiKey": "{env:KC_T_DEEPSEEK_UNSET}" }, "models": { "flash": { "id": "deepseek-v4-flash", "contextWindow": 1048576 }, "pro": { "id": "deepseek-v4-pro", "contextWindow": 1048576 } } }""");
        File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace("\"model\": \"llama/local\"", "\"model\": \"deepseek/flash\""));
    });

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void DenyRead(string path)
    {
        var file = new FileInfo(path);
        var access = file.GetAccessControl();
        access.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!, System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Deny));
        file.SetAccessControl(access);
    }

    private static int Answers(ChatWindow window) => window.Transcript.Blocks.Count(b => b.Kind == BlockKind.Answer);

    private static async Task<T> Read<T>(IApplication app, Func<T> read)
    {
        T value = default!;
        await OnUi(app, () => value = read());
        return value;
    }

    private sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string Description => "Echoes its text.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult("echo: " + input.GetProperty("text").GetString()));
    }

    private sealed class FakeClipboard(byte[]? png) : IClipboardImageSource
    {
        public Task<byte[]?> ReadPngAsync(CancellationToken cancellationToken) => Task.FromResult(png);
    }

    private sealed class NoLauncher : KitsuneCode.Core.Sessions.IChildLauncher
    {
        public Task<string> StartAsync(KitsuneCode.Core.Sessions.ChildStart start, CancellationToken cancellationToken) => throw new NotSupportedException();

        public bool IsRunning(string sessionId) => false;
    }

    // ---- /model's level prompt and /sessions
    //
    // A command that opens a dialog runs it inside the call that delivered its keys, and a dialog opened there does not see keys injected
    // from another thread. These tests therefore run as steps on the UI thread: each waits for a condition on what is on screen, then
    // presses keys from a fresh loop timeout.
    private sealed record Step(Func<bool> When, Action Then);

    // ---- the account's balance
    private sealed class FakeAccount(Func<int, AccountBalance> answer) : IAccountReader
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public Task<AccountBalance> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(answer(Interlocked.Increment(ref _reads)));
    }

    private sealed class SlowTool : ITool
    {
        public static readonly ManualResetEventSlim Release = new(false);

        public string Name => "slow";
        public string Description => "Waits until released.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
        {
            Release.Wait(cancellationToken);
            return Task.FromResult(new ToolResult("ok"));
        }
    }
}
