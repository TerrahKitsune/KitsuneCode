using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Tests.Config;

/// <summary>What the add-model form still has to ask: a field is known when the provider's list or the llama.cpp server says it.</summary>
public class KnownModelTests
{
    private static readonly IReadOnlyDictionary<ModelField, string> Nothing = new Dictionary<ModelField, string>();

    [Fact]
    public void A_list_with_all_five_values_needs_no_form_writes_them_and_says_where_they_came_from()
    {
        var known = KnownModel.Of(new ListedModel(1048576, 393216, true, ["low", "high", "max"], "high"), null);

        Assert.Empty(known.Unknown);
        var entry = known.Check("deepseek-flash", Nothing).Entry!;
        Assert.Equal((1048576, 393216, true, "high"), (entry.ContextWindow, entry.MaxOutputTokens, entry.Vision, entry.ReasoningEffort));
        Assert.Equal(["low", "high", "max"], entry.ReasoningLevels);
        Assert.Equal("Added deepseek-deepseek-flash: context 1048576, output 393216, takes images, levels low/high/max (default high), from the provider's list.",
            known.Notice("deepseek-deepseek-flash"));
    }

    [Fact]
    public void A_list_without_levels_leaves_only_the_two_level_fields_to_ask_and_what_is_typed_joins_what_the_list_said()
    {
        var known = KnownModel.Of(new ListedModel(65536, 8192, false), null);

        Assert.Equal([ModelField.Levels, ModelField.Effort], known.Unknown);
        var entry = known.Check("m", new Dictionary<ModelField, string> { [ModelField.Levels] = "low,high", [ModelField.Effort] = "high" }).Entry!;
        Assert.Equal((65536, 8192, false, "high"), (entry.ContextWindow, entry.MaxOutputTokens, entry.Vision, entry.ReasoningEffort));
        Assert.Equal(["low", "high"], entry.ReasoningLevels);
        Assert.Equal("Added p-m: context 65536, output 8192, no images, from the provider's list.", known.Notice("p-m"));
    }

    [Fact]
    public void A_list_that_gives_levels_but_no_default_asks_for_the_default_and_refuses_one_that_is_not_a_level()
    {
        var known = KnownModel.Of(new ListedModel(null, null, null, ["low", "high"]), null);

        Assert.Equal([ModelField.Context, ModelField.Output, ModelField.Vision, ModelField.Effort], known.Unknown);
        var wrong = known.Check("m", new Dictionary<ModelField, string> { [ModelField.Effort] = "max" });
        Assert.Contains(ModelForm.Effort, wrong.Errors.Keys);
    }

    [Fact]
    public void A_bare_id_asks_all_five_and_says_nothing_was_known()
    {
        var known = KnownModel.Of(null, null);

        Assert.Equal([ModelField.Context, ModelField.Output, ModelField.Vision, ModelField.Levels, ModelField.Effort], known.Unknown);
        Assert.Equal("Added model p-m.", known.Notice("p-m"));
        var entry = known.Check("m", Nothing).Entry!;
        Assert.Equal((null, null, null, null), (entry.ContextWindow, entry.MaxOutputTokens, entry.Vision, entry.ReasoningEffort));
    }

    [Fact]
    public void A_llama_server_that_reports_context_images_and_levels_leaves_only_the_output_limit_and_none_of_it_is_written()
    {
        var known = KnownModel.Of(null, new LoadedModelInfo("model", true, 65536, 2, ["low", "medium", "xhigh"]));

        Assert.Equal([ModelField.Output], known.Unknown);
        var entry = known.Check("local", new Dictionary<ModelField, string> { [ModelField.Output] = "4096" }).Entry!;
        Assert.Equal((null, 4096, null, null), (entry.ContextWindow, entry.MaxOutputTokens, entry.Vision, entry.ReasoningEffort));
        Assert.True(entry.ReasoningLevels is null or { Count: 0 });
        Assert.Equal("Added p-local: context 65536, takes images, levels low/medium/xhigh, from the llama.cpp server (followed, not saved).", known.Notice("p-local"));
    }

    [Fact]
    public void A_server_that_reports_no_levels_leaves_the_level_fields_to_ask_and_a_listed_value_wins_over_the_servers()
    {
        var silent = KnownModel.Of(null, new LoadedModelInfo("model", true, 65536));
        Assert.Equal([ModelField.Output, ModelField.Levels, ModelField.Effort], silent.Unknown);

        var both = KnownModel.Of(new ListedModel(1000, null, null), new LoadedModelInfo("model", true, 65536));
        Assert.Equal(1000, both.Check("m", Nothing).Entry!.ContextWindow);
    }

    [Fact]
    public void A_typed_value_for_a_field_that_is_known_is_ignored()
    {
        var known = KnownModel.Of(new ListedModel(1000, 100, true), null);
        var entry = known.Check("m", new Dictionary<ModelField, string> { [ModelField.Context] = "5" }).Entry!;
        Assert.Equal(1000, entry.ContextWindow);
    }
}
