namespace KitsuneCode.Core.Conversation;

public abstract class Part
{
    public string Id { get; init; } = Ids.New();
}
