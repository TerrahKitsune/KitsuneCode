namespace KitsuneCode.Core.Conversation;

public static class Ids
{
    public static string New() => Guid.CreateVersion7().ToString("N");

    public static string NewSession() => "ses_" + Guid.CreateVersion7().ToString("N");
}
