using System.Text.Json.Nodes;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Control;

/// <summary>kc stats, and the session list in JSON that other tools read.</summary>
public class SessionStatsTests
{
    [Fact]
    public async Task Stats_count_turns_steps_finishes_tools_tokens_compactions_kc_messages_and_time()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "cutoff.json"),
            """{ "name": "cutoff", "systemPrompt": "p", "environment": false, "onOutputLimit": { "action": "retry", "message": "carry on", "maxRetries": 2 } }"""));
        h.Provider.Reply(new TextChunk("part"), new CallFinished("length", new ProviderUsage(100, 10, 5, null, null, null))).Text("done");
        using var session = h.NewSession("cutoff");
        await session.RunAsync("go", CancellationToken.None);
        h.Store.AppendMessage(new Message
        {
            SessionId = session.Id, Role = Role.Assistant, AgentHash = string.Empty, Model = new ModelRef(string.Empty, string.Empty, string.Empty), Finish = "tool_calls",
            Parts =
            {
                new ToolCallPart { CallId = "1", Tool = "bash", Status = ToolStatus.Error, Ms = 20 },
                new ToolCallPart { CallId = "2", Tool = "bash", Status = ToolStatus.Denied },
                new ToolCallPart { CallId = "3", Tool = "read", Status = ToolStatus.Ok },
            },
        });

        // A compaction marker is an assistant message too, but not a model step or a reply.
        h.Store.AppendMessage(new Message
        {
            SessionId = session.Id, Role = Role.Assistant, AgentHash = string.Empty, Model = new ModelRef(string.Empty, string.Empty, string.Empty), Finish = "stop", State = MessageState.Complete,
            Parts = { new CompactionPart { Trigger = "auto", Summary = "s" } },
        });

        // A reply that never finished is not an answer.
        h.Store.AppendMessage(new Message
        {
            SessionId = session.Id, Role = Role.Assistant, AgentHash = string.Empty, Model = new ModelRef(string.Empty, string.Empty, string.Empty), State = MessageState.Incomplete,
            Parts = { new TextPart { Text = "cut off" } },
        });

        var stats = new SessionControl(h.Paths, h.Store).Stats(session.Id);
        Assert.Equal((1, 1, 4, 2), (stats.Turns, stats.SyntheticMessages, stats.Steps, stats.Replies));
        Assert.Equal(new Dictionary<string, int> { ["length"] = 1, ["stop"] = 2, ["tool_calls"] = 1 }, stats.Finishes);
        Assert.Equal((2, 1, 1), (stats.Tools["bash"].Calls, stats.Tools["bash"].Errors, stats.Tools["bash"].Denials));
        Assert.Equal((1, 0, 0), (stats.Tools["read"].Calls, stats.Tools["read"].Errors, stats.Tools["read"].Denials));
        Assert.Equal((200L, 100L), (stats.Tokens.Prompt, stats.Tokens.LargestPrompt));
        Assert.Equal((1, 1), (stats.Compactions, stats.CompactionsByTrigger["auto"]));
        Assert.Equal(1, stats.KcMessages["output limit"]);
        Assert.NotNull(stats.Start);
        Assert.True(stats.ActiveMs >= 20);

        var json = stats.ToJson();
        Assert.Equal(1, (int)json["tools"]!["bash"]!["errors"]!);
        Assert.Equal(1, (int)json["kcMessages"]!["output limit"]!);
        Assert.EndsWith("Z", (string)json["time"]!["start"]!);
        Assert.Contains("kc messages: output limit 1", stats.ToText());
    }

    [Fact]
    public async Task Kc_stats_prints_text_and_json_and_refuses_an_unknown_session()
    {
        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;
        var unknown = await KcProcess.RunAsync(profile, null, "stats", "ses_nope");
        Assert.Equal(1, unknown.Exit);
        var help = await KcProcess.RunAsync(profile, null, "--help");
        Assert.Contains("kc stats", help.Output);
    }

    [Fact]
    public async Task Sessions_json_lists_the_folders_sessions_in_one_shape_and_refuses_stray_arguments()
    {
        using var h = new SessionHarness();
        h.Provider.Text("ok");
        using var session = h.NewSession("build");
        await session.RunAsync("hello", CancellationToken.None);

        var list = new SessionControl(h.Paths, h.Store).ListJson(h.Folder);
        var row = (JsonObject)Assert.Single((JsonArray)list["sessions"]!)!;
        Assert.Equal((session.Id, "hello", "build", 2, true), ((string)row["id"]!, (string)row["title"]!, (string)row["lastAgent"]!, (int)row["messages"]!, (bool)row["live"]!));
        Assert.EndsWith("Z", (string)row["createdAt"]!);
        Assert.EndsWith("Z", (string)row["lastUsedAt"]!);
        Assert.NotNull(row["lastModel"]);
        Assert.Empty((JsonArray)new SessionControl(h.Paths, h.Store).ListJson(Path.Combine(h.Dir, "elsewhere"))["sessions"]!);

        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;
        var all = await KcProcess.RunAsync(profile, null, "sessions", "--all", "--json");
        Assert.Equal((0, 1), (all.Exit, (int)JsonNode.Parse(all.Output)!["formatVersion"]!));
        Assert.Empty((JsonArray)JsonNode.Parse(all.Output)!["sessions"]!);
        Assert.Equal(2, (await KcProcess.RunAsync(profile, null, "sessions", "delete", "x", "--json")).Exit);
    }

    [Fact]
    public async Task Kc_stats_and_kc_export_out_print_a_real_sessions_numbers_and_write_its_file()
    {
        using var h = new SessionHarness();
        h.Provider.Text("the answer");
        string id;
        using (var session = h.NewSession())
        {
            await session.RunAsync("hello", CancellationToken.None);
            id = session.Id;
        }
        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;

        var text = await KcProcess.RunAsync(profile, h.Paths.Root, "stats", id);
        var json = await KcProcess.RunAsync(profile, h.Paths.Root, "stats", id, "--json");
        string exported = dir.Combine("session.json");
        var export = await KcProcess.RunAsync(profile, h.Paths.Root, "export", id, "--out", exported);

        Assert.True(text.Exit == 0, text.Output);
        Assert.Contains("turns", text.Output);
        Assert.Contains(id, text.Output);
        Assert.Equal(1, (int)System.Text.Json.Nodes.JsonNode.Parse(json.Output)!["turns"]!);
        Assert.True(export.Exit == 0, export.Output);
        var written = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(exported))!;
        Assert.Equal(id, (string)written["session"]!["id"]!);
        Assert.Equal("the answer", (string)written["messages"]![1]!["parts"]![0]!["text"]!);
    }
}
