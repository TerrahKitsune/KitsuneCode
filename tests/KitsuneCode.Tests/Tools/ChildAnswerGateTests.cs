using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.Sessions;

namespace KitsuneCode.Tests.Tools;

/// <summary>What a coordinator's <c>childPermissions</c> decide about a child's request: the same reading of the command as the child's own gate.</summary>
public class ChildAnswerGateTests
{
    [Fact]
    public async Task A_rule_that_allows_the_tool_does_not_allow_a_place_outside_the_childs_folder()
    {
        var prompt = new CountingPrompt(PermissionAnswer.Deny);
        var gate = Gate("""{ "bash": "allow" }""", prompt);

        var verdict = await gate.CheckAsync("c1", "build", Request("cp a /etc/b", places: [@"C:\etc\b"]), null, CancellationToken.None);

        Assert.Equal(ChildAnswerGate.Verdict.UserDenied, verdict);
        Assert.Equal(1, prompt.Asked);
    }

    [Fact]
    public async Task An_always_allow_for_a_place_grants_the_folder_first_and_then_the_tool_asks_again_and_a_grant_covers_every_child()
    {
        var prompt = new CountingPrompt(PermissionAnswer.AlwaysAllow);
        var gate = Gate("""{ "bash": "ask" }""", prompt);

        await gate.CheckAsync("c1", "build", Request("dotnet test one", places: [@"C:\x"]), null, CancellationToken.None);
        Assert.Equal(1, prompt.Asked); // the folder
        await gate.CheckAsync("c2", "build", Request("dotnet test two", places: [@"C:\x"]), null, CancellationToken.None);
        Assert.Equal(2, prompt.Asked); // the tool
        await gate.CheckAsync("c1", "build", Request("dotnet test three", places: [@"C:\x"]), null, CancellationToken.None);
        Assert.Equal(2, prompt.Asked);
        await gate.CheckAsync("c1", "build", Request("dotnet test four", places: [@"C:\y"]), null, CancellationToken.None);
        Assert.Equal(3, prompt.Asked); // another folder
    }

    private static ChildAnswerGate Gate(string childPermissions, IPermissionPrompt prompt, SessionPermissions? remembered = null) =>
        new(JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "coordinator", "childPermissions": {{childPermissions}} }""", ConfigLoader.JsonOptions)!, prompt, remembered ?? new SessionPermissions());

    private static PendingInfo Request(string command, bool powershell = false, string[]? places = null) => new(
        "p1",
        PendingInfo.Permission,
        new JsonObject
        {
            ["tool"] = "bash", ["reason"] = "bash", ["input"] = new JsonObject { ["command"] = command }, ["places"] = new JsonArray([.. (places ?? []).Select(p => (JsonNode?)p)]),
            ["powershell"] = powershell,
        },
        DateTimeOffset.UtcNow);

    private sealed class CountingPrompt(PermissionAnswer answer) : IPermissionPrompt
    {
        public int Asked;

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(answer);
        }
    }
}
