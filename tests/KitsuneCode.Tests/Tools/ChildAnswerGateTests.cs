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
    sealed class CountingPrompt(PermissionAnswer answer) : IPermissionPrompt
    {
        public int Asked;
        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken) { Asked++; return Task.FromResult(answer); }
    }

    static ChildAnswerGate Gate(string childPermissions, IPermissionPrompt prompt, SessionPermissions? remembered = null) =>
        new(JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "coordinator", "childPermissions": {{childPermissions}} }""", ConfigLoader.JsonOptions)!, prompt, remembered ?? new SessionPermissions());

    static PendingInfo Request(string command, bool powershell = false, string[]? places = null) => new("p1", PendingInfo.Permission, new JsonObject
    {
        ["tool"] = "bash", ["reason"] = "bash", ["input"] = new JsonObject { ["command"] = command }, ["places"] = new JsonArray([.. (places ?? []).Select(p => (JsonNode?)p)]),
        ["powershell"] = powershell,
    }, DateTimeOffset.UtcNow);

    [Fact]
    public async Task A_PowerShell_childs_command_is_matched_without_regard_to_case()
    {
        var gate = Gate("""{ "bash": { "default": "allow", "deny": ["Remove-Item*"] } }""", new CountingPrompt(PermissionAnswer.AllowOnce));

        Assert.Equal(ChildAnswerGate.Verdict.Refused, await gate.CheckAsync("c1", "build", Request("remove-item -Recurse src", powershell: true), null, CancellationToken.None));
        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c1", "build", Request("remove-item -Recurse src", powershell: false), null, CancellationToken.None));
    }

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
    public async Task A_remembered_answer_covers_the_same_command_and_places_and_nothing_else()
    {
        var remembered = new SessionPermissions();
        var prompt = new CountingPrompt(PermissionAnswer.AlwaysAllow);
        var gate = Gate("""{ "bash": "ask" }""", prompt, remembered);

        await gate.CheckAsync("c1", "build", Request("dotnet test one", places: [@"C:\x"]), null, CancellationToken.None);
        await gate.CheckAsync("c1", "build", Request("dotnet test two", places: [@"C:\x"]), null, CancellationToken.None);
        Assert.Equal(1, prompt.Asked);
        await gate.CheckAsync("c1", "build", Request("dotnet test two", places: [@"C:\y"]), null, CancellationToken.None);
        Assert.Equal(2, prompt.Asked);
    }
}
