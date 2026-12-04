using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

public class ResumeAndExportTests
{
    private static readonly string[] InfoFields = ["id", "seq", "role", "agent", "agentName", "model", "createdAt", "completedAt", "state", "synthetic", "finish", "error"];
    private static readonly string[] UsageFields = ["prompt", "cached", "output", "reasoning", "cacheWrite", "finish", "durationMs", "timeToFirstTokenMs", "timings"];
    private static readonly string[] ToolFields = ["type", "callId", "tool", "input", "rawInput", "output", "status", "startedAt", "durationMs", "hookChanged", "truncated", "fullOutputPath"];

    [Fact]
    public void Exporting_an_unknown_session_is_a_session_error_the_commands_report()
    {
        using var h = new SessionHarness();
        Assert.Equal("No session ses_nope.", Assert.Throws<SessionException>(() => SessionExporter.Export(h.Store, "ses_nope")).Message);
    }

    [Fact]
    public async Task Export_of_a_multi_turn_session_with_a_tool_call_and_an_agent_switch_has_the_documented_shape()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new GlobTool());
        h.Provider.Reply(
            new ReasoningChunk("thinking"),
            new ToolCallBegun(0, "c1", "glob"),
            new ToolCallArguments(0, """{"pattern":"*.md"}"""),
            new CallFinished("tool_calls", new ProviderUsage(50, 5, 7, null, null, """{"predicted_per_second":80.5}""")))
            .Text("found nothing").Text("cut off", finish: "length");
        using var session = h.NewSession("build");
        await session.RunAsync("find markdown", CancellationToken.None);
        session.SwitchAgent("plan");
        await session.RunAsync("now plan", CancellationToken.None);

        var export = SessionExporter.Export(h.Store, session.Id);
        string json = export.ToJsonString();
        var root = JsonDocument.Parse(json).RootElement;

        Assert.Equal(1, root.GetProperty("formatVersion").GetInt32());
        var s = root.GetProperty("session");
        foreach (var field in new[] { "id", "folder", "title", "createdAt", "startedAt", "endedAt", "lastAgent", "lastModel" })
        {
            Assert.True(s.TryGetProperty(field, out _), field);
        }

        Assert.Equal(("find markdown", "plan"), (s.GetProperty("title").GetString(), s.GetProperty("lastAgent").GetString()));

        var agents = root.GetProperty("agents").EnumerateObject().ToList();
        Assert.Equal(["build", "plan"], agents.Select(a => a.Value.GetProperty("name").GetString()).Order());
        Assert.StartsWith("You are a coding agent", agents.Single(a => a.Value.GetProperty("name").GetString() == "build").Value.GetProperty("config").GetProperty("systemPrompt").GetString());

        var messages = root.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(5, messages.Count);
        foreach (var m in messages)
        {
            foreach (var field in InfoFields)
            {
                Assert.True(m.GetProperty("info").TryGetProperty(field, out _), field);
            }
        }

        foreach (var m in messages.Where(m => m.GetProperty("info").GetProperty("role").GetString() == "assistant"))
        {
            foreach (var field in UsageFields)
            {
                Assert.True(m.GetProperty("info").GetProperty("usage").TryGetProperty(field, out _), field);
            }
        }

        var toolMessage = messages[1];
        Assert.Equal("tool_calls", toolMessage.GetProperty("info").GetProperty("finish").GetString());
        Assert.Equal(80.5, toolMessage.GetProperty("info").GetProperty("usage").GetProperty("timings").GetProperty("predicted_per_second").GetDouble());
        var parts = toolMessage.GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(["reasoning", "tool"], parts.Select(p => p.GetProperty("type").GetString()));
        foreach (var field in ToolFields)
        {
            Assert.True(parts[1].TryGetProperty(field, out _), field);
        }

        Assert.Equal(("glob", "ok", "*.md"), (parts[1].GetProperty("tool").GetString(), parts[1].GetProperty("status").GetString(), parts[1].GetProperty("input").GetProperty("pattern").GetString()));

        var agentOf = messages.Select(m => m.GetProperty("info").GetProperty("agentName").GetString()).ToList();
        Assert.Equal(["build", "build", "build", "plan", "plan"], agentOf);
        Assert.Equal("length", messages[4].GetProperty("info").GetProperty("finish").GetString());
        Assert.DoesNotContain("api-key", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Export_times_do_not_follow_the_current_culture()
    {
        using var h = new SessionHarness();
        h.Store.CreateSession(new Core.Storage.SessionInfo { Id = "s1", Folder = h.Folder, CreatedAt = new DateTimeOffset(2026, 11, 22, 9, 5, 7, TimeSpan.Zero) });
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fi-FI");
            var export = SessionExporter.Export(h.Store, "s1");
            Assert.Equal("2026-11-22T09:05:07.000Z", (string?)export["session"]!["createdAt"]);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Resume_marks_a_reply_that_died_mid_call_and_fills_unfinished_tool_calls()
    {
        using var h = new SessionHarness();
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            h.Store.AppendMessage(new Message { SessionId = id, Role = Role.User, AgentHash = "a", Model = new ModelRef("local", "llama", "local"), Parts = { new TextPart { Text = "go" } } });
        }
        var local = new ModelRef("local", "llama", "local");
        h.Store.AppendMessage(new Message { SessionId = id, Role = Role.Assistant, AgentHash = "a", Model = local, State = MessageState.Streaming, Parts = { new TextPart { Text = "half a rep" } } });
        h.Store.AppendMessage(new Message
        {
            SessionId = id, Role = Role.Assistant, AgentHash = "a", Model = local,
            Parts = { new ToolCallPart { CallId = "c", Tool = "bash", Status = ToolStatus.Running } },
        });

        using var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null);

        var stored = h.Store.Messages(id);
        Assert.Equal(MessageState.Interrupted, stored[1].State);
        Assert.Equal("half a rep", stored[1].Text);
        var call = stored[2].ToolCalls.Single();
        Assert.Equal(ToolStatus.Error, call.Status);
        Assert.StartsWith("Interrupted", call.Output);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.Contains("interrupted"));
        Assert.DoesNotContain(resumed.Context(), m => m.State != MessageState.Complete);
    }

    [Fact]
    public async Task A_session_whose_folder_is_gone_opens_but_does_not_run()
    {
        using var h = new SessionHarness();
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            h.Store.AppendMessage(new Message { SessionId = id, Role = Role.User, AgentHash = "a", Model = new ModelRef("local", "llama", "local"), Parts = { new TextPart { Text = "go" } } });
        }
        var info = h.Store.GetSession(id)!;
        info.Folder = Path.Combine(h.Dir, "gone");
        h.Store.UpdateSession(info);
        using var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null);
        Assert.True(resumed.FolderMissing);
        var result = await resumed.RunAsync("hi", CancellationToken.None);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("no longer exists", h.Sink.Of<RunError>().Single().Message);
        Assert.Empty(h.Provider.Requests);
    }

    /// <summary>The CLI end to end on a temp profile: list, move, export, delete.</summary>
    [Fact]
    public void Session_management_commands()
    {
        using var profile = new TempDir();
        string root = profile.Combine(".config", "kitsunecode");
        var paths = new Core.Config.KitsunePaths(root);
        Core.Setup.FirstRunSetup.Ensure(paths, Core.Setup.ShellDetector.Detect);
        KitsuneCode.Tests.Config.TestProviders.Bootstrap(paths);
        string work = profile.Combine("work");
        string moved = profile.Combine("moved");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(moved);
        string id;
        using (var store = new KitsuneCode.Storage.Sqlite.SqliteSessionStore(paths.Database))
        {
            var services = new SessionServices { Config = Core.Config.ConfigLoader.Load(paths), Store = store, Providers = new ScriptedProvider(), Tools = (_, _) => new ToolBox([]) };
            using var session = AgentSession.Create(services, new RecordingSink(), work, null, null);
            id = session.Id;
            store.AppendMessage(new Message { SessionId = id, Role = Role.User, AgentHash = "a", Model = new ModelRef("local", "llama", "local"), Parts = { new TextPart { Text = "go" } } });
        }

        string Kc(params string[] args)
        {
            var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "kc.dll"), .. args]) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work };
            KitsuneCode.Tests.KcProcess.Utf8(start);
            KitsuneCode.Tests.KcProcess.Isolate(start, profile.Path);
            using var process = Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, output);
            return output;
        }

        Assert.Contains(id, Kc("sessions"));
        Assert.Contains(work, Kc("projects"));
        Assert.Contains("Moved 1 sessions", Kc("projects", "move", work, moved));
        Assert.Contains("No sessions in", Kc("sessions"));
        Assert.Contains(id, Kc("sessions", "--folder", moved));
        Directory.Delete(moved);
        Assert.Contains("missing", Kc("projects"));
        Assert.Equal(1, JsonNode.Parse(Kc("export", id))!["formatVersion"]!.GetValue<int>());
        Assert.Contains($"Moved session {id}", Kc("sessions", "move", id, work));
        Assert.Contains("Deleted session", Kc("sessions", "delete", id));
        Assert.Contains("No sessions.", Kc("sessions", "--all"));
    }

    [Fact]
    public async Task Every_field_of_an_export_is_in_the_format_document_and_so_is_every_kind_of_part()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "KitsuneCode.sln")))
        {
            root = Path.GetDirectoryName(root);
        }

        if (root is null)
        {
            Assert.Skip("The source folder isn't next to the test run.");
        }

        string document = File.ReadAllText(Path.Combine(root, "docs", "export-format.md"));

        using var h = new SessionHarness();
        h.Tools.Add(new GlobTool());
        h.Provider.Reply(new ToolCallBegun(0, "c1", "glob"), new ToolCallArguments(0, """{"pattern":"*.md"}"""), new CallFinished("tool_calls", new ProviderUsage(50, 5, 7, null, null, null)))
            .Text("found nothing").Text("SUMMARY");
        using var session = h.NewSession("build");
        await session.RunAsync("find markdown", CancellationToken.None);
        await session.CompactAsync("manual", CancellationToken.None);
        h.Store.AddUsage(new UsageRecord { SessionId = session.Id, Model = new ModelRef("local", "llama", "local"), AgentHash = "x", Purpose = "title", Finish = "stop" });
        var assistant = h.Store.Messages(session.Id).Last(m => m.Role == Role.Assistant);
        assistant.Parts.Add(new ImagePart { Image = new ToolImage("p.png", "image/png", 1, 1, 1) });
        var export = SessionExporter.Export(h.Store, session.Id);

        var missing = PropertyNames(export["messages"]).Concat(PropertyNames(export["auxiliaryCalls"])).Concat(PropertyNames(export["session"]))
            .Concat(export.Select(p => p.Key)).Distinct().Where(name => !document.Contains($"\"{name}\"")).ToList();
        Assert.Empty(missing);
        foreach (var type in new[] { "text", "reasoning", "tool", "image", "compaction" })
        {
            Assert.Contains($"\"type\": \"{type}\"", document);
        }

        foreach (var status in new[] { "ok", "error", "denied", "running" })
        {
            Assert.Contains(status, document);
        }

        Assert.DoesNotContain("tool_calls | length | error", document);
    }

    private static IEnumerable<string> PropertyNames(JsonNode? node) => node switch
    {
        // What a tool was given is the model's, not the format's.
        JsonObject o => o.SelectMany(p => (p.Key == "input" ? [] : PropertyNames(p.Value)).Prepend(p.Key)),
        JsonArray a => a.SelectMany(PropertyNames),
        _ => [],
    };
}
