using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>The add-model form's rules: blank is valid and stays unset, typed values are checked per field.</summary>
public class ModelFormTests
{
    [Fact]
    public void Adding_with_nothing_typed_is_valid_and_leaves_everything_unset()
    {
        var result = ModelForm.Check("qwen", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

        Assert.True(result.Valid);
        var entry = result.Entry!;
        Assert.Equal("qwen", entry.Id);
        Assert.Null(entry.ContextWindow);
        Assert.Null(entry.MaxOutputTokens);
        Assert.Null(entry.Vision);
        Assert.Empty(entry.ReasoningLevels!);
        Assert.Null(entry.ReasoningEffort);
    }

    [Fact]
    public void Typed_values_are_taken_and_the_default_level_is_the_first_when_left_blank()
    {
        var entry = ModelForm.Check("m", " 8000 ", "2048", "Yes", "low, high", string.Empty).Entry!;

        Assert.Equal((8000, 2048, true), (entry.ContextWindow, entry.MaxOutputTokens, entry.Vision));
        Assert.Equal(["low", "high"], entry.ReasoningLevels);
        Assert.Equal("low", entry.ReasoningEffort);
        Assert.Equal("high", ModelForm.Check("m", string.Empty, string.Empty, "no", "low,high", "high").Entry!.ReasoningEffort);
        Assert.Equal(false, ModelForm.Check("m", string.Empty, string.Empty, "no", string.Empty, string.Empty).Entry!.Vision);
    }

    [Theory]
    [InlineData("0", "", "", "", "", "context")]
    [InlineData("-5", "", "", "", "", "context")]
    [InlineData("big", "", "", "", "", "context")]
    [InlineData("", "1.5", "", "", "", "output")]
    [InlineData("", "", "maybe", "", "", "vision")]
    [InlineData("", "", "", "low,low", "", "levels")]
    [InlineData("", "", "", "low,high", "medium", "effort")]
    [InlineData("", "", "", "", "low", "effort")]
    public void A_bad_value_is_an_error_on_its_own_field_and_no_entry(string context, string output, string vision, string levels, string effort, string field)
    {
        var result = ModelForm.Check("m", context, output, vision, levels, effort);

        Assert.False(result.Valid);
        Assert.Null(result.Entry);
        Assert.Contains(field, result.Errors.Keys);
    }

    [Fact]
    public void Several_errors_are_all_reported_at_once()
    {
        var result = ModelForm.Check("m", "x", "y", "z", string.Empty, string.Empty);
        Assert.Equal(["context", "output", "vision"], result.Errors.Keys.Order());
    }
}
