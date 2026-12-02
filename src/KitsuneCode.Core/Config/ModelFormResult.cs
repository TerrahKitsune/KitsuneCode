namespace KitsuneCode.Core.Config;

/// <summary>The checked values of the add-model form, or an error per field.</summary>
public sealed record ModelFormResult(IReadOnlyDictionary<string, string> Errors, ModelEntry? Entry)
{
    public bool Valid => Errors.Count == 0;
}
