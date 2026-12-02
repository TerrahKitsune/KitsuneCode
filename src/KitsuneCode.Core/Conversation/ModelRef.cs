namespace KitsuneCode.Core.Conversation;

/// <summary>The provider configuration name and the model id sent to it, plus the config's model name.</summary>
public sealed record ModelRef(string Name, string Provider, string Id)
{
    public bool SameModel(ModelRef other) => Provider == other.Provider && Id == other.Id;

    public override string ToString() => Name;
}
