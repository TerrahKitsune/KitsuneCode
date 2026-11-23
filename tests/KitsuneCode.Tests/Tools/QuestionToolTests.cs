using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Tools;

public class QuestionToolTests
{
    sealed class Scripted(Func<IReadOnlyList<Question>, IReadOnlyList<QuestionAnswer>?> answer) : IQuestionAsker
    {
        public List<Question> Asked { get; } = [];
        public Task<IReadOnlyList<QuestionAnswer>?> AskAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken)
        {
            Asked.AddRange(questions);
            return Task.FromResult(answer(questions));
        }
    }

    static readonly ToolContext Context = new() { SessionId = "s", WorkingFolder = ".", SessionLogDir = ".", CallId = "c" };

    static object Q(string question = "Which way?", string header = "Way", object[]? options = null, bool multi = false) =>
        new { question, header, options = options ?? [new { label = "A", description = "first" }, new { label = "B", description = "second" }], multiSelect = multi };

    static Task<ToolResult> Run(IQuestionAsker asker, params object[] questions) =>
        new QuestionTool(asker).ExecuteAsync(JsonSerializer.SerializeToElement(new { questions }), Context, CancellationToken.None);

    [Fact]
    public async Task Bad_arguments_give_a_tool_error_naming_the_problem()
    {
        var asker = new Scripted(_ => throw new InvalidOperationException("must not ask"));
        var tool = new QuestionTool(asker);
        async Task<string> Message(object args) =>
            (await Assert.ThrowsAsync<ToolArgumentException>(() => tool.ExecuteAsync(JsonSerializer.SerializeToElement(args), Context, CancellationToken.None))).Message;

        Assert.Contains("1 to 4 questions", await Message(new { questions = Array.Empty<object>() }));
        Assert.Contains("1 to 4 questions", await Message(new { questions = new[] { Q(), Q(), Q(), Q(), Q() } }));
        Assert.Contains("needs 2 to 4", await Message(new { questions = new[] { Q(options: [new { label = "A", description = "" }]) } }));
        Assert.Contains("needs 2 to 4", await Message(new { questions = new[] { Q(options: [.. "ABCDE".Select(c => (object)new { label = c.ToString(), description = "" })]) } }));
        Assert.Contains("empty 'label'", await Message(new { questions = new[] { Q(options: [new { label = "A", description = "" }, new { label = " ", description = "" }]) } }));
        Assert.Contains("same label", await Message(new { questions = new[] { Q(options: [new { label = "A", description = "" }, new { label = "a", description = "" }]) } }));
        Assert.Contains("no 'question' text", await Message(new { questions = new[] { Q(question: "") } }));
        Assert.Contains("'questions' is missing", await Message(new { }));
        Assert.Empty(asker.Asked);
    }

    [Fact]
    public async Task The_answers_come_back_as_text_for_single_multi_and_other()
    {
        var asker = new Scripted(qs => [new QuestionAnswer(["B"], null), new QuestionAnswer(["A", "B"], null), new QuestionAnswer(["A"], " my own "), new QuestionAnswer(["A"], "extra")]);
        var result = await Run(asker, Q("one?"), Q("two?", multi: true), Q("three?"), Q("four?", multi: true));
        Assert.False(result.IsError);
        Assert.Equal("The user answered:\n- \"one?\" = \"B\"\n- \"two?\" = \"A, B\"\n- \"three?\" = \"my own\"\n- \"four?\" = \"A, extra\"", result.Output);
        Assert.Equal(["Way", "Way", "Way", "Way"], asker.Asked.Select(q => q.Header));
    }

    [Fact]
    public async Task A_missing_header_is_filled_in_and_declining_is_not_an_error()
    {
        var asker = new Scripted(_ => null);
        var result = await Run(asker, Q(header: ""));
        Assert.Equal("The user declined to answer.", result.Output);
        Assert.False(result.IsError);
        Assert.Equal("Question 1", Assert.Single(asker.Asked).Header);
    }

    [Fact]
    public void Headless_never_offers_it_and_it_is_permissioned_like_any_tool()
    {
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "question": "allow", "read": "allow" } }""", ConfigLoader.JsonOptions)!;
        var tracker = new FileReadTracker();
        Assert.DoesNotContain("question", BuiltInTools.Create(agent, ShellDetector.Detect(), tracker).Select(t => t.Name));
        var tools = BuiltInTools.Create(agent, ShellDetector.Detect(), tracker, questions: new Scripted(_ => null));
        Assert.Contains("question", tools.Select(t => t.Name));
        Assert.Contains("question", BuiltInTools.Names);
        var box = new GatedToolBox(agent, tools, new SessionPermissions(), new DenyingPermissionPrompt());
        Assert.Contains("question", box.Definitions.Select(d => d.Name));
        var denied = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "read": "allow" } }""", ConfigLoader.JsonOptions)!;
        Assert.DoesNotContain("question", new GatedToolBox(denied, tools, new SessionPermissions(), new DenyingPermissionPrompt()).Definitions.Select(d => d.Name));
    }

    [Fact]
    public void The_description_names_AskUserQuestion_and_the_default_agents_allow_it()
    {
        Assert.Contains("AskUserQuestion", new QuestionTool(new Scripted(_ => null)).Description);
        Assert.Contains("\"question\": \"allow\"", DefaultAgents.BuildJson());
        Assert.Contains("\"question\": \"allow\"", DefaultAgents.PlanJson());
    }

    [Fact]
    public void The_form_carries_each_question_and_maps_the_answers_back()
    {
        var questions = new List<Question>
        {
            new("Pick one?", "One", [new("A", "first"), new("B", "")], false),
            new("Pick some?", "Some", [new("X", "x"), new("Y", "y")], true),
        };
        var schema = QuestionForm.Schema(questions);
        var one = schema.GetProperty("properties").GetProperty("q0");
        Assert.Equal("One", one.GetProperty("title").GetString());
        Assert.Equal("Pick one?", one.GetProperty("description").GetString());
        Assert.Equal(["A: first", "B"], one.GetProperty("oneOf").EnumerateArray().Select(o => o.GetProperty("title").GetString()));
        Assert.Equal("array", schema.GetProperty("properties").GetProperty("q1").GetProperty("type").GetString());
        Assert.True(schema.GetProperty("properties").TryGetProperty("q1_other", out _));

        var content = new Dictionary<string, JsonElement>
        {
            ["q0"] = JsonSerializer.SerializeToElement("B"),
            ["q1"] = JsonSerializer.SerializeToElement(new[] { "X", "Y" }),
            ["q1_other"] = JsonSerializer.SerializeToElement("Z"),
        };
        var answers = QuestionForm.Answers(questions, content);
        Assert.Equal(["B"], answers[0].Chosen);
        Assert.Null(answers[0].Other);
        Assert.Equal(["X", "Y"], answers[1].Chosen);
        Assert.Equal("Z", answers[1].Other);
    }

}
